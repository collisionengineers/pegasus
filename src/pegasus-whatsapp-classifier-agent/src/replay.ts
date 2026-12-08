// Offline WhatsApp classifier replay runner and CLI:
//   npm run build && npm run replay -- <fixture-or-blinded-input.json> [--key <key.json>] [--mode smoke|scripted|model] [--script <actions.json>] [--model <id>] [--max-budget-usd <n>] [--dry-run] [--window <id> ...] [--out <record.json>]
//
// Runs strictly offline against FixtureWhatsAppPegasus (nothing reaches Pegasus).
// --mode model calls the exact same runModelAgent + WhatsAppSystemPrompt +
// createWhatsAppClassifierServer as run.ts and records driverKind="model_replay".
// Every run — completed, nothing_to_do, cut_short, and failed — records
// open/close RunRecords and persists an immutable ReplayRecord JSON file.

import { createHash, randomUUID } from "node:crypto";
import { mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { runModelAgent, type ModelAgentOptions, type ModelAgentResult } from "./agent.js";
import { DefaultMaxBudgetUsd, DefaultModel } from "./config.js";
import type { WhatsAppWindowDetail, WhatsAppWindowSummary } from "./contract.js";
import {
  combineBlindedInputAndKey,
  FixtureWhatsAppPegasus,
  parseBlindedReplayInput,
  parseReplayFixture,
  type ReplayFixture,
} from "./fixture.js";
import { detectCancellationWording } from "./guardrails.js";
import {
  agentVersion,
  buildRunFacts,
  buildRunItems,
  emptyRun,
  failedRun,
  messageOf,
  newOutcomes,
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
  createWhatsAppClassifierServer,
  createWhatsAppClassifierTools,
  type Logger,
} from "./tools.js";

export interface ToolCallResult {
  text: string;
  isError: boolean;
}

export interface ReplayDriverContext {
  windows: readonly WhatsAppWindowSummary[];
  server: ReturnType<typeof createWhatsAppClassifierServer>;
  log: Logger;
  callTool(name: string, args: Record<string, unknown>): Promise<ToolCallResult>;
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
  run(context: ReplayDriverContext): Promise<ReplayDriverOutput>;
}

export interface ModelReplayDriverOptions {
  anthropicApiKey: string;
  model?: string;
  maxBudgetUsd?: number;
  runAgentFn?: (options: ModelAgentOptions) => Promise<ModelAgentResult>;
}

/**
 * Shared model replay driver: calls the exact same runModelAgent + prompt +
 * constrained MCP server as run.ts against the frozen blinded fixture double,
 * tagged driverKind="model_replay" (distinct from scripted_harness_check).
 */
export function createModelReplayDriver(options: ModelReplayDriverOptions): ReplayDriver {
  const model = options.model ?? DefaultModel;
  const maxBudgetUsd = options.maxBudgetUsd ?? DefaultMaxBudgetUsd;
  const invoke = options.runAgentFn ?? runModelAgent;
  return {
    kind: "model_replay",
    name: model,
    async run(context) {
      const res = await invoke({
        anthropicApiKey: options.anthropicApiKey,
        model,
        maxBudgetUsd,
        server: context.server,
        windowCount: context.windows.length,
        log: context.log,
      });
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
 */
export function createScriptedDriver(
  script: ScriptedActionFile,
  name = "scripted-calls",
): ReplayDriver {
  return {
    kind: "scripted_harness_check",
    name,
    async run(context) {
      let turns = 0;
      for (const step of script.calls) {
        turns++;
        await context.callTool(step.tool, step.args);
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
        turns++;
        const readResult = await context.callTool("read_window", { windowId: summary.windowId });
        if (readResult.isError) {
          continue;
        }
        const detail = JSON.parse(readResult.text) as WhatsAppWindowDetail;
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

export async function runReplay(options: RunReplayOptions): Promise<RunReplayResult> {
  const now = options.now ?? (() => new Date());
  const startedAt = now();
  const runId = options.runId ?? randomUUID();
  const dryRun = options.dryRun ?? false;
  const driver = options.driver ?? createSmokeCheckDriver();
  const log: Logger = options.log ?? (() => {});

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

  const eligiblePage = await pegasus.listEligibleWindows();
  const batch = new Map<string, WhatsAppWindowSummary>(
    eligiblePage.items.map((item) => [item.windowId, item]),
  );
  const eligibleTargetIds = eligiblePage.items.flatMap((w) => w.targetMessageIds);

  const facts = buildRunFacts({
    dryRun,
    model: `${driver.kind}:${driver.name}`,
    batch: batch.size,
    scanPages: 1,
    maxBudgetUsd: 0,
  });

  await pegasus.recordRun({
    runId,
    stage: "open",
    operationKey: runKey("open", runId),
    facts,
  });

  let ending: RunEnding;
  let completed = false;
  let errorMessage: string | undefined;

  if (batch.size === 0) {
    completed = true;
    // Aligned with run.ts and #2523 ClassifierRunPolicy.OutcomeOf.
    ending = emptyRun("nothing eligible", 0);
  } else {
    const toolOptions = {
      runId,
      pegasus,
      batch,
      outcomes,
      dryRun,
      log,
      now: () => now().toISOString(),
    };
    const tools = createWhatsAppClassifierTools(toolOptions);
    const server = createWhatsAppClassifierServer(toolOptions);

    const callTool = async (name: string, args: Record<string, unknown>): Promise<ToolCallResult> => {
      const found = tools.find((item) => item.name === name);
      if (!found) {
        return { text: `Unknown tool '${name}'.`, isError: true };
      }
      const result = await (
        found.handler as unknown as (
          toolArgs: unknown,
          extra: unknown,
        ) => Promise<{ content: { type: string; text?: string }[]; isError?: boolean }>
      )(args, {});
      return {
        text: result.content.map((block) => block.text ?? "").join(""),
        isError: result.isError === true,
      };
    };

    try {
      const driverOut = await driver.run({
        windows: [...batch.values()],
        server,
        log,
        callTool,
      });
      completed = driverOut.completed;
      const items = buildRunItems(eligibleTargetIds, outcomes, completed);
      const runOutcome = completed
        ? "success"
        : driverOut.outcome ?? "error_max_turns";
      ending = {
        outcome: runOutcome,
        eligible: eligibleTargetIds.length,
        awaitingDecision: 0,
        candidatesHidden: false,
        hiddenRuns: 0,
        verdicts: outcomes.verdicts.size,
        failed: outcomes.failed.size,
        deferred: outcomes.deferred.size,
        turns: driverOut.turns,
        costUsd: driverOut.costUsd,
        ...(driverOut.summary !== undefined ? { summary: driverOut.summary } : {}),
        items,
      };
    } catch (error) {
      errorMessage = messageOf(error);
      completed = false;
      const items = buildRunItems(eligibleTargetIds, outcomes, false);
      ending = failedRun(error, {
        eligible: eligibleTargetIds.length,
        awaitingDecision: eligiblePage.awaitingDecisionCount,
        verdicts: outcomes.verdicts.size,
        failed: outcomes.failed.size,
        deferred: outcomes.deferred.size,
        items,
      });
    }
  }

  const finishedAt = now();
  const durationMs = Math.max(0, finishedAt.getTime() - startedAt.getTime());

  await pegasus.recordRun({
    runId,
    stage: "close",
    operationKey: runKey("close", runId),
    facts,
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
    eligibleWindows: batch.size,
    eligibleTargets: eligibleTargetIds.length,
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
  maxBudgetUsd?: number;
  dryRun: boolean;
  windowIds: string[];
  outPath?: string;
}

export function parseCliArgs(argv: readonly string[]): ParsedCliArgs {
  let fixturePath: string | undefined;
  let keyPath: string | undefined;
  let mode: "smoke" | "scripted" | "model" | undefined;
  let scriptPath: string | undefined;
  let model: string | undefined;
  let maxBudgetUsd: number | undefined;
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
    } else if (arg === "--max-budget-usd") {
      const next = argv[++i];
      const parsedBudget = Number(next);
      if (!next || !Number.isFinite(parsedBudget) || parsedBudget <= 0) {
        throw new Error("--max-budget-usd must be a positive number.");
      }
      maxBudgetUsd = parsedBudget;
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
      "Usage: npm run replay -- <fixture-or-input.json> [--key <key.json>] [--mode smoke|scripted|model] [--script <actions.json>] [--model <id>] [--max-budget-usd <n>] [--dry-run] [--window <id> ...] [--out <record.json>]",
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
    ...(maxBudgetUsd !== undefined ? { maxBudgetUsd } : {}),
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
  try {
    parsed = parseCliArgs(process.argv.slice(2));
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
      maxBudgetUsd: parsed.maxBudgetUsd ?? Number(process.env.WA_CLASSIFIER_MAX_BUDGET_USD?.trim() || String(DefaultMaxBudgetUsd)),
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
    driver,
    outPath,
    runId,
    log: (message, properties) => {
      console.error(JSON.stringify({ message, ...properties }));
    },
  });

  console.log(formatScoreSummary(result.record));
  console.log(`Replay record written: ${result.writtenPath ?? outPath}`);
  if (result.record.error !== undefined) {
    process.exit(1);
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  await main();
}
