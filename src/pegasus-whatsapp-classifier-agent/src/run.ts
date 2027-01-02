// The timer and test CLI share this bounded sweep with the replay guardrails.
import { randomUUID } from "node:crypto";
import { mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import {
  runModelAgent,
  RunTimeLimitMs,
  type ModelAgentOptions,
  type ModelAgentResult,
} from "./agent.js";
import { assertSameOrigin, readWhatsAppConfig, type WhatsAppClassifierConfig } from "./config.js";
import type {
  RunRecord,
  WhatsAppClassifierPegasus,
  WhatsAppWindowDetail,
  WhatsAppWindowSummary,
} from "./contract.js";
import {
  EvidenceUnavailableError,
  PegasusUnavailableError,
  PegasusWhatsAppClient,
} from "./pegasus-mcp.js";
import {
  attemptsAt,
  FileReviewedStore,
  isClosedAt,
  MemoryReviewedStore,
  messageFingerprint,
  reviewedAt,
  type ReviewedStore,
  type ScanCursor,
} from "./reviewed.js";
import {
  buildRunFacts,
  buildRunItems,
  emptyRun,
  evaluateBatchTargetCoverage,
  failedRun,
  messageOf,
  newOutcomes,
  NoVerdict,
  recordMissingTargetFailures,
  runKey,
  type RunEnding,
  type RunOutcomes,
} from "./runs.js";
import {
  createToolCaller,
  createWhatsAppClassifierServer,
  createWhatsAppClassifierTools,
  type Logger,
  type ReadWindowActivity,
  type ToolCallResult,
} from "./tools.js";

export const MaxFailedAttempts = 3;
const ServerListPageSize = 100;

/** Collecting takes no further window after this much of RunTimeLimitMs, so the model has the rest. */
export const CollectionTimeLimitMs = RunTimeLimitMs / 2;
/** With less than this left the sweep ends as failed instead of calling the model. */
export const MinimumModelTimeMs = 60 * 1000;

export interface FailedTargetHydration {
  windowId: string;
  reason: string;
  fingerprint?: string;
  /** True when Pegasus answered a later read (or end-of-collection probe) in the same sweep. */
  readSucceededAfter?: boolean;
}

export interface BacklogWindowCursor {
  cursorBefore: ScanCursor | null;
  targetIds: readonly string[];
}

export interface CollectedWindowBatch {
  batch: Map<string, WhatsAppWindowSummary>;
  details: Map<string, WhatsAppWindowDetail>;
  fingerprints: Map<string, string>;
  abstainedTargets: Map<string, FailedTargetHydration>;
  failedTargets: Map<string, FailedTargetHydration>;
  /** Cursor immediately before each window taken (or failed on read) in the backlog walk, in scan order. */
  backlogWindowCursors: Map<string, BacklogWindowCursor>;
  pagesScanned: number;
  awaitingDecisionCount: number;
  nextCursor: ScanCursor | null;
  /** Set when the time for collecting ran out; nextCursor resumes at the first window not taken. */
  ranOutOfTime?: true;
}

function isAtOrOlderThanCursor(a: ScanCursor, b: ScanCursor): boolean {
  const aMs = Date.parse(a.beforeUtc);
  const bMs = Date.parse(b.beforeUtc);
  if (Number.isFinite(aMs) && Number.isFinite(bMs)) {
    return aMs <= bMs;
  }
  return a.beforeUtc <= b.beforeUtc;
}

function resolveNextCursor(
  collected: CollectedWindowBatch,
  outcomes: Pick<RunOutcomes, "verdicts">,
  setAside: ReadonlySet<string>,
): ScanCursor | null {
  for (const { cursorBefore, targetIds } of collected.backlogWindowCursors.values()) {
    const hasUnclosedTarget = targetIds.some(
      (id) => !outcomes.verdicts.has(id) && !setAside.has(id),
    );
    if (hasUnclosedTarget) {
      return cursorBefore;
    }
  }
  return collected.nextCursor;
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

export interface LiveAgentContext {
  windows: readonly WhatsAppWindowSummary[];
  callTool(name: string, args: Record<string, unknown>): Promise<ToolCallResult>;
}

export interface RunWhatsAppClassifierOptions {
  config?: WhatsAppClassifierConfig;
  pegasus?: WhatsAppClassifierPegasus & { connect?: () => Promise<void>; close?: () => Promise<void> };
  reviewed?: ReviewedStore;
  mirror?: (record: RunRecord, startedAt: Date, finishedAt?: Date) => Promise<void>;
  runAgentFn?: (
    options: ModelAgentOptions,
    context: LiveAgentContext,
  ) => Promise<ModelAgentResult>;
  log?: Logger;
  now?: () => Date;
  runId?: string;
}

/**
 * Losslessly scans undecided target anchors across cursor pages (up to
 * config.scanPages).
 *
 * - When newestFirst is enabled (the default for live sweeps) and initialCursor
 *   is set, the sweep checks the newest waiting messages from the head first and
 *   then carries on through the backlog from initialCursor (switching seamlessly
 *   if the head scan catches up to initialCursor, or jumping after half the page
 *   budget so closed head rows cannot starve the backlog). If the batch fills
 *   before reaching initialCursor, initialCursor is preserved.
 * - Busy chats (>11 undecided messages) emit multiple non-overlapping ±5 windows
 *   by tracking coveredTargets across the batch; anchors already covered by an
 *   earlier window are skipped without extra getWindow calls.
 * - Stopping at config.batch mid-page returns the exact anchorCursor of the last
 *   processed item (NEVER the server's end-of-page cursor), so remaining rows on
 *   that page are resumed on the next sweep without starvation.
 * - Per-window read faults are recorded in failedTargets and count toward
 *   config.batch so an outage cannot walk the whole waiting list.
 * - Once outOfTime answers true no further page or window is read, and the batch
 *   so far is returned with the cursor at the first window not taken.
 */
export async function collectWindowBatch(
  config: Pick<WhatsAppClassifierConfig, "batch" | "scanPages">,
  pegasus: Pick<WhatsAppClassifierPegasus, "listEligibleWindows" | "getWindow">,
  reviewed: ReviewedStore,
  initialCursor: ScanCursor | null = null,
  options?: { wrapToHead?: boolean; newestFirst?: boolean; outOfTime?: () => boolean },
): Promise<CollectedWindowBatch> {
  const wrapToHead = options?.wrapToHead ?? true;
  const newestFirst = options?.newestFirst ?? wrapToHead;
  const outOfTime = options?.outOfTime ?? (() => false);
  const batch = new Map<string, WhatsAppWindowSummary>();
  const details = new Map<string, WhatsAppWindowDetail>();
  const fingerprints = new Map<string, string>();
  const abstainedTargets = new Map<string, FailedTargetHydration>();
  const failedTargets = new Map<string, FailedTargetHydration>();
  const backlogWindowCursors = new Map<string, BacklogWindowCursor>();
  const seenWindows = new Set<string>();
  const coveredTargets = new Set<string>();

  const savedBacklogCursor: ScanCursor | null = initialCursor ? { ...initialCursor } : null;
  let inBacklog = !newestFirst || savedBacklogCursor === null;
  let cursor: ScanCursor | null = inBacklog ? savedBacklogCursor : null;
  const headPageBudget = config.scanPages >= 2 ? Math.max(1, Math.floor(config.scanPages / 2)) : config.scanPages;
  let headPagesUsed = 0;
  let attemptedWindows = 0;
  let readSeq = 0;
  let lastSucceededReadSeq = -1;
  let lastSucceededWindowId: string | null = null;
  const failedReadSeq = new Map<string, number>();
  let pagesScanned = 0;
  let awaitingDecisionCount = 0;
  let wrappedToHead = false;

  interface ProbeRemainder {
    items: readonly WhatsAppWindowSummary[];
    startIndex: number;
    nextPageCursor: ScanCursor | null;
  }

  const findNextUnattemptedWindowId = async (
    remainder: ProbeRemainder | undefined,
  ): Promise<string | null> => {
    if (!remainder) {
      return null;
    }
    const probeSeen = new Set<string>(seenWindows);
    const pickFrom = async (items: readonly WhatsAppWindowSummary[], startIndex: number): Promise<string | null> => {
      for (let i = startIndex; i < items.length; i++) {
        if (outOfTime()) {
          return null;
        }
        const candidate = items[i]!;
        if (probeSeen.has(candidate.windowId)) {
          continue;
        }
        probeSeen.add(candidate.windowId);
        if (
          candidate.targetMessageIds.length > 0
          && candidate.targetMessageIds.every((id) => coveredTargets.has(id.toLowerCase()))
        ) {
          continue;
        }
        if (candidate.targetMessageIds.length === 1 && candidate.anchorFingerprint) {
          const onlyId = candidate.targetMessageIds[0]!;
          if (isClosedAt(await reviewed.get(onlyId), candidate.anchorFingerprint)) {
            continue;
          }
        }
        return candidate.windowId;
      }
      return null;
    };

    const onCurrentPage = await pickFrom(remainder.items, remainder.startIndex);
    if (onCurrentPage) {
      return onCurrentPage;
    }

    let probeCursor = remainder.nextPageCursor;
    let probePages = 0;
    while (probeCursor && !outOfTime() && probePages < config.scanPages) {
      probePages++;
      let nextPage: { items: readonly WhatsAppWindowSummary[]; nextCursor?: ScanCursor | null };
      try {
        nextPage = await pegasus.listEligibleWindows(ServerListPageSize, probeCursor);
      } catch {
        return null;
      }
      const found = await pickFrom(nextPage.items, 0);
      if (found) {
        return found;
      }
      probeCursor = nextPage.nextCursor ?? null;
    }
    return null;
  };

  const resultOf = async (
    nextCursor: ScanCursor | null,
    ranOutOfTime?: true,
    probeRemainder?: ProbeRemainder,
  ): Promise<CollectedWindowBatch> => {
    let hasUnprovedFailure = false;
    for (const [targetId, failure] of failedTargets.entries()) {
      const seq = failedReadSeq.get(targetId);
      if (seq !== undefined && seq < lastSucceededReadSeq) {
        failure.readSucceededAfter = true;
      } else {
        hasUnprovedFailure = true;
      }
    }
    if (hasUnprovedFailure && !ranOutOfTime && !outOfTime()) {
      // First choice: re-read a window that succeeded earlier in this sweep.
      // Second choice: read the next unattempted eligible window beyond the cap.
      const probeWindowId = lastSucceededWindowId ?? await findNextUnattemptedWindowId(probeRemainder);
      if (probeWindowId !== null && !outOfTime()) {
        let probeAnswered = false;
        try {
          const probed = await pegasus.getWindow(probeWindowId);
          probeAnswered = probed !== null;
        } catch {
          probeAnswered = false;
        }
        if (probeAnswered) {
          for (const failure of failedTargets.values()) {
            failure.readSucceededAfter = true;
          }
        }
      }
    }
    return {
      batch,
      details,
      fingerprints,
      abstainedTargets,
      failedTargets,
      backlogWindowCursors,
      pagesScanned,
      awaitingDecisionCount,
      nextCursor,
      ...(ranOutOfTime ? { ranOutOfTime } : {}),
    };
  };

  const batchFullCursor = (
    summary: WhatsAppWindowSummary,
    isLastOnPage: boolean,
    listedNextCursor: ScanCursor | null | undefined,
    pageStartCursor: ScanCursor | null,
  ): ScanCursor | null => (!inBacklog
    ? savedBacklogCursor
    : (isLastOnPage ? (listedNextCursor ?? null) : (summary.anchorCursor ?? pageStartCursor)));

  for (let page = 0; page < config.scanPages; page++) {
    if (outOfTime()) {
      return resultOf(inBacklog ? cursor : savedBacklogCursor, true);
    }
    const pageStartCursor = cursor;
    const listed = await pegasus.listEligibleWindows(ServerListPageSize, cursor);
    pagesScanned++;
    if (page === 0) {
      awaitingDecisionCount = listed.awaitingDecisionCount;
    }

    for (let itemIndex = 0; itemIndex < listed.items.length; itemIndex++) {
      const summary = listed.items[itemIndex]!;
      const isLastOnPage = itemIndex === listed.items.length - 1;

      if (outOfTime()) {
        return resultOf(
          inBacklog
            ? (listed.items[itemIndex - 1]?.anchorCursor ?? pageStartCursor)
            : savedBacklogCursor,
          true,
        );
      }

      const wasInBacklog = inBacklog;
      if (!inBacklog && savedBacklogCursor && summary.anchorCursor && isAtOrOlderThanCursor(summary.anchorCursor, savedBacklogCursor)) {
        inBacklog = true;
      }
      const cursorBeforeItem: ScanCursor | null = !inBacklog
        ? savedBacklogCursor
        : (!wasInBacklog
            ? savedBacklogCursor
            : (itemIndex > 0 ? (listed.items[itemIndex - 1]?.anchorCursor ?? pageStartCursor) : pageStartCursor));

      if (seenWindows.has(summary.windowId)) {
        continue;
      }
      seenWindows.add(summary.windowId);

      // Skip anchors whose targets were already claimed by an earlier window in this batch.
      if (
        summary.targetMessageIds.length > 0
        && summary.targetMessageIds.every((id) => coveredTargets.has(id.toLowerCase()))
      ) {
        continue;
      }

      // Fast-path skip when listEligibleWindows already supplied the single-anchor fingerprint.
      if (summary.targetMessageIds.length === 1 && summary.anchorFingerprint) {
        const onlyId = summary.targetMessageIds[0]!;
        if (isClosedAt(await reviewed.get(onlyId), summary.anchorFingerprint)) {
          continue;
        }
      }

      const seq = readSeq++;
      let detail: WhatsAppWindowDetail | null;
      try {
        detail = await pegasus.getWindow(summary.windowId);
      } catch (error) {
        const reason = messageOf(error);
        const isAbstain = error instanceof EvidenceUnavailableError;
        const targetBucket = isAbstain ? abstainedTargets : failedTargets;
        const recordedIds: string[] = [];
        for (const targetId of summary.targetMessageIds) {
          if (coveredTargets.has(targetId.toLowerCase())) {
            continue;
          }
          coveredTargets.add(targetId.toLowerCase());
          const fp = summary.anchorFingerprint ?? targetId;
          fingerprints.set(targetId, fp);
          targetBucket.set(targetId, {
            windowId: summary.windowId,
            reason,
            fingerprint: fp,
          });
          if (!isAbstain) {
            failedReadSeq.set(targetId, seq);
          }
          recordedIds.push(targetId);
        }
        if (recordedIds.length > 0) {
          attemptedWindows++;
          if (!isAbstain && inBacklog) {
            backlogWindowCursors.set(summary.windowId, { cursorBefore: cursorBeforeItem, targetIds: recordedIds });
          }
          if (attemptedWindows >= config.batch) {
            return resultOf(
              batchFullCursor(summary, isLastOnPage, listed.nextCursor, pageStartCursor),
              undefined,
              { items: listed.items, startIndex: itemIndex + 1, nextPageCursor: listed.nextCursor ?? null },
            );
          }
        }
        continue;
      }

      if (!detail) {
        const recordedIds: string[] = [];
        for (const targetId of summary.targetMessageIds) {
          if (coveredTargets.has(targetId.toLowerCase())) {
            continue;
          }
          coveredTargets.add(targetId.toLowerCase());
          const fp = summary.anchorFingerprint ?? targetId;
          fingerprints.set(targetId, fp);
          failedTargets.set(targetId, {
            windowId: summary.windowId,
            reason: `Window ${summary.windowId} was unavailable.`,
            fingerprint: fp,
          });
          failedReadSeq.set(targetId, seq);
          recordedIds.push(targetId);
        }
        if (recordedIds.length > 0) {
          attemptedWindows++;
          if (inBacklog) {
            backlogWindowCursors.set(summary.windowId, { cursorBefore: cursorBeforeItem, targetIds: recordedIds });
          }
          if (attemptedWindows >= config.batch) {
            return resultOf(
              batchFullCursor(summary, isLastOnPage, listed.nextCursor, pageStartCursor),
              undefined,
              { items: listed.items, startIndex: itemIndex + 1, nextPageCursor: listed.nextCursor ?? null },
            );
          }
        }
        continue;
      }

      lastSucceededReadSeq = seq;
      lastSucceededWindowId = summary.windowId;

      // Restrict batch work strictly to the intersection of the ORIGINAL list
      // summary targetMessageIds and refreshed eligible target rows so unlisted
      // recent/rule-held undecided neighbors in ±5 context stay context-only.
      const listedTargetSet = new Set(summary.targetMessageIds.map((id) => id.toLowerCase()));
      const msgById = new Map(detail.messages.map((m) => [m.messageId.toLowerCase(), m]));
      const unreviewedTargets: string[] = [];
      for (const targetId of detail.summary.targetMessageIds) {
        const lower = targetId.toLowerCase();
        if (!listedTargetSet.has(lower)) {
          continue;
        }
        if (coveredTargets.has(lower)) {
          continue;
        }
        const msg = msgById.get(lower);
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

      for (const id of unreviewedTargets) {
        coveredTargets.add(id.toLowerCase());
      }

      const targetLowerSet = new Set(unreviewedTargets.map((id) => id.toLowerCase()));
      const scopedMessages = detail.messages.map((m) => ({
        ...m,
        isTarget: targetLowerSet.has(m.messageId.toLowerCase()),
      }));
      const latestTarget = scopedMessages.filter((m) => m.isTarget).at(-1);

      const narrowedSummary: WhatsAppWindowSummary = {
        ...detail.summary,
        targetMessageIds: unreviewedTargets,
        latestTargetUtc: latestTarget?.timestampUtc ?? detail.summary.latestTargetUtc,
      };
      batch.set(narrowedSummary.windowId, narrowedSummary);
      details.set(narrowedSummary.windowId, {
        ...detail,
        summary: narrowedSummary,
        messages: scopedMessages,
      });
      attemptedWindows++;
      if (inBacklog) {
        backlogWindowCursors.set(narrowedSummary.windowId, {
          cursorBefore: cursorBeforeItem,
          targetIds: unreviewedTargets,
        });
      }

      if (attemptedWindows >= config.batch) {
        return resultOf(batchFullCursor(summary, isLastOnPage, listed.nextCursor, pageStartCursor));
      }
    }

    const pageNextCursor = listed.nextCursor ?? null;

    if (!inBacklog) {
      headPagesUsed++;
      if (!pageNextCursor) {
        return resultOf(null);
      }
      if (savedBacklogCursor && isAtOrOlderThanCursor(pageNextCursor, savedBacklogCursor)) {
        inBacklog = true;
        cursor = pageNextCursor;
        continue;
      }
      if (headPagesUsed >= headPageBudget) {
        inBacklog = true;
        cursor = savedBacklogCursor;
        continue;
      }
      cursor = pageNextCursor;
      continue;
    }

    cursor = pageNextCursor;
    if (!cursor) {
      // Reached the end of the undecided stream. If we started mid-stream without
      // newestFirst and found nothing left at the tail, wrap once to the head within scanPages.
      if (
        wrapToHead
        && !newestFirst
        && initialCursor !== null
        && !wrappedToHead
        && batch.size === 0
        && abstainedTargets.size === 0
        && failedTargets.size === 0
        && page + 1 < config.scanPages
      ) {
        wrappedToHead = true;
        continue;
      }
      return resultOf(null);
    }
  }

  return resultOf(
    inBacklog ? cursor : savedBacklogCursor,
    undefined,
    cursor ? { items: [], startIndex: 0, nextPageCursor: cursor } : undefined,
  );
}

/**
 * Persists per-message live reviewed state after a non-dry-run sweep so messages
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
      mode: "live",
    });
    if (giveUp) {
      setAside.add(messageId);
      log("closed as failed: no accepted verdict in any attempt", { messageId, attempts, lastError });
    }
  }
  return setAside;
}

function writeLocalRunLog(
  runLogDir: string | undefined,
  finishedAt: Date,
  runId: string,
  payload: Record<string, unknown>,
): string | undefined {
  if (!runLogDir) {
    return undefined;
  }
  mkdirSync(runLogDir, { recursive: true });
  const stamp = finishedAt.toISOString().replaceAll(":", "-").replace(/\.\d{3}Z$/, "Z");
  const runLogPath = join(runLogDir, `whatsapp-run-${stamp}-${runId.slice(0, 8)}.json`);
  writeFileSync(runLogPath, `${JSON.stringify(payload, null, 2)}\n`, "utf8");
  return runLogPath;
}

export async function runWhatsAppClassifier(
  options: RunWhatsAppClassifierOptions = {},
): Promise<SweepSummary> {
  const config = options.config ?? readWhatsAppConfig();
  assertSameOrigin(config.mcpUrl, config.tokenUrl, config.provisionedOrigin);

  const log: Logger = options.log ?? (() => {});
  const now = options.now ?? (() => new Date());
  const startedAt = now();
  const timeLeftMs = () => RunTimeLimitMs - (now().getTime() - startedAt.getTime());
  const runId = options.runId ?? randomUUID();
  const runAgentFn = options.runAgentFn ?? runModelAgent;

  const facts = buildRunFacts({
    source: "whatsapp",
    dryRun: config.dryRun,
    model: config.model,
    batch: config.batch,
    scanPages: config.scanPages,
    maxBudgetUsd: config.maxBudgetUsd,
  });

  // Dry runs ALWAYS use an isolated in-memory reviewed store so a dry run can
  // never read, overwrite, or suppress subsequent live write sweeps.
  // Live write sweeps require a durable reviewedFile (or an injected ReviewedStore)
  // so the resumable cursor and reviewed fingerprints are never lost between ticks.
  if (!config.dryRun && options.reviewed === undefined && !config.reviewedFile) {
    throw new Error(
      "Live write mode (dryRun=false) requires WA_CLASSIFIER_REVIEWED_FILE (or an injected ReviewedStore) to persist the resumable scan cursor and reviewed state.",
    );
  }
  const activeReviewed: ReviewedStore = config.dryRun
    ? new MemoryReviewedStore()
    : (options.reviewed ?? new FileReviewedStore(config.reviewedFile!));

  const ownedClient = options.pegasus === undefined;
  const pegasus = options.pegasus ?? new PegasusWhatsAppClient(config);

  if (pegasus.connect) {
    try {
      await pegasus.connect();
    } catch (error) {
      const finishedAt = now();
      const durationMs = Math.max(0, finishedAt.getTime() - startedAt.getTime());
      if (error instanceof PegasusUnavailableError) {
        log("pegasus unavailable", { status: error.status });
        const unavailableEnding: RunEnding = {
          ...emptyRun("pegasus unavailable"),
          error: error.message,
        };
        const runLogPath = writeLocalRunLog(config.runLogDir, finishedAt, runId, {
          runId,
          recordedAtUtc: finishedAt.toISOString(),
          facts,
          result: { ...unavailableEnding, durationMs },
          refusals: [],
        });
        return {
          runId,
          dryRun: config.dryRun,
          eligibleWindows: 0,
          eligibleTargets: 0,
          verdicts: 0,
          failed: 0,
          outcome: "pegasus unavailable",
          costUsd: 0,
          durationMs,
          ...(runLogPath !== undefined ? { runLogPath } : {}),
        };
      }
      const connectFailedEnding = failedRun(error);
      writeLocalRunLog(config.runLogDir, finishedAt, runId, {
        runId,
        recordedAtUtc: finishedAt.toISOString(),
        facts,
        result: { ...connectFailedEnding, durationMs },
        refusals: [],
      });
      throw error;
    }
  }

  // A close can create the row when its open was lost. Try each destination
  // independently, even when the other one is unavailable.
  const headers = new Map<string, { subject: string; sender?: string }>();
  const recordingErrors: Record<string, string> = {};
  async function record(record: RunRecord, finishedAt?: Date): Promise<void> {
    try {
      await pegasus.recordRun(record);
    } catch (error) {
      recordingErrors[`${record.stage}RecordError`] = messageOf(error);
      log("run record failed", { runId, stage: record.stage, target: "pegasus", error: messageOf(error) });
    }
    if (options.mirror) {
      try {
        const result = record.result;
        await options.mirror(result ? {
          ...record,
          result: { ...result, items: result.items.map(item => ({ ...item, ...headers.get(item.messageId) })) },
        } : record, startedAt, finishedAt);
      } catch (error) {
        log("run record failed", { runId, stage: record.stage, target: "storage", error: messageOf(error) });
      }
    }
  }

  try {
    await record({ runId, stage: "open", operationKey: runKey("open", runId), facts });

    const outcomes = newOutcomes();
    let eligibleWindows = 0;
    let allRunTargets: string[] = [];
    let ending: RunEnding;

    try {
      const initialCursor = config.dryRun ? null : ((await activeReviewed.getCursor?.()) ?? null);
      const collected = await collectWindowBatch(config, pegasus, activeReviewed, initialCursor, {
        outOfTime: () => timeLeftMs() <= RunTimeLimitMs - CollectionTimeLimitMs,
      });

      if (options.mirror) {
        for (const { summary, messages } of collected.details.values()) {
          for (const message of messages) {
            const sender = message.senderName ?? message.senderPhone;
            headers.set(message.messageId, { subject: summary.chatName, ...(sender ? { sender } : {}) });
          }
        }
      }

      // Per Lead PDF1 ruling: target-evidence unavailability (EvidenceUnavailableError)
      // abstains cleanly for staff; unexpected hydration errors remain failed.
      const abstainAt = now().toISOString();
      for (const [messageId, abstained] of collected.abstainedTargets.entries()) {
        outcomes.verdicts.add(messageId);
        outcomes.acts.set(messageId, {
          action: "left_for_staff",
          reason: abstained.reason,
          refusal: "evidence_unavailable",
          at: abstainAt,
        });
        outcomes.decisions.set(messageId, {
          action: "abstain",
          reason: abstained.reason,
          refusalCode: "evidence_unavailable",
        });
        outcomes.refusals.push({
          windowId: abstained.windowId,
          messageId,
          tool: "read_window",
          code: "evidence_unavailable",
          message: abstained.reason,
        });
      }
      for (const [messageId, failure] of collected.failedTargets.entries()) {
        outcomes.failed.set(messageId, failure.reason);
        outcomes.refusals.push({
          windowId: failure.windowId,
          messageId,
          tool: "read_window",
          code: "hydration_failed",
          message: failure.reason,
        });
      }

      eligibleWindows = collected.batch.size;
      const healthyTargets = [...collected.batch.values()].flatMap((w) => w.targetMessageIds);
      const abstainedHydrationTargets = [...collected.abstainedTargets.keys()];
      const failedHydrationTargets = [...collected.failedTargets.keys()];
      // A failed window read counts an attempt only when a window read later
      // in the same sweep succeeded; whole outages and mid-sweep outage tails
      // count nothing.
      const countedFailedTargets = failedHydrationTargets.filter(
        (id) => collected.failedTargets.get(id)?.readSucceededAfter === true,
      );
      allRunTargets = [...healthyTargets, ...abstainedHydrationTargets, ...failedHydrationTargets];

      if (eligibleWindows === 0 && abstainedHydrationTargets.length === 0 && failedHydrationTargets.length === 0) {
        if (!config.dryRun) {
          await activeReviewed.setCursor?.(collected.nextCursor);
        }
        if (collected.ranOutOfTime) {
          throw new Error("The sweep ran out of time before it reached an eligible window.");
        }
        // Aligned with #2523 ClassifierRunPolicy.OutcomeOf("nothing eligible") and awaitingDecision = 0 for WhatsApp.
        ending = emptyRun("nothing eligible", 0);
      } else if (eligibleWindows === 0 && failedHydrationTargets.length === 0 && abstainedHydrationTargets.length > 0) {
        const setAside = config.dryRun
          ? new Set<string>()
          : await recordWindowOutcomes(
              allRunTargets,
              collected.fingerprints,
              outcomes,
              true,
              activeReviewed,
              log,
            );
        if (!config.dryRun) {
          await activeReviewed.setCursor?.(collected.nextCursor);
        }
        const items = buildRunItems(allRunTargets, outcomes, true, setAside);
        ending = {
          outcome: "success",
          eligible: allRunTargets.length,
          awaitingDecision: 0,
          candidatesHidden: false,
          hiddenRuns: 0,
          verdicts: outcomes.verdicts.size,
          failed: 0,
          deferred: 0,
          turns: 0,
          costUsd: 0,
          summary: `Abstained ${abstainedHydrationTargets.length} target(s) due to unavailable target evidence.`,
          items,
        };
      } else if (eligibleWindows === 0 && failedHydrationTargets.length > 0) {
        const outcomeTargets = [...abstainedHydrationTargets, ...countedFailedTargets];
        const setAside = config.dryRun || outcomeTargets.length === 0
          ? new Set<string>()
          : await recordWindowOutcomes(
              outcomeTargets,
              collected.fingerprints,
              outcomes,
              false,
              activeReviewed,
              log,
            );
        if (!config.dryRun) {
          await activeReviewed.setCursor?.(resolveNextCursor(collected, outcomes, setAside));
        }
        const items = buildRunItems(allRunTargets, outcomes, false, setAside);
        ending = {
          outcome: "failed: window evidence unavailable",
          eligible: allRunTargets.length,
          awaitingDecision: 0,
          candidatesHidden: false,
          hiddenRuns: 0,
          verdicts: outcomes.verdicts.size,
          failed: outcomes.failed.size,
          deferred: 0,
          turns: 0,
          costUsd: 0,
          error: "One or more windows could not be hydrated due to unavailable header or PDF evidence.",
          items,
        };
      } else {
        const timeLimitMs = timeLeftMs();
        if (timeLimitMs < MinimumModelTimeMs) {
          // The cursor stays where it was, so the next sweep takes these windows again.
          throw new Error("The sweep ran out of time before the model was called.");
        }
        const readWindowActivity: ReadWindowActivity = {
          opened: new Set<string>(),
          failedReads: new Map<string, number>(),
          nextSeq: 0,
          lastSucceededSeq: -1,
        };
        const toolOptions = {
          runId,
          pegasus,
          batch: collected.batch,
          outcomes,
          readWindowActivity,
          dryRun: config.dryRun,
          log,
          now: () => now().toISOString(),
        };
        const tools = createWhatsAppClassifierTools(toolOptions);
        const server = createWhatsAppClassifierServer(toolOptions);
        const callTool = createToolCaller(tools);

        const agentResult = await runAgentFn(
          {
            anthropicApiKey: config.anthropicApiKey,
            model: config.model,
            maxBudgetUsd: config.maxBudgetUsd,
            server,
            windowCount: eligibleWindows,
            targetCount: healthyTargets.length,
            log,
            timeLimitMs,
          },
          {
            windows: [...collected.batch.values()],
            callTool,
          },
        );

        const coverage = evaluateBatchTargetCoverage(collected.batch.values(), outcomes, {
          completed: agentResult.completed,
          requireProgressOnIncomplete: false,
          batchLabel: "Sweep",
          driverOutcome: agentResult.outcome,
        });

        const coverageFailed = coverage.failureMessage !== undefined;
        if (coverageFailed) {
          recordMissingTargetFailures(coverage, outcomes);
        }

        // An early-ended run (turn/cost limit or non-throwing error) counts one
        // attempt for each window the model opened without giving a verdict;
        // unopened windows count nothing, whether or not another got a verdict.
        if (!agentResult.completed) {
          const reason = `The run ended (${agentResult.outcome}) after opening this window without giving it a verdict.`;
          for (const [windowId, summary] of collected.batch.entries()) {
            if (!readWindowActivity.opened.has(windowId)) {
              continue;
            }
            for (const targetId of summary.targetMessageIds) {
              if (
                !outcomes.verdicts.has(targetId)
                && !outcomes.failed.has(targetId)
                && !outcomes.deferred.has(targetId)
              ) {
                outcomes.failed.set(targetId, reason);
              }
            }
          }
        }

        // A failed model re-read (pegasus.getWindow threw inside read_window)
        // counts an attempt only when a later read_window in the same run
        // returned content; otherwise it counts nothing and the window stays
        // open for the next sweep.
        const unprovedFailedRereadTargets = new Set<string>();
        for (const [windowId, failSeq] of readWindowActivity.failedReads.entries()) {
          if (failSeq < readWindowActivity.lastSucceededSeq) {
            continue;
          }
          const summary = collected.batch.get(windowId);
          if (!summary) {
            continue;
          }
          for (const targetId of summary.targetMessageIds) {
            if (!outcomes.verdicts.has(targetId)) {
              unprovedFailedRereadTargets.add(targetId);
            }
          }
        }

        const effectiveCompleted = agentResult.completed && !coverageFailed;
        const countedHealthyTargets = healthyTargets.filter((id) => !unprovedFailedRereadTargets.has(id));
        const outcomeTargets = [...countedHealthyTargets, ...abstainedHydrationTargets, ...countedFailedTargets];
        const setAside = config.dryRun
          ? new Set<string>()
          : await recordWindowOutcomes(
              outcomeTargets,
              collected.fingerprints,
              outcomes,
              effectiveCompleted,
              activeReviewed,
              log,
            );
        if (!config.dryRun) {
          await activeReviewed.setCursor?.(resolveNextCursor(collected, outcomes, setAside));
        }

        const items = buildRunItems(allRunTargets, outcomes, effectiveCompleted, setAside);

        if (coverage.failureMessage !== undefined) {
          ending = failedRun(new Error(coverage.failureMessage), {
            eligible: allRunTargets.length,
            awaitingDecision: 0,
            verdicts: outcomes.verdicts.size,
            failed: outcomes.failed.size,
            deferred: outcomes.deferred.size,
            turns: agentResult.turns,
            costUsd: agentResult.costUsd,
            ...(agentResult.summary !== undefined ? { summary: agentResult.summary } : {}),
            items,
          });
        } else {
          // Aligned with ClassifierRunPolicy.OutcomeOf:
          // "success" -> Completed, "error_max_turns" | "error_max_budget_usd" -> CutShort, else Failed.
          const normalizedOutcome = agentResult.completed
            ? "success"
            : agentResult.outcome;

          ending = {
            outcome: normalizedOutcome,
            eligible: allRunTargets.length,
            // #2523 specifies awaitingDecision = 0 for WhatsApp runs (message_list has no total backlog count).
            awaitingDecision: 0,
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
      }
    } catch (error) {
      const items = buildRunItems(allRunTargets, outcomes, false);
      ending = failedRun(error, {
        eligible: allRunTargets.length,
        verdicts: outcomes.verdicts.size,
        failed: outcomes.failed.size,
        deferred: outcomes.deferred.size,
        items,
      });
    }

    const finishedAt = now();
    const durationMs = Math.max(0, finishedAt.getTime() - startedAt.getTime());

    await record({
      runId,
      stage: "close",
      operationKey: runKey("close", runId),
      facts,
      result: { ...ending, durationMs },
    }, finishedAt);

    const runLogPath = writeLocalRunLog(config.runLogDir, finishedAt, runId, {
      runId,
      recordedAtUtc: finishedAt.toISOString(),
      facts,
      result: { ...ending, durationMs },
      refusals: outcomes.refusals,
      ...recordingErrors,
    });

    return {
      runId,
      dryRun: config.dryRun,
      eligibleWindows,
      eligibleTargets: allRunTargets.length,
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
