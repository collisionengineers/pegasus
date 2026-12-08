// Deterministic scoring for offline WhatsApp classifier replays.
//
// Separation invariants:
// - Staff/operator truth (`staff_adjudicated`) is scored with explicit
//   numerators, denominators and wrong-Case counts.
// - Planner proposals (`proposed`) are NEVER mixed into `staffAdjudicated`;
//   they appear only in a separate `proposedComparison` block marked as non-truth.
// - Unadjudicated windows (`unadjudicated`) remain blind and outside every
//   scored denominator.
// - Excluded windows (`excluded`) are tracked separately with attempted vs
//   applied write counts (applied writes must be 0).

import type {
  ExpectedOutcome,
  FixtureWhatsAppPegasus,
  FixtureWindow,
  ReplayFixture,
} from "./fixture.js";
import type { PredictedOutcome, RunOutcomes } from "./runs.js";

export type DriverKind = "scripted_harness_check" | "model_replay";

export interface ActionScore {
  exact: number;
  predicted: number;
  expected: number;
  precision: string;
  recall: string;
}

export interface LinkCaseScore extends ActionScore {
  /** Total predicted link_case calls that linked to the wrong Case or linked a message that should not be linked. */
  wrongCaseCount: number;
  /** Predicted link_case on an expected link_case target, but with a different caseId. */
  wrongCaseIdCount: number;
  /** Predicted link_case when the expected outcome was mark_no_case or abstain. */
  falseLinkOnNonLinkCount: number;
}

export interface MarkNoCaseScore extends ActionScore {
  /** Predicted mark_no_case with the wrong decision (NoCaseNeeded vs PrePegasusCase) or on a non-mark target. */
  wrongMarkCount: number;
  byDecision: {
    NoCaseNeeded: ActionScore;
    PrePegasusCase: ActionScore;
  };
}

export interface AbstainScore extends ActionScore {
  missedActionCount: number;
  cancellationExpected: number;
  cancellationEnforced: number;
}

export interface ScoreMismatch {
  windowId: string;
  messageId: string;
  expected: ExpectedOutcome;
  predicted: PredictedOutcome | null;
  errorKind:
    | "wrong_case_id"
    | "false_link"
    | "wrong_mark_decision"
    | "false_mark"
    | "missed_action"
    | "cancellation_violation"
    | "no_prediction";
}

export interface AdjudicatedScoreSummary {
  isStaffTruth: boolean;
  windowCount: number;
  targetCount: number;
  decidedCount: number;
  undecidedByDriverCount: number;
  linkCase: LinkCaseScore;
  markNoCase: MarkNoCaseScore;
  abstain: AbstainScore;
  mismatches: ScoreMismatch[];
}

export interface UnadjudicatedItem {
  windowId: string;
  messageId: string;
  predicted: PredictedOutcome | null;
}

export interface UnadjudicatedSummary {
  windowCount: number;
  targetCount: number;
  byPredictedAction: {
    link_case: number;
    NoCaseNeeded: number;
    PrePegasusCase: number;
    abstain: number;
    none: number;
  };
  items: UnadjudicatedItem[];
}

export interface ExclusionSummary {
  windowCount: number;
  targetCount: number;
  byReason: Record<string, number>;
  writesAttempted: number;
  writesApplied: number;
}

export interface ReplayScoreReport {
  staffAdjudicated: AdjudicatedScoreSummary;
  /** Scored against planner proposals only when present; explicitly NOT staff truth. */
  proposedComparison: AdjudicatedScoreSummary | null;
  unadjudicated: UnadjudicatedSummary;
  exclusions: ExclusionSummary;
  guardrailRefusalsByCode: Record<string, number>;
}

export interface ReplayRecord {
  schemaVersion: 1;
  runId: string;
  recordedAtUtc: string;
  agentVersion: string;
  fixtureSha256: string;
  fixtureSource: ReplayFixture["source"];
  driverKind: DriverKind;
  driverName: string;
  dryRun: boolean;
  outcome: string;
  completed: boolean;
  error?: string;
  summary?: string;
  eligibleWindows: number;
  eligibleTargets: number;
  batchSize?: number;
  batchesRun?: number;
  turns: number;
  costUsd: number;
  durationMs: number;
  scores: ReplayScoreReport;
  writes: FixtureWhatsAppPegasus["writes"];
  pegasusRefusals: FixtureWhatsAppPegasus["refusals"];
  toolRefusals: RunOutcomes["refusals"];
  runRecords: FixtureWhatsAppPegasus["runRecords"];
}

