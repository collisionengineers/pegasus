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
