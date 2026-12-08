// Offline WhatsApp classifier replay runner and CLI:
//   npm run build && npm run replay -- <fixture-or-blinded-input.json> [--key <key.json>] [--mode smoke|scripted|model] [--script <actions.json>] [--model <id>] [--batch <n>] [--max-budget-usd <n>] [--max-total-budget-usd <n>] [--dry-run] [--window <id> ...] [--out <record.json>]
//
// Runs strictly offline against FixtureWhatsAppPegasus (nothing reaches Pegasus).
// Pages through eligible windows in bounded cursor order (WA_CLASSIFIER_BATCH,
// default 10, max 50) using fresh bounded model calls per batch, retains
// aggregate scores/costs/outcomes over the full frozen input, fails nonempty
// batches with zero explicit decisions, and exits non-zero on failure.

import { createHash, randomUUID } from "node:crypto";
import { mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { runModelAgent, type ModelAgentOptions, type ModelAgentResult } from "./agent.js";
import {
  DefaultBatchWindows,
  DefaultMaxBudgetUsd,
  DefaultModel,
  MaximumBatchWindows,
  MaximumScanPages,
} from "./config.js";
import type { WhatsAppCandidateCase, WhatsAppWindowMessage, WhatsAppWindowSummary } from "./contract.js";
import {
  combineBlindedInputAndKey,
  FixtureWhatsAppPegasus,
  parseBlindedReplayInput,
  parseReplayFixture,
  type ReplayFixture,
} from "./fixture.js";
import { detectCancellationWording } from "./guardrails.js";
import { MemoryReviewedStore, reviewedAt, type ScanCursor } from "./reviewed.js";
import { collectWindowBatch } from "./run.js";
import {
  agentVersion,
  buildRunFacts,
  buildRunItems,
  emptyRun,
  evaluateBatchTargetCoverage,
  exitCodeForOutcome,
  failedRun,
  messageOf,
  newOutcomes,
  recordMissingTargetFailures,
  runKey,
  type RunEnding,
  type RunOutcomes,
} from "./runs.js";
import {
  formatScoreSummary,
  scoreReplay,
  type DriverKind,
  type ReplayRecord,
} from "./scoring.js";
import {
  createToolCaller,
  createWhatsAppClassifierServer,
  createWhatsAppClassifierTools,
  type Logger,
  type ToolCallResult,
  type WhatsAppWindowReadPage,
} from "./tools.js";

export type { ToolCallResult };

export interface ReplayDriverContext {
  windows: readonly WhatsAppWindowSummary[];
  server: ReturnType<typeof createWhatsAppClassifierServer>;
  log: Logger;
  callTool(name: string, args: Record<string, unknown>): Promise<ToolCallResult>;
  batchIndex: number;
  maxBudgetUsd?: number;
  /** Eligible windowIds across the full replay (used by scripted harness routing; never sent to the model). */
  readonly allEligibleWindowIds?: ReadonlySet<string>;
}

export interface ReplayDriverOutput {
  completed: boolean;
  outcome?: string;
  turns: number;
  costUsd: number;
  summary?: string;
}

export interface ReplayDriver {
  kind: DriverKind;
  name: string;
  readonly maxBudgetUsd?: number;
  run(context: ReplayDriverContext): Promise<ReplayDriverOutput>;
}

export interface ModelReplayDriverOptions {
  anthropicApiKey: string;
  model?: string;
  maxBudgetUsd?: number;
  runAgentFn?: (
    options: ModelAgentOptions,
    context: ReplayDriverContext,
  ) => Promise<ModelAgentResult>;
}

/**
 * Shared model replay driver: calls the exact same runModelAgent + prompt +
 * constrained MCP server as run.ts against the frozen blinded fixture double,
 * tagged driverKind="model_replay" (distinct from scripted_harness_check).
 */
export function createModelReplayDriver(options: ModelReplayDriverOptions): ReplayDriver {
  const model = options.model ?? DefaultModel;
  const perCallMaxBudgetUsd = options.maxBudgetUsd ?? DefaultMaxBudgetUsd;
  const invoke = options.runAgentFn ?? runModelAgent;
  return {
    kind: "model_replay",
    name: model,
    maxBudgetUsd: perCallMaxBudgetUsd,
    async run(context) {
      const effectiveBudgetUsd = context.maxBudgetUsd !== undefined
        ? Math.min(perCallMaxBudgetUsd, context.maxBudgetUsd)
        : perCallMaxBudgetUsd;
      const batchTargetCount = context.windows.reduce((sum, win) => sum + win.targetMessageIds.length, 0);
      const res = await invoke(
        {
          anthropicApiKey: options.anthropicApiKey,
          model,
          maxBudgetUsd: effectiveBudgetUsd,
          server: context.server,
          windowCount: context.windows.length,
          targetCount: batchTargetCount,
          log: context.log,
        },
        context,
      );
      return {
        completed: res.completed,
        outcome: res.outcome,
        turns: res.turns,
        costUsd: res.costUsd,
        summary: res.summary,
      };
    },
  };
}

export interface ScriptedToolCall {
  tool: string;
  args: Record<string, unknown>;
}

export interface ScriptedActionFile {
  calls: ScriptedToolCall[];
  completed?: boolean;
  outcome?: string;
  summary?: string;
}

export interface RunReplayOptions {
  fixture: ReplayFixture;
  fixtureRawText?: string;
  windowIds?: readonly string[];
  dryRun?: boolean;
  batch?: number;
  maxTotalBudgetUsd?: number;
  driver?: ReplayDriver;
  outPath?: string;
  log?: Logger;
  now?: () => Date;
  runId?: string;
}

export interface RunReplayResult {
  record: ReplayRecord;
  outcomes: RunOutcomes;
  pegasus: FixtureWhatsAppPegasus;
  writtenPath?: string;
}

/**
 * Creates a deterministic scripted driver from an explicit list of tool calls,
 * used in CI tests and operator harness checks to exercise every tool and
 * guardrail path without network or model calls.
 *
 * Across paged batches, window-specific calls (args.windowId) are routed only
 * to the batch that owns that eligible window so legitimate multi-batch scripts
 * do not trigger spurious outside_batch refusals, while intentional calls for
 * truly unlisted/excluded windows still run once.
 */
export function createScriptedDriver(
  script: ScriptedActionFile,
  name = "scripted-calls",
): ReplayDriver {
  const ranUnlistedSteps = new Set<number>();
  const ranNonWindowSteps = new Set<number>();
  return {
    kind: "scripted_harness_check",
    name,
    async run(context) {
      const batchWindowIds = new Set(context.windows.map((w) => w.windowId));
      let turns = 0;
      for (let i = 0; i < script.calls.length; i++) {
        const step = script.calls[i];
        if (!step) {
          continue;
        }
        const rawWindowId = step.args.windowId;
        const stepWindowId = typeof rawWindowId === "string" && rawWindowId.trim().length > 0
          ? rawWindowId.trim()
          : undefined;

        if (stepWindowId !== undefined) {
          if (batchWindowIds.has(stepWindowId)) {
            turns++;
            await context.callTool(step.tool, step.args);
          } else if (context.allEligibleWindowIds?.has(stepWindowId)) {
            // Belongs to another eligible batch; will execute when that batch runs.
            continue;
          } else if (!ranUnlistedSteps.has(i)) {
            // Truly unlisted or excluded window (intentional negative test): run once.
            ranUnlistedSteps.add(i);
            turns++;
            await context.callTool(step.tool, step.args);
          }
          continue;
        }

        if (step.tool === "list_eligible_windows") {
          turns++;
          await context.callTool(step.tool, step.args);
          continue;
        }

        if (!ranNonWindowSteps.has(i)) {
          ranNonWindowSteps.add(i);
          turns++;
          await context.callTool(step.tool, step.args);
        }
      }
      return {
        completed: script.completed ?? true,
        ...(script.outcome !== undefined ? { outcome: script.outcome } : {}),
        turns,
        costUsd: 0,
        summary: script.summary ?? `Executed ${turns} scripted tool call(s).`,
      };
    },
  };
}

/**
 * Default deterministic smoke driver for CLI/CI harness verification:
 * reads every eligible window strictly through the blind tool interface
 * (never reading fixture labels), checks cancellation wording, and leaves
 * windows for staff when evidence is not trivially settled. This exercises the
 * full tool + guardrail + scoring + recording pipeline with zero model calls.
 */
export function createSmokeCheckDriver(): ReplayDriver {
  return {
    kind: "scripted_harness_check",
    name: "smoke-check-driver",
    async run(context) {
      let turns = 1;
      await context.callTool("list_eligible_windows", {});

      for (const summary of context.windows) {
        let pageCursor: string | null = null;
        let resolvedSummary: WhatsAppWindowSummary | undefined;
        let candidateCases: WhatsAppCandidateCase[] = [];
        const allMessages: WhatsAppWindowMessage[] = [];
        let metadataChunks: string[] = [];
        const messageChunks = new Map<string, string[]>();
        let readFailed = false;

        for (;;) {
          turns++;
          const readResult = await context.callTool(
            "read_window",
            pageCursor !== null
              ? { windowId: summary.windowId, cursor: pageCursor }
              : { windowId: summary.windowId },
          );
          if (readResult.isError) {
            readFailed = true;
            break;
          }
          const page = JSON.parse(readResult.text) as WhatsAppWindowReadPage;
          if (page.overflowFragment) {
            const frag = page.overflowFragment;
            if (frag.kind === "metadata") {
              metadataChunks.push(frag.jsonChunk);
              if (frag.partIndex === frag.totalParts - 1) {
                const parsedMeta = JSON.parse(metadataChunks.join("")) as {
                  summary: WhatsAppWindowSummary;
                  candidateCases: WhatsAppCandidateCase[];
                };
                resolvedSummary = parsedMeta.summary;
                candidateCases = parsedMeta.candidateCases;
                metadataChunks = [];
              }
            } else {
              const key = frag.messageId ?? String(page.page.startIndex);
              const chunks = messageChunks.get(key) ?? [];
              chunks.push(frag.jsonChunk);
              messageChunks.set(key, chunks);
              if (frag.partIndex === frag.totalParts - 1) {
                allMessages.push(JSON.parse(chunks.join("")) as WhatsAppWindowMessage);
                messageChunks.delete(key);
              }
            }
          } else {
            if (!resolvedSummary) {
              resolvedSummary = page.summary;
              candidateCases = page.candidateCases;
            }
            allMessages.push(...page.messages);
          }
          if (!page.page?.hasMore || !page.page.nextCursor) {
            break;
          }
          pageCursor = page.page.nextCursor;
        }
        if (readFailed || !resolvedSummary) {
          continue;
        }
        const detail = {
          summary: resolvedSummary,
          messages: allMessages,
          candidateCases,
        };
        const targetIds = detail.summary.targetMessageIds;
        if (targetIds.length === 0) {
          continue;
        }

        // Exercise cancellation guardrail explicitly when cancellation wording appears.
        const cancelCheck = detectCancellationWording(detail.messages);
        if (cancelCheck.matched) {
          turns++;
          await context.callTool("leave_messages", {
            windowId: summary.windowId,
            messageIds: targetIds,
            reason: `Cancellation wording detected ('${cancelCheck.matchedPhrase ?? "cancel"}'); left for staff.`,
          });
          continue;
        }

        // Conservative smoke rule: if exactly one non-archived candidate Case matches a
        // target's registration or merged plate read, link; otherwise leave for staff.
        const openCandidates = detail.candidateCases.filter((c) => !c.archived);
        const targetSet = new Set(targetIds.map((id) => id.toLowerCase()));
        const targetMessages = detail.messages.filter((m) => targetSet.has(m.messageId.toLowerCase()));
        const mergedRefs = new Set<string>();
        const targetRegs = new Set<string>();
        for (const msg of targetMessages) {
          if (msg.photoPlateRead?.imageIntakeMergedCaseRef) {
            mergedRefs.add(msg.photoPlateRead.imageIntakeMergedCaseRef.toLowerCase());
          }
          for (const reg of msg.registrations) {
            targetRegs.add(reg.replace(/[\s-]+/g, "").toLowerCase());
          }
          for (const reg of msg.photoPlateRead?.registrations ?? []) {
            targetRegs.add(reg.replace(/[\s-]+/g, "").toLowerCase());
          }
        }

        const matchedCases = openCandidates.filter((c) => {
          const byMerged = mergedRefs.has(c.caseReference.toLowerCase());
          const byReg = c.registration !== null
            && targetRegs.has(c.registration.replace(/[\s-]+/g, "").toLowerCase());
          return byMerged || byReg;
        });

        turns++;
        if (matchedCases.length === 1 && matchedCases[0] !== undefined) {
          await context.callTool("link_case", {
            windowId: summary.windowId,
            caseId: matchedCases[0].caseId,
            messageIds: targetIds,
            reason: `Smoke check matched single open candidate Case ${matchedCases[0].caseReference}.`,
          });
        } else {
          await context.callTool("leave_messages", {
            windowId: summary.windowId,
            messageIds: targetIds,
            reason: "Smoke check driver leaves non-trivial window for staff.",
          });
        }
      }

      return {
        completed: true,
        turns,
        costUsd: 0,
        summary: `Smoke check inspected ${context.windows.length} eligible window(s).`,
      };
    },
  };
}

const BudgetEpsilon = 1e-6;

/**
 * Exit code for replay CLI runs: non-zero when an error was recorded or when
 * the outcome is not an accepted non-failure ClassifierRunPolicy outcome.
 */
export function replayExitCode(record: Pick<ReplayRecord, "outcome" | "error">): number {
  return record.error !== undefined ? 1 : exitCodeForOutcome(record.outcome);
}

export async function runReplay(options: RunReplayOptions): Promise<RunReplayResult> {
  const rawBatch = options.batch ?? DefaultBatchWindows;
  if (!Number.isInteger(rawBatch) || rawBatch <= 0 || rawBatch > MaximumBatchWindows) {
    throw new Error(`batch must be an integer between 1 and ${MaximumBatchWindows}.`);
  }
  const batchSize = rawBatch;

  const maxTotalBudgetUsd = options.maxTotalBudgetUsd;
  if (maxTotalBudgetUsd !== undefined && (!Number.isFinite(maxTotalBudgetUsd) || maxTotalBudgetUsd <= 0)) {
    throw new Error("maxTotalBudgetUsd must be a positive number.");
  }

  const now = options.now ?? (() => new Date());
  const startedAt = now();
  const runId = options.runId ?? randomUUID();
  const dryRun = options.dryRun ?? false;
  const driver = options.driver ?? createSmokeCheckDriver();
  const log: Logger = options.log ?? (() => {});

  // Preserve the prior single-call spending envelope when maxTotalBudgetUsd is
  // not supplied: a model driver's per-call cap (default $2 or explicit
  // --max-budget-usd) caps the whole run unless --max-total-budget-usd widens it.
  const effectiveTotalBudgetUsd = maxTotalBudgetUsd ?? driver.maxBudgetUsd;

  const filterIds = options.windowIds;
  const filteredFixture: ReplayFixture = filterIds && filterIds.length > 0
    ? {
        ...options.fixture,
        windows: options.fixture.windows.filter((w) => filterIds.includes(w.windowId)),
      }
    : options.fixture;

  const rawForHash = options.fixtureRawText ?? JSON.stringify(filteredFixture);
  const fixtureSha256 = createHash("sha256").update(rawForHash, "utf8").digest("hex");

  const pegasus = new FixtureWhatsAppPegasus(filteredFixture, { dryRun });
  const outcomes = newOutcomes();

  // Baseline eligible inventory taken once before any mutations (never handed to the model).
  const baselinePage = await pegasus.listEligibleWindows();
  const baselineWindowIds = baselinePage.items.map((w) => w.windowId);
  const baselineWindowIdSet = new Set(baselineWindowIds);
  const baselineTargetIds: string[] = [];
  const seenBaselineTargets = new Set<string>();
  for (const win of baselinePage.items) {
    for (const targetId of win.targetMessageIds) {
      const lower = targetId.toLowerCase();
      if (!seenBaselineTargets.has(lower)) {
        seenBaselineTargets.add(lower);
        baselineTargetIds.push(targetId);
      }
    }
  }

  const openFacts = buildRunFacts({
    dryRun,
    model: `${driver.kind}:${driver.name}`,
    batch: batchSize,
    scanPages: 1,
    maxBudgetUsd: effectiveTotalBudgetUsd ?? 0,
  });

  await pegasus.recordRun({
    runId,
    stage: "open",
    operationKey: runKey("open", runId),
    facts: openFacts,
  });

  const replayReviewed = new MemoryReviewedStore();
  const seenCursors = new Set<string>();
  const scanPages = Math.max(MaximumScanPages, Math.ceil(filteredFixture.windows.length / 100) + 2);

  let cursor: ScanCursor | null = null;
  let totalTurns = 0;
  let totalCostUsd = 0;
  let batchesRun = 0;
  const batchSummaries: string[] = [];
  let completed = true;
  let finalOutcome = "success";
  let errorMessage: string | undefined;

  if (baselineWindowIds.length > 0) {
    while (true) {
      const collected = await collectWindowBatch(
        { batch: batchSize, scanPages },
        pegasus,
        replayReviewed,
        cursor,
        { wrapToHead: false },
      );
      const nextCursor = collected.nextCursor;

      if (collected.batch.size === 0) {
        if (nextCursor === null || seenCursors.has(nextCursor.beforeId)) {
          break;
        }
        seenCursors.add(nextCursor.beforeId);
        cursor = nextCursor;
        continue;
      }

      let batchBudgetUsd: number | undefined;
      if (effectiveTotalBudgetUsd !== undefined) {
        const remaining = effectiveTotalBudgetUsd - totalCostUsd;
        if (remaining <= BudgetEpsilon) {
          completed = false;
          finalOutcome = "error_max_budget_usd";
          batchSummaries.push(
            `Total replay budget ($${effectiveTotalBudgetUsd.toFixed(2)}) reached after ${batchesRun} batch(es).`,
          );
          break;
        }
        batchBudgetUsd = remaining;
      }

      const batchTargetIds = [...collected.batch.values()].flatMap((w) => w.targetMessageIds);
      for (const targetId of batchTargetIds) {
        const fp = collected.fingerprints.get(targetId) ?? targetId;
        await replayReviewed.set(targetId, reviewedAt(fp));
      }

      batchesRun++;
      const batchIndex = batchesRun;

      const toolOptions = {
        runId,
        pegasus,
        batch: collected.batch,
        outcomes,
        dryRun,
        log,
        now: () => now().toISOString(),
      };
      const tools = createWhatsAppClassifierTools(toolOptions);
      const server = createWhatsAppClassifierServer(toolOptions);
      const callTool = createToolCaller(tools);

      log("replay batch start", {
        batchIndex,
        windows: collected.batch.size,
        targets: batchTargetIds.length,
        ...(batchBudgetUsd !== undefined ? { remainingBudgetUsd: Number(batchBudgetUsd.toFixed(6)) } : {}),
      });

      let driverOut: ReplayDriverOutput;
      try {
        driverOut = await driver.run({
          windows: [...collected.batch.values()],
          server,
          log,
          callTool,
          batchIndex,
          ...(batchBudgetUsd !== undefined ? { maxBudgetUsd: batchBudgetUsd } : {}),
          allEligibleWindowIds: baselineWindowIdSet,
        });
      } catch (error) {
        errorMessage = messageOf(error);
        completed = false;
        break;
      }

      totalTurns += driverOut.turns;
      totalCostUsd += driverOut.costUsd;
      if (driverOut.summary) {
        batchSummaries.push(driverOut.summary);
      }

      // Shared per-target coverage check (also enforced in live run.ts):
      // - When driver reports completion, EVERY eligible target in the batch
      //   must have an explicit link_case, mark_no_case, or leave_messages decision
      //   (including guardrail-enforced abstentions).
      // - For model_replay, a nonempty batch with zero explicit decisions fails
      //   regardless of completion signal.
      const coverage = evaluateBatchTargetCoverage(collected.batch.values(), outcomes, {
        completed: driverOut.completed,
        requireProgressOnIncomplete: driver.kind === "model_replay",
        batchLabel: `Batch ${batchIndex}`,
        driverOutcome: driverOut.outcome,
      });

      log("replay batch complete", {
        batchIndex,
        windows: collected.batch.size,
        targets: coverage.totalTargets,
        decided: coverage.decidedTargets,
        missingTargets: coverage.missingTargetIds.length,
        missingWindows: coverage.missingByWindow.length,
        completed: driverOut.completed,
        outcome: driverOut.outcome ?? (driverOut.completed ? "success" : "incomplete"),
        turns: driverOut.turns,
        costUsd: driverOut.costUsd,
        totalCostUsd,
      });

      if (coverage.failureMessage !== undefined) {
        errorMessage = coverage.failureMessage;
        recordMissingTargetFailures(coverage, outcomes);
        completed = false;
        break;
      }

      if (!driverOut.completed) {
        completed = false;
        finalOutcome = driverOut.outcome ?? "error_max_turns";
        break;
      }

      if (nextCursor === null || seenCursors.has(nextCursor.beforeId)) {
        break;
      }
      seenCursors.add(nextCursor.beforeId);
      cursor = nextCursor;
    }
  }

  let ending: RunEnding;
  if (baselineWindowIds.length === 0) {
    completed = true;
    // Aligned with run.ts and #2523 ClassifierRunPolicy.OutcomeOf.
    ending = emptyRun("nothing eligible", 0);
  } else if (errorMessage !== undefined) {
    const items = buildRunItems(baselineTargetIds, outcomes, false);
    ending = failedRun(new Error(errorMessage), {
      eligible: baselineTargetIds.length,
      awaitingDecision: 0,
      verdicts: outcomes.verdicts.size,
      failed: outcomes.failed.size,
      deferred: outcomes.deferred.size,
      turns: totalTurns,
      costUsd: totalCostUsd,
      ...(batchSummaries.length > 0 ? { summary: batchSummaries.join(" | ") } : {}),
      items,
    });
  } else {
    const items = buildRunItems(baselineTargetIds, outcomes, completed);
    const runOutcome = completed ? "success" : finalOutcome;
    ending = {
      outcome: runOutcome,
      eligible: baselineTargetIds.length,
      awaitingDecision: 0,
      candidatesHidden: false,
      hiddenRuns: 0,
      verdicts: outcomes.verdicts.size,
      failed: outcomes.failed.size,
      deferred: outcomes.deferred.size,
      turns: totalTurns,
      costUsd: totalCostUsd,
      ...(batchSummaries.length > 0 ? { summary: batchSummaries.join(" | ") } : {}),
      items,
    };
  }

  const finishedAt = now();
  const durationMs = Math.max(0, finishedAt.getTime() - startedAt.getTime());
  const closeFacts = {
    ...openFacts,
    scanPages: Math.max(1, batchesRun),
  };

  await pegasus.recordRun({
    runId,
    stage: "close",
    operationKey: runKey("close", runId),
    facts: closeFacts,
    result: {
      ...ending,
      durationMs,
    },
  });

  const scores = scoreReplay(filteredFixture, outcomes, pegasus);
  const record: ReplayRecord = {
    schemaVersion: 1,
    runId,
    recordedAtUtc: finishedAt.toISOString(),
    agentVersion: agentVersion(),
    fixtureSha256,
    fixtureSource: filteredFixture.source,
    driverKind: driver.kind,
    driverName: driver.name,
    dryRun,
    outcome: ending.outcome,
    completed,
    ...(errorMessage !== undefined ? { error: errorMessage } : {}),
    ...(ending.summary !== undefined ? { summary: ending.summary } : {}),
    eligibleWindows: baselineWindowIds.length,
    eligibleTargets: baselineTargetIds.length,
    batchSize,
    batchesRun,
    turns: ending.turns,
    costUsd: ending.costUsd,
    durationMs,
    scores,
    writes: [...pegasus.writes],
    pegasusRefusals: [...pegasus.refusals],
    toolRefusals: [...outcomes.refusals],
    runRecords: [...pegasus.runRecords],
  };

  let writtenPath: string | undefined;
  if (options.outPath) {
    mkdirSync(dirname(options.outPath), { recursive: true });
    writeFileSync(options.outPath, `${JSON.stringify(record, null, 2)}\n`, "utf8");
    writtenPath = options.outPath;
  }

  return { record, outcomes, pegasus, writtenPath };
}

export interface ParsedCliArgs {
  fixturePath: string;
  keyPath?: string;
  mode: "smoke" | "scripted" | "model";
  scriptPath?: string;
  model?: string;
  batch?: number;
  maxBudgetUsd?: number;
  maxTotalBudgetUsd?: number;
  dryRun: boolean;
  windowIds: string[];
  outPath?: string;
}

export interface ResolvedReplayRuntimeConfig {
  batch: number;
  perCallMaxBudgetUsd: number;
  maxTotalBudgetUsd?: number;
}

export function resolveReplayRuntimeConfig(
  parsed: Pick<ParsedCliArgs, "mode" | "batch" | "maxBudgetUsd" | "maxTotalBudgetUsd">,
  env: Readonly<Record<string, string | undefined>> = process.env,
): ResolvedReplayRuntimeConfig {
  let batch: number;
  if (parsed.batch !== undefined) {
    batch = parsed.batch;
  } else {
    const rawBatchEnv = env.WA_CLASSIFIER_BATCH?.trim();
    if (rawBatchEnv) {
      const value = Number(rawBatchEnv);
      if (!Number.isInteger(value) || value <= 0 || value > MaximumBatchWindows) {
        throw new Error(`WA_CLASSIFIER_BATCH must be an integer between 1 and ${MaximumBatchWindows}.`);
      }
      batch = value;
    } else {
      batch = DefaultBatchWindows;
    }
  }

  let perCallMaxBudgetUsd: number;
  if (parsed.maxBudgetUsd !== undefined) {
    perCallMaxBudgetUsd = parsed.maxBudgetUsd;
  } else {
    const rawPerCallEnv = env.WA_CLASSIFIER_MAX_BUDGET_USD?.trim();
    if (rawPerCallEnv) {
      const value = Number(rawPerCallEnv);
      if (!Number.isFinite(value) || value <= 0) {
        throw new Error("WA_CLASSIFIER_MAX_BUDGET_USD must be a positive number.");
      }
      perCallMaxBudgetUsd = value;
    } else {
      perCallMaxBudgetUsd = DefaultMaxBudgetUsd;
    }
  }

  let maxTotalBudgetUsd: number | undefined;
  if (parsed.maxTotalBudgetUsd !== undefined) {
    maxTotalBudgetUsd = parsed.maxTotalBudgetUsd;
  } else {
    const rawTotalEnv = env.WA_CLASSIFIER_MAX_TOTAL_BUDGET_USD?.trim();
    if (rawTotalEnv) {
      const value = Number(rawTotalEnv);
      if (!Number.isFinite(value) || value <= 0) {
        throw new Error("WA_CLASSIFIER_MAX_TOTAL_BUDGET_USD must be a positive number.");
      }
      maxTotalBudgetUsd = value;
    } else if (parsed.mode === "model") {
      // Preserve the prior replay invocation's effective whole-run budget
      // (default $2 or explicit --max-budget-usd) when no separate total cap is given.
      maxTotalBudgetUsd = perCallMaxBudgetUsd;
    }
  }

  return {
    batch,
    perCallMaxBudgetUsd,
    ...(maxTotalBudgetUsd !== undefined ? { maxTotalBudgetUsd } : {}),
  };
}

export function parseCliArgs(argv: readonly string[]): ParsedCliArgs {
  let fixturePath: string | undefined;
  let keyPath: string | undefined;
  let mode: "smoke" | "scripted" | "model" | undefined;
  let scriptPath: string | undefined;
  let model: string | undefined;
  let batch: number | undefined;
  let maxBudgetUsd: number | undefined;
  let maxTotalBudgetUsd: number | undefined;
  let dryRun = false;
  const windowIds: string[] = [];
  let outPath: string | undefined;

  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if (arg === undefined) {
      continue;
    }
    if (arg === "--dry-run") {
      dryRun = true;
    } else if (arg === "--key") {
      const next = argv[++i];
      if (!next) {
        throw new Error("--key requires a file path.");
      }
      keyPath = next;
    } else if (arg === "--mode") {
      const next = argv[++i];
      if (next !== "smoke" && next !== "scripted" && next !== "model") {
        throw new Error("--mode must be one of: smoke, scripted, model.");
      }
      mode = next;
    } else if (arg === "--script") {
      const next = argv[++i];
      if (!next) {
        throw new Error("--script requires a file path.");
      }
      scriptPath = next;
    } else if (arg === "--model") {
      const next = argv[++i];
      if (!next) {
        throw new Error("--model requires a model identifier.");
      }
      model = next;
    } else if (arg === "--batch") {
      const next = argv[++i];
      const parsedBatch = Number(next);
      if (!next || !Number.isInteger(parsedBatch) || parsedBatch <= 0 || parsedBatch > MaximumBatchWindows) {
        throw new Error(`--batch must be an integer between 1 and ${MaximumBatchWindows}.`);
      }
      batch = parsedBatch;
    } else if (arg === "--max-budget-usd") {
      const next = argv[++i];
      const parsedBudget = Number(next);
      if (!next || !Number.isFinite(parsedBudget) || parsedBudget <= 0) {
        throw new Error("--max-budget-usd must be a positive number.");
      }
      maxBudgetUsd = parsedBudget;
    } else if (arg === "--max-total-budget-usd") {
      const next = argv[++i];
      const parsedTotalBudget = Number(next);
      if (!next || !Number.isFinite(parsedTotalBudget) || parsedTotalBudget <= 0) {
        throw new Error("--max-total-budget-usd must be a positive number.");
      }
      maxTotalBudgetUsd = parsedTotalBudget;
    } else if (arg === "--window") {
      const next = argv[++i];
      if (!next) {
        throw new Error("--window requires a windowId.");
      }
      windowIds.push(next);
    } else if (arg === "--out") {
      const next = argv[++i];
      if (!next) {
        throw new Error("--out requires a file path.");
      }
      outPath = next;
    } else if (arg.startsWith("-")) {
      throw new Error(`Unknown option '${arg}'.`);
    } else if (fixturePath === undefined) {
      fixturePath = arg;
    } else {
      throw new Error(`Unexpected argument '${arg}'.`);
    }
  }

  if (!fixturePath) {
    throw new Error(
      "Usage: npm run replay -- <fixture-or-input.json> [--key <key.json>] [--mode smoke|scripted|model] [--script <actions.json>] [--model <id>] [--batch <n>] [--max-budget-usd <n>] [--max-total-budget-usd <n>] [--dry-run] [--window <id> ...] [--out <record.json>]",
    );
  }

  const resolvedMode = mode ?? (scriptPath ? "scripted" : "smoke");
  if (resolvedMode === "scripted" && !scriptPath) {
    throw new Error("--mode scripted requires --script <actions.json>.");
  }

  return {
    fixturePath,
    ...(keyPath !== undefined ? { keyPath } : {}),
    mode: resolvedMode,
    ...(scriptPath !== undefined ? { scriptPath } : {}),
    ...(model !== undefined ? { model } : {}),
    ...(batch !== undefined ? { batch } : {}),
    ...(maxBudgetUsd !== undefined ? { maxBudgetUsd } : {}),
    ...(maxTotalBudgetUsd !== undefined ? { maxTotalBudgetUsd } : {}),
    dryRun,
    windowIds,
    ...(outPath !== undefined ? { outPath } : {}),
  };
}