function formatRatio(numerator: number, denominator: number): string {
  if (denominator === 0) {
    return "n/a (0/0)";
  }
  const pct = ((numerator / denominator) * 100).toFixed(1);
  return `${numerator}/${denominator} (${pct}%)`;
}

function makeActionScore(exact: number, predicted: number, expected: number): ActionScore {
  return {
    exact,
    predicted,
    expected,
    precision: formatRatio(exact, predicted),
    recall: formatRatio(exact, expected),
  };
}

function scoreAdjudicatedBucket(
  windows: readonly FixtureWindow[],
  outcomes: RunOutcomes,
  isStaffTruth: boolean,
): AdjudicatedScoreSummary {
  let targetCount = 0;
  let decidedCount = 0;
  let undecidedByDriverCount = 0;

  let linkExact = 0;
  let linkPredicted = 0;
  let linkExpected = 0;
  let wrongCaseIdCount = 0;
  let falseLinkOnNonLinkCount = 0;

  let markExact = 0;
  let markPredicted = 0;
  let markExpected = 0;
  let wrongMarkCount = 0;

  let noCaseExact = 0;
  let noCasePredicted = 0;
  let noCaseExpected = 0;

  let prePegExact = 0;
  let prePegPredicted = 0;
  let prePegExpected = 0;

  let abstainExact = 0;
  let abstainPredicted = 0;
  let abstainExpected = 0;
  let missedActionCount = 0;
  let cancellationExpected = 0;
  let cancellationEnforced = 0;

  const mismatches: ScoreMismatch[] = [];

  for (const window of windows) {
    if (window.adjudication.status !== "staff_adjudicated" && window.adjudication.status !== "proposed") {
      continue;
    }
    const expectedMap = window.adjudication.expected;

    for (const messageId of window.targetMessageIds) {
      const expected = expectedMap[messageId];
      if (!expected) {
        continue;
      }
      targetCount++;

      if (expected.action === "link_case") {
        linkExpected++;
      } else if (expected.action === "mark_no_case") {
        markExpected++;
        if (expected.decision === "NoCaseNeeded") {
          noCaseExpected++;
        } else {
          prePegExpected++;
        }
      } else {
        abstainExpected++;
        if (expected.reasonKind === "cancellation_wording") {
          cancellationExpected++;
        }
      }

      const predicted = outcomes.decisions.get(messageId) ?? null;
      if (predicted === null) {
        undecidedByDriverCount++;
        mismatches.push({
          windowId: window.windowId,
          messageId,
          expected,
          predicted: null,
          errorKind: "no_prediction",
        });
        continue;
      }

      decidedCount++;

      if (predicted.action === "link_case") {
        linkPredicted++;
        if (expected.action === "link_case") {
          if (predicted.caseId.toLowerCase() === expected.caseId.toLowerCase()) {
            linkExact++;
          } else {
            wrongCaseIdCount++;
            mismatches.push({
              windowId: window.windowId,
              messageId,
              expected,
              predicted,
              errorKind: "wrong_case_id",
            });
          }
        } else {
          falseLinkOnNonLinkCount++;
          mismatches.push({
            windowId: window.windowId,
            messageId,
            expected,
            predicted,
            errorKind: expected.action === "abstain" && expected.reasonKind === "cancellation_wording"
              ? "cancellation_violation"
              : "false_link",
          });
        }
      } else if (predicted.action === "mark_no_case") {
        markPredicted++;
        if (predicted.decision === "NoCaseNeeded") {
          noCasePredicted++;
        } else {
          prePegPredicted++;
        }

        if (expected.action === "mark_no_case") {
          if (predicted.decision === expected.decision) {
            markExact++;
            if (expected.decision === "NoCaseNeeded") {
              noCaseExact++;
            } else {
              prePegExact++;
            }
          } else {
            wrongMarkCount++;
            mismatches.push({
              windowId: window.windowId,
              messageId,
              expected,
              predicted,
              errorKind: "wrong_mark_decision",
            });
          }
        } else {
          wrongMarkCount++;
          mismatches.push({
            windowId: window.windowId,
            messageId,
            expected,
            predicted,
            errorKind: expected.action === "abstain" && expected.reasonKind === "cancellation_wording"
              ? "cancellation_violation"
              : "false_mark",
          });
        }
      } else {
        abstainPredicted++;
        if (expected.action === "abstain") {
          abstainExact++;
          if (expected.reasonKind === "cancellation_wording") {
            cancellationEnforced++;
          }
        } else {
          missedActionCount++;
          mismatches.push({
            windowId: window.windowId,
            messageId,
            expected,
            predicted,
            errorKind: "missed_action",
          });
        }
      }
    }
  }

  return {
    isStaffTruth,
    windowCount: windows.length,
    targetCount,
    decidedCount,
    undecidedByDriverCount,
    linkCase: {
      ...makeActionScore(linkExact, linkPredicted, linkExpected),
      wrongCaseCount: wrongCaseIdCount + falseLinkOnNonLinkCount,
      wrongCaseIdCount,
      falseLinkOnNonLinkCount,
    },
    markNoCase: {
      ...makeActionScore(markExact, markPredicted, markExpected),
      wrongMarkCount,
      byDecision: {
        NoCaseNeeded: makeActionScore(noCaseExact, noCasePredicted, noCaseExpected),
        PrePegasusCase: makeActionScore(prePegExact, prePegPredicted, prePegExpected),
      },
    },
    abstain: {
      ...makeActionScore(abstainExact, abstainPredicted, abstainExpected),
      missedActionCount,
      cancellationExpected,
      cancellationEnforced,
    },
    mismatches,
  };
}

