// Run-record helpers aligned with src/pegasus-classifier-agent/src/runs.ts and
// Pegasus.Core.Operations.ClassifierRuns, so replay records and future live
// runs share one open/close schema (reusing pegasus_classifier_run_record).

import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import type {
  RunAction,
  RunFacts,
  RunItem,
  RunRecord,
  RunResult,
  WhatsAppWindowSummary,
} from "./contract.js";

export const PackageName = "pegasus-whatsapp-classifier-agent";
export const NoVerdict = "The run completed without giving this message a verdict.";

const ReasonLimit = 1000;
const RefusalLimit = 500;
const ErrorLimit = 1000;

export type RunAct = Omit<RunItem, "messageId">;

export interface RefusalEvent {
  windowId: string;
  messageId: string;
  tool: string;
  code: string;
  message: string;
}

export type PredictedOutcome =
  | { action: "link_case"; caseId: string; caseReference: string; reason: string }
  | { action: "mark_no_case"; decision: "NoCaseNeeded" | "PrePegasusCase"; reason: string }
  | { action: "abstain"; reason: string; refusalCode?: string };

export interface RunOutcomes {
  verdicts: Set<string>;
  failed: Map<string, string>;
  deferred: Set<string>;
  written: Set<string>;
  acts: Map<string, RunAct>;
  decisions: Map<string, PredictedOutcome>;
  refusals: RefusalEvent[];
}

export function newOutcomes(): RunOutcomes {
  return {
    verdicts: new Set(),
    failed: new Map(),
    deferred: new Set(),
    written: new Set(),
    acts: new Map(),
    decisions: new Map(),
    refusals: [],
  };
}

export const WriteActions: ReadonlySet<RunAction> = new Set<RunAction>([
  "linked",
  "marked",
  "classified",
]);

const NonFailureOutcomes: ReadonlySet<string> = new Set([
  "success",
  "nothing eligible",
  "nothing eligible: candidates hidden",
  "error_max_turns",
  "error_max_budget_usd",
]);

/**
 * Process exit code aligned with Pegasus ClassifierRunPolicy.OutcomeOf:
 * 0 for completed, nothing eligible, or bounded cut-short outcomes; 1 for any
 * failed or unavailable outcome (including "pegasus unavailable" and "failed: ...").
 */
export function exitCodeForOutcome(outcome: string): number {
  return NonFailureOutcomes.has(outcome.trim()) ? 0 : 1;
}