function defaultRecordPath(fixturePath: string, runId: string, now: Date): string {
  const stamp = now.toISOString().replaceAll(":", "-").replace(/\.\d{3}Z$/, "Z");
  return join(dirname(resolve(fixturePath)), "replay-records", `${stamp}-${runId.slice(0, 8)}.json`);
}

async function main(): Promise<void> {
  let parsed: ParsedCliArgs;
  let runtimeConfig: ResolvedReplayRuntimeConfig;
  try {
    parsed = parseCliArgs(process.argv.slice(2));
    runtimeConfig = resolveReplayRuntimeConfig(parsed, process.env);
  } catch (error) {
    console.error(messageOf(error));
    process.exit(2);
  }

  const rawText = readFileSync(parsed.fixturePath, "utf8");
  const rawJson = JSON.parse(rawText) as unknown;
  const inputSha256 = createHash("sha256").update(rawText, "utf8").digest("hex");
  const fixture = parsed.keyPath
    ? combineBlindedInputAndKey(
        parseBlindedReplayInput(rawJson),
        JSON.parse(readFileSync(parsed.keyPath, "utf8")) as unknown,
        inputSha256,
      )
    : parseReplayFixture(rawJson);

  let driver: ReplayDriver;
  if (parsed.mode === "model") {
    const apiKey = process.env.ANTHROPIC_API_KEY?.trim();
    if (!apiKey) {
      console.error("ANTHROPIC_API_KEY is not set.");
      process.exit(2);
    }
    driver = createModelReplayDriver({
      anthropicApiKey: apiKey,
      model: parsed.model ?? (process.env.WA_CLASSIFIER_MODEL?.trim() || DefaultModel),
      maxBudgetUsd: runtimeConfig.perCallMaxBudgetUsd,
    });
  } else if (parsed.mode === "scripted" && parsed.scriptPath) {
    driver = createScriptedDriver(JSON.parse(readFileSync(parsed.scriptPath, "utf8")) as ScriptedActionFile);
  } else {
    driver = createSmokeCheckDriver();
  }

  const runId = randomUUID();
  const started = new Date();
  const outPath = parsed.outPath ?? defaultRecordPath(parsed.fixturePath, runId, started);

  const result = await runReplay({
    fixture,
    fixtureRawText: rawText,
    windowIds: parsed.windowIds,
    dryRun: parsed.dryRun,
    batch: runtimeConfig.batch,
    ...(runtimeConfig.maxTotalBudgetUsd !== undefined
      ? { maxTotalBudgetUsd: runtimeConfig.maxTotalBudgetUsd }
      : {}),
    driver,
    outPath,
    runId,
    log: (message, properties) => {
      console.error(JSON.stringify({ message, ...properties }));
    },
  });

  console.log(formatScoreSummary(result.record));
  console.log(`Replay record written: ${result.writtenPath ?? outPath}`);
  const exitCode = replayExitCode(result.record);
  if (exitCode !== 0) {
    process.exit(exitCode);
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  await main();
}
