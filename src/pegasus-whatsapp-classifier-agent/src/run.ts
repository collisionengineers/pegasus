// Bounded periodic/one-shot sweep runner for the test-instance WhatsApp
// classifier (PR 06, plans/06-classifier-runtime.md).
//
// Uses the exact same guardrails, tool allow-list, model prompt/runner and
// run-record contract as offline replay (PR 03).

import { randomUUID } from "node:crypto";
import { mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import {
  runModelAgent,
  type ModelAgentOptions,
  type ModelAgentResult,
} from "./agent.js";
import { assertTestEndpointUrl, readWhatsAppConfig, type WhatsAppClassifierConfig } from "./config.js";
import type {
  WhatsAppClassifierPegasus,
  WhatsAppWindowDetail,
  WhatsAppWindowSummary,
} from "./contract.js";
import { PegasusUnavailableError, PegasusWhatsAppClient } from "./pegasus-mcp.js";
import {
  attemptsAt,
  FileReviewedStore,
  isClosedAt,
  MemoryReviewedStore,
  messageFingerprint,
  reviewedAt,
  type ReviewedStore,
} from "./reviewed.js";
import {
  buildRunFacts,
  buildRunItems,
  emptyRun,
  failedRun,
  newOutcomes,
  NoVerdict,
  runKey,
  type RunEnding,
  type RunOutcomes,
} from "./runs.js";
import { createWhatsAppClassifierServer, type Logger } from "./tools.js";

export const MaxFailedAttempts = 3;

export interface CollectedWindowBatch {
  batch: Map<string, WhatsAppWindowSummary>;
  details: Map<string, WhatsAppWindowDetail>;
  fingerprints: Map<string, string>;
  pagesScanned: number;
  awaitingDecisionCount: number;
}

export interface SweepSummary {
  runId: string;
  dryRun: boolean;
  eligibleWindows: number;
  eligibleTargets: number;
  verdicts: number;
  failed: number;
  outcome: string;
  costUsd: number;
  durationMs: number;
  runLogPath?: string;
}

export interface RunWhatsAppClassifierOptions {
  config?: WhatsAppClassifierConfig;
  pegasus?: WhatsAppClassifierPegasus & { connect?: () => Promise<void>; close?: () => Promise<void> };
  reviewed?: ReviewedStore;
  runAgentFn?: (options: ModelAgentOptions) => Promise<ModelAgentResult>;
  log?: Logger;
  now?: () => Date;
  runId?: string;
}

/**
 * Scans undecided window pages across cursors (up to config.scanPages),
 * skipping messages already closed in reviewedStore at their current
 * fingerprint so one unproductive page never starves later undecided work.
 */
export async function collectWindowBatch(
  config: Pick<WhatsAppClassifierConfig, "batch" | "scanPages">,
  pegasus: Pick<WhatsAppClassifierPegasus, "listEligibleWindows" | "getWindow">,
  reviewed: ReviewedStore,
): Promise<CollectedWindowBatch> {
  const batch = new Map<string, WhatsAppWindowSummary>();
  const details = new Map<string, WhatsAppWindowDetail>();
  const fingerprints = new Map<string, string>();
  const seenWindows = new Set<string>();
  let cursor: { beforeUtc: string; beforeId: string } | null = null;
  let pagesScanned = 0;
  let awaitingDecisionCount = 0;

  for (let page = 0; page < config.scanPages; page++) {
    const listed = await pegasus.listEligibleWindows(config.batch, cursor);
    pagesScanned++;
    if (page === 0) {
      awaitingDecisionCount = listed.awaitingDecisionCount;
    }

    for (const summary of listed.items) {
      if (seenWindows.has(summary.windowId)) {
        continue;
      }
      seenWindows.add(summary.windowId);

      const detail = await pegasus.getWindow(summary.windowId);
      if (!detail || detail.summary.targetMessageIds.length === 0) {
        continue;
      }

      const msgById = new Map(detail.messages.map((m) => [m.messageId.toLowerCase(), m]));
      const unreviewedTargets: string[] = [];
      for (const targetId of detail.summary.targetMessageIds) {
        const msg = msgById.get(targetId.toLowerCase());
        if (!msg) {
          continue;
        }
        const fp = messageFingerprint(msg);
        fingerprints.set(targetId, fp);
        if (!isClosedAt(await reviewed.get(targetId), fp)) {
          unreviewedTargets.push(targetId);
        }
      }

      if (unreviewedTargets.length === 0) {
        continue;
      }

      const narrowedSummary: WhatsAppWindowSummary = {
        ...detail.summary,
        targetMessageIds: unreviewedTargets,
      };
      batch.set(narrowedSummary.windowId, narrowedSummary);
      details.set(narrowedSummary.windowId, { ...detail, summary: narrowedSummary });

      if (batch.size >= config.batch) {
        return { batch, details, fingerprints, pagesScanned, awaitingDecisionCount };
      }
    }

    cursor = listed.nextCursor ?? null;
    if (!cursor) {
      break;
    }
  }

  return { batch, details, fingerprints, pagesScanned, awaitingDecisionCount };
}

/**
 * Persists per-message reviewed state after a non-dry-run sweep so messages
 * decided (or failing MaxFailedAttempts times unchanged) are not re-read on
 * subsequent ticks unless their state changes.
 */
export async function recordWindowOutcomes(
  targetIds: readonly string[],
  fingerprints: ReadonlyMap<string, string>,
  outcomes: RunOutcomes,
  completed: boolean,
  reviewed: ReviewedStore,
  log: Logger,
): Promise<Set<string>> {
  const setAside = new Set<string>();
  for (const messageId of targetIds) {
    const fp = fingerprints.get(messageId) ?? messageId;
    if (outcomes.verdicts.has(messageId)) {
      await reviewed.set(messageId, reviewedAt(fp));
      continue;
    }
    if (outcomes.deferred.has(messageId)) {
      continue;
    }
    const lastError = outcomes.failed.get(messageId) ?? (completed ? NoVerdict : undefined);
    if (lastError === undefined) {
      continue;
    }
    const attempts = attemptsAt(await reviewed.get(messageId), fp) + 1;
    const giveUp = attempts >= MaxFailedAttempts;
    await reviewed.set(messageId, {
      fingerprint: fp,
      outcome: giveUp ? "failed" : "retrying",
      attempts,
    });
    if (giveUp) {
      setAside.add(messageId);
      log("closed as failed: no accepted verdict in any attempt", { messageId, attempts, lastError });
    }
  }
  return setAside;
}

export async function runWhatsAppClassifier(
  options: RunWhatsAppClassifierOptions = {},
): Promise<SweepSummary> {
  const config = options.config ?? readWhatsAppConfig();
  assertTestEndpointUrl(config.mcpUrl, "PEGASUS_MCP_URL");
  assertTestEndpointUrl(config.tokenUrl, "PEGASUS_TOKEN_URL");

  const log: Logger = options.log ?? (() => {});
  const now = options.now ?? (() => new Date());
  const startedAt = now();
  const runId = options.runId ?? randomUUID();
  const runAgentFn = options.runAgentFn ?? runModelAgent;

  const reviewed: ReviewedStore = options.reviewed
    ?? (config.dryRun
      ? new MemoryReviewedStore()
      : config.reviewedFile
        ? new FileReviewedStore(config.reviewedFile)
        : new MemoryReviewedStore());

  const ownedClient = options.pegasus === undefined;
  const pegasus = options.pegasus ?? new PegasusWhatsAppClient(config);

  if (pegasus.connect) {
    try {
      await pegasus.connect();
    } catch (error) {
      if (error instanceof PegasusUnavailableError) {
        log("pegasus unavailable", { status: error.status });
        return {
          runId,
          dryRun: config.dryRun,
          eligibleWindows: 0,
          eligibleTargets: 0,
          verdicts: 0,
          failed: 0,
          outcome: "pegasus unavailable",
          costUsd: 0,
          durationMs: Math.max(0, now().getTime() - startedAt.getTime()),
        };
      }
      throw error;
    }
  }

  try {
    const facts = buildRunFacts({
      source: "whatsapp",
      dryRun: config.dryRun,
      model: config.model,
      batch: config.batch,
      scanPages: config.scanPages,
      maxBudgetUsd: config.maxBudgetUsd,
    });

    await pegasus.recordRun({
      runId,
      stage: "open",
      operationKey: runKey("open", runId),
      facts,
    });

    const outcomes = newOutcomes();
    let eligibleWindows = 0;
    let eligibleTargets: string[] = [];
    let ending: RunEnding;

    try {
      const collected = await collectWindowBatch(config, pegasus, reviewed);
      eligibleWindows = collected.batch.size;
      eligibleTargets = [...collected.batch.values()].flatMap((w) => w.targetMessageIds);

      if (eligibleWindows === 0) {
        ending = emptyRun("nothing_to_do", collected.awaitingDecisionCount);
      } else {
        const server = createWhatsAppClassifierServer({
          runId,
          pegasus,
          batch: collected.batch,
          outcomes,
          dryRun: config.dryRun,
          log,
          now: () => now().toISOString(),
        });

        const agentResult = await runAgentFn({
          anthropicApiKey: config.anthropicApiKey,
          model: config.model,
          maxBudgetUsd: config.maxBudgetUsd,
          server,
          windowCount: eligibleWindows,
          log,
        });

        const setAside = config.dryRun
          ? new Set<string>()
          : await recordWindowOutcomes(
              eligibleTargets,
              collected.fingerprints,
              outcomes,
              agentResult.completed,
              reviewed,
              log,
            );

        const items = buildRunItems(eligibleTargets, outcomes, agentResult.completed, setAside);
        const normalizedOutcome = agentResult.completed
          ? "completed"
          : agentResult.outcome === "no result"
            ? "cut_short"
            : agentResult.outcome;

        ending = {
          outcome: normalizedOutcome,
          eligible: eligibleTargets.length,
          awaitingDecision: collected.awaitingDecisionCount,
          candidatesHidden: false,
          hiddenRuns: 0,
          verdicts: outcomes.verdicts.size,
          failed: outcomes.failed.size,
          deferred: outcomes.deferred.size,
          turns: agentResult.turns,
          costUsd: agentResult.costUsd,
          ...(agentResult.summary !== undefined ? { summary: agentResult.summary } : {}),
          items,
        };
      }
    } catch (error) {
      const items = buildRunItems(eligibleTargets, outcomes, false);
      ending = failedRun(error, {
        eligible: eligibleTargets.length,
        verdicts: outcomes.verdicts.size,
        failed: outcomes.failed.size,
        deferred: outcomes.deferred.size,
        items,
      });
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

    let runLogPath: string | undefined;
    if (config.runLogDir) {
      mkdirSync(config.runLogDir, { recursive: true });
      const stamp = finishedAt.toISOString().replaceAll(":", "-").replace(/\.\d{3}Z$/, "Z");
      runLogPath = join(config.runLogDir, `whatsapp-run-${stamp}-${runId.slice(0, 8)}.json`);
      writeFileSync(
        runLogPath,
        `${JSON.stringify({ runId, recordedAtUtc: finishedAt.toISOString(), facts, result: { ...ending, durationMs }, refusals: outcomes.refusals }, null, 2)}\n`,
        "utf8",
      );
    }

    return {
      runId,
      dryRun: config.dryRun,
      eligibleWindows,
      eligibleTargets: eligibleTargets.length,
      verdicts: ending.verdicts,
      failed: ending.failed,
      outcome: ending.outcome,
      costUsd: ending.costUsd,
      durationMs,
      ...(runLogPath !== undefined ? { runLogPath } : {}),
    };
  } finally {
    if (ownedClient && pegasus.close) {
      await pegasus.close();
    }
  }
}