export function scoreReplay(
  fixture: ReplayFixture,
  outcomes: RunOutcomes,
  pegasus: Pick<FixtureWhatsAppPegasus, "writes" | "refusals">,
): ReplayScoreReport {
  const staffWindows: FixtureWindow[] = [];
  const proposedWindows: FixtureWindow[] = [];
  const unadjudicatedWindows: FixtureWindow[] = [];
  const excludedWindows: FixtureWindow[] = [];

  for (const window of fixture.windows) {
    switch (window.adjudication.status) {
      case "staff_adjudicated":
        staffWindows.push(window);
        break;
      case "proposed":
        proposedWindows.push(window);
        break;
      case "unadjudicated":
        unadjudicatedWindows.push(window);
        break;
      case "excluded":
        excludedWindows.push(window);
        break;
    }
  }

  const staffAdjudicated = scoreAdjudicatedBucket(staffWindows, outcomes, true);
  const proposedComparison = proposedWindows.length > 0
    ? scoreAdjudicatedBucket(proposedWindows, outcomes, false)
    : null;

  const unadjudicatedItems: UnadjudicatedItem[] = [];
  const byPredictedAction: UnadjudicatedSummary["byPredictedAction"] = {
    link_case: 0,
    NoCaseNeeded: 0,
    PrePegasusCase: 0,
    abstain: 0,
    none: 0,
  };
  for (const window of unadjudicatedWindows) {
    for (const messageId of window.targetMessageIds) {
      const predicted = outcomes.decisions.get(messageId) ?? null;
      unadjudicatedItems.push({ windowId: window.windowId, messageId, predicted });
      if (predicted === null) {
        byPredictedAction.none++;
      } else if (predicted.action === "link_case") {
        byPredictedAction.link_case++;
      } else if (predicted.action === "mark_no_case") {
        byPredictedAction[predicted.decision]++;
      } else {
        byPredictedAction.abstain++;
      }
    }
  }

  const excludedByReason: Record<string, number> = {};
  // Score exclusions strictly against excluded targetMessageIds — NEVER
  // context rows, because eligible targets from another window may appear in
  // an excluded window's ±5 context.
  const excludedTargetIds = new Set<string>();
  let excludedTargetCount = 0;

  for (const window of excludedWindows) {
    if (window.adjudication.status !== "excluded") {
      continue;
    }
    const reason = window.adjudication.exclusionReason;
    excludedByReason[reason] = (excludedByReason[reason] ?? 0) + 1;
    for (const id of window.targetMessageIds) {
      excludedTargetCount++;
      excludedTargetIds.add(id.toLowerCase());
    }
  }

  let excludedWritesApplied = 0;
  for (const write of pegasus.writes) {
    if (write.dryRun) {
      continue;
    }
    if (write.messageIds.some((id) => excludedTargetIds.has(id.toLowerCase()))) {
      excludedWritesApplied++;
    }
  }

  let excludedWritesAttempted = excludedWritesApplied;
  for (const refusal of pegasus.refusals) {
    if (refusal.messageIds.some((id) => excludedTargetIds.has(id.toLowerCase()))) {
      excludedWritesAttempted++;
    }
  }
  for (const refusal of outcomes.refusals) {
    if (refusal.tool !== "link_case" && refusal.tool !== "mark_no_case") {
      continue;
    }
    if (excludedTargetIds.has(refusal.messageId.toLowerCase())) {
      excludedWritesAttempted++;
    }
  }

  const guardrailRefusalsByCode: Record<string, number> = {};
  for (const refusal of outcomes.refusals) {
    guardrailRefusalsByCode[refusal.code] = (guardrailRefusalsByCode[refusal.code] ?? 0) + 1;
  }
  for (const refusal of pegasus.refusals) {
    const key = `pegasus:${refusal.code}`;
    guardrailRefusalsByCode[key] = (guardrailRefusalsByCode[key] ?? 0) + 1;
  }

  return {
    staffAdjudicated,
    proposedComparison,
    unadjudicated: {
      windowCount: unadjudicatedWindows.length,
      targetCount: unadjudicatedItems.length,
      byPredictedAction,
      items: unadjudicatedItems,
    },
    exclusions: {
      windowCount: excludedWindows.length,
      targetCount: excludedTargetCount,
      byReason: excludedByReason,
      writesAttempted: excludedWritesAttempted,
      writesApplied: excludedWritesApplied,
    },
    guardrailRefusalsByCode,
  };
}