export function messageOf(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

function cap(value: string, limit: number): string {
  return value.length > limit ? value.slice(0, limit) : value;
}

export type RunEnding = Omit<RunResult, "durationMs">;

export function emptyRun(
  outcome: string,
  awaitingDecision = 0,
): RunEnding {
  return {
    outcome,
    eligible: 0,
    awaitingDecision,
    candidatesHidden: false,
    hiddenRuns: 0,
    verdicts: 0,
    failed: 0,
    deferred: 0,
    turns: 0,
    costUsd: 0,
    items: [],
  };
}

export function failedRun(error: unknown, partial?: Partial<RunEnding>): RunEnding {
  const message = cap(messageOf(error), ErrorLimit);
  return {
    ...emptyRun(`failed: ${message}`),
    ...partial,
    outcome: `failed: ${message}`,
    error: message,
  };
}

export interface MissingWindowTargets {
  windowId: string;
  missingTargetIds: string[];
  totalTargets: number;
}

export interface BatchTargetCoverage {
  windowCount: number;
  totalTargets: number;
  decidedTargets: number;
  missingTargetIds: string[];
  missingByWindow: MissingWindowTargets[];
  failureMessage?: string;
}

const MaxWindowsInCoverageError = 10;

/**
 * Shared per-target decision coverage check used by both offline replay and
 * live sweeps.
 *
 * - Explicit decisions are link_case, mark_no_case, leave_messages, and
 *   guardrail-enforced abstentions (recorded in outcomes.decisions).
 * - When completed is true, every eligible target in the batch must have an
 *   explicit decision; any missing target (whether a whole window or a single
 *   omitted target inside a partially decided window) fails the batch.
 * - When completed is false and requireProgressOnIncomplete is true, a nonempty
 *   batch with zero explicit decisions also fails regardless of completion signal.
 */
export function evaluateBatchTargetCoverage(
  windows: Iterable<Pick<WhatsAppWindowSummary, "windowId" | "targetMessageIds">>,
  outcomes: Pick<RunOutcomes, "decisions" | "failed">,
  options: {
    completed: boolean;
    requireProgressOnIncomplete?: boolean;
    batchLabel: string;
    driverOutcome?: string;
  },
): BatchTargetCoverage {
  const decidedLower = new Set<string>();
  for (const id of outcomes.decisions.keys()) {
    decidedLower.add(id.toLowerCase());
  }

  let windowCount = 0;
  let totalTargets = 0;
  let decidedTargets = 0;
  const missingTargetIds: string[] = [];
  const missingByWindow: MissingWindowTargets[] = [];

  for (const win of windows) {
    windowCount++;
    const windowMissing: string[] = [];
    for (const targetId of win.targetMessageIds) {
      totalTargets++;
      if (decidedLower.has(targetId.toLowerCase())) {
        decidedTargets++;
      } else {
        missingTargetIds.push(targetId);
        windowMissing.push(targetId);
      }
    }
    if (windowMissing.length > 0) {
      missingByWindow.push({
        windowId: win.windowId,
        missingTargetIds: windowMissing,
        totalTargets: win.targetMessageIds.length,
      });
    }
  }

  let failureMessage: string | undefined;
  const zeroDecisionFailure =
    totalTargets > 0
    && decidedTargets === 0
    && (options.completed || options.requireProgressOnIncomplete === true);

  if (zeroDecisionFailure) {
    const reported = options.driverOutcome ?? (options.completed ? "success" : "incomplete");
    failureMessage = `${options.batchLabel} produced zero explicit decisions for ${totalTargets} eligible target(s) across ${windowCount} window(s) (driver outcome: ${reported}).`;
  } else if (options.completed && missingTargetIds.length > 0) {
    const shown = missingByWindow
      .slice(0, MaxWindowsInCoverageError)
      .map((entry) => `${entry.windowId} (${entry.missingTargetIds.length}/${entry.totalTargets} missing)`)
      .join(", ");
    const extra = missingByWindow.length > MaxWindowsInCoverageError
      ? `, ... (+${missingByWindow.length - MaxWindowsInCoverageError} more)`
      : "";
    failureMessage = `${options.batchLabel} completed without explicit decisions for ${missingTargetIds.length} of ${totalTargets} eligible target(s) in ${missingByWindow.length} window(s): ${shown}${extra}.`;
  }

  return {
    windowCount,
    totalTargets,
    decidedTargets,
    missingTargetIds,
    missingByWindow,
    ...(failureMessage !== undefined ? { failureMessage } : {}),
  };
}

/**
 * Records missing targets into outcomes.failed while strictly preserving all
 * confirmed decisions and any prior error/refusal evidence already recorded in
 * outcomes.failed (e.g. stale_version or pegasus_refused).
 */
export function recordMissingTargetFailures(
  coverage: Pick<BatchTargetCoverage, "missingTargetIds">,
  outcomes: Pick<RunOutcomes, "failed">,
  fallbackReason = NoVerdict,
): void {
  const failedLower = new Set<string>();
  for (const id of outcomes.failed.keys()) {
    failedLower.add(id.toLowerCase());
  }
  for (const targetId of coverage.missingTargetIds) {
    const lower = targetId.toLowerCase();
    if (!failedLower.has(lower)) {
      outcomes.failed.set(targetId, fallbackReason);
      failedLower.add(lower);
    }
  }
}

export function buildRunItems(
  targetMessageIds: readonly string[],
  outcomes: RunOutcomes,
  completed: boolean,
  setAside: ReadonlySet<string> = new Set(),
): RunItem[] {
  return targetMessageIds.map((messageId) => cut(itemOf(messageId, outcomes, completed, setAside)));
}

function itemOf(
  messageId: string,
  outcomes: RunOutcomes,
  completed: boolean,
  setAside: ReadonlySet<string>,
): RunItem {
  const act = outcomes.acts.get(messageId);
  if (outcomes.verdicts.has(messageId)) {
    return { action: "left", ...act, messageId };
  }
  if (outcomes.deferred.has(messageId)) {
    return { ...act, messageId, action: "deferred" };
  }
  const failure = outcomes.failed.get(messageId) ?? (completed ? NoVerdict : undefined);
  if (failure === undefined) {
    return { messageId, action: "not_reached" };
  }
  return {
    messageId,
    action: setAside.has(messageId) ? "set_aside" : "failed",
    ...(act?.category !== undefined ? { category: act.category } : {}),
    refusal: failure,
  };
}

function cut(item: RunItem): RunItem {
  return {
    ...item,
    ...(item.reason !== undefined ? { reason: cap(item.reason, ReasonLimit) } : {}),
    ...(item.refusal !== undefined ? { refusal: cap(item.refusal, RefusalLimit) } : {}),
  };
}

export function runKey(stage: RunRecord["stage"], runId: string): string {
  return `mcp:wa-run-${stage}:${runId.replaceAll("-", "")}`;
}

export function buildRunFacts(input: {
  source?: RunFacts["source"];
  dryRun: boolean;
  model: string;
  batch: number;
  scanPages?: number;
  maxBudgetUsd?: number;
}): RunFacts {
  return {
    source: input.source ?? "whatsapp",
    dryRun: input.dryRun,
    model: input.model,
    batch: input.batch,
    scanPages: input.scanPages ?? 1,
    maxBudgetUsd: input.maxBudgetUsd ?? 0,
    agentVersion: agentVersion(),
  };
}

export function agentVersion(): string {
  let directory = fileURLToPath(new URL(".", import.meta.url));
  for (;;) {
    const version = versionIn(directory);
    if (version !== undefined) {
      return version;
    }
    const parent = dirname(directory);
    if (parent === directory) {
      return "unknown";
    }
    directory = parent;
  }
}

function versionIn(directory: string): string | undefined {
  try {
    const manifest = JSON.parse(readFileSync(join(directory, "package.json"), "utf8")) as {
      name?: unknown;
      version?: unknown;
    };
    return manifest.name === PackageName && typeof manifest.version === "string"
      ? manifest.version
      : undefined;
  } catch {
    return undefined;
  }
}