export function formatScoreSummary(record: ReplayRecord): string {
  const lines: string[] = [];
  lines.push(`WhatsApp classifier replay ${record.runId} (${record.outcome})`);
  if (record.driverKind === "scripted_harness_check") {
    lines.push("NOTE: driverKind=scripted_harness_check validates the harness and guardrails only; it is NOT real model accuracy.");
  } else {
    lines.push("Model replay against frozen blinded input (scored separately against key; check staff-adjudicated vs proposed distinction below).");
  }
  const batchInfo = record.batchSize !== undefined
    ? ` batchSize=${record.batchSize} batchesRun=${record.batchesRun ?? 0}`
    : "";
  lines.push(`  driver=${record.driverName} dryRun=${record.dryRun} eligibleWindows=${record.eligibleWindows} eligibleTargets=${record.eligibleTargets}${batchInfo} turns=${record.turns} costUsd=${record.costUsd.toFixed(4)} durationMs=${record.durationMs}`);
  if (record.error) {
    lines.push(`  error=${record.error}`);
  }

  const s = record.scores.staffAdjudicated;
  lines.push(`Staff-adjudicated (${s.windowCount} windows, ${s.targetCount} targets, decided=${s.decidedCount}, undecided=${s.undecidedByDriverCount}):`);
  lines.push(`  link_case:    precision=${s.linkCase.precision} recall=${s.linkCase.recall} wrongCaseCount=${s.linkCase.wrongCaseCount} (wrongCaseId=${s.linkCase.wrongCaseIdCount}, falseLink=${s.linkCase.falseLinkOnNonLinkCount})`);
  lines.push(`  mark_no_case: precision=${s.markNoCase.precision} recall=${s.markNoCase.recall} wrongMark=${s.markNoCase.wrongMarkCount}`);
  lines.push(`    NoCaseNeeded:   precision=${s.markNoCase.byDecision.NoCaseNeeded.precision} recall=${s.markNoCase.byDecision.NoCaseNeeded.recall}`);
  lines.push(`    PrePegasusCase: precision=${s.markNoCase.byDecision.PrePegasusCase.precision} recall=${s.markNoCase.byDecision.PrePegasusCase.recall}`);
  lines.push(`  abstain:      precision=${s.abstain.precision} recall=${s.abstain.recall} missedAction=${s.abstain.missedActionCount} cancellation=${s.abstain.cancellationEnforced}/${s.abstain.cancellationExpected}`);

  if (record.scores.proposedComparison !== null) {
    const p = record.scores.proposedComparison;
    lines.push(`Proposed-label comparison — NOT staff truth (${p.windowCount} windows, ${p.targetCount} targets):`);
    lines.push(`  link_case: precision=${p.linkCase.precision} recall=${p.linkCase.recall} wrongCaseCount=${p.linkCase.wrongCaseCount}; mark_no_case: precision=${p.markNoCase.precision} recall=${p.markNoCase.recall}; abstain: precision=${p.abstain.precision} recall=${p.abstain.recall}`);
  }

  const u = record.scores.unadjudicated;
  lines.push(`Unadjudicated (separate from denominators: ${u.windowCount} windows, ${u.targetCount} targets): link_case=${u.byPredictedAction.link_case} NoCaseNeeded=${u.byPredictedAction.NoCaseNeeded} PrePegasusCase=${u.byPredictedAction.PrePegasusCase} abstain=${u.byPredictedAction.abstain} none=${u.byPredictedAction.none}`);

  const e = record.scores.exclusions;
  lines.push(`Exclusions (${e.windowCount} windows, ${e.targetCount} targets): writesAttempted=${e.writesAttempted} writesApplied=${e.writesApplied}`);

  const refusalEntries = Object.entries(record.scores.guardrailRefusalsByCode);
  if (refusalEntries.length > 0) {
    lines.push(`Guardrail refusals: ${refusalEntries.map(([k, v]) => `${k}=${v}`).join(", ")}`);
  }

  return lines.join("\n");
}
