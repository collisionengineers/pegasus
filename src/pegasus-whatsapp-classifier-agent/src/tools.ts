// The WhatsApp classifier's seven in-process MCP tools, shared by offline
// replay (PR 03) and the test-instance runtime (PR 06).
//
// Permitted writes are strictly link_case (no follow-ons) and mark_no_case
// (NoCaseNeeded | PrePegasusCase). No create_case, close_case, unlink_case,
// or WhatsApp send tool is exposed. Every write re-reads live window state
// and enforces guardrails.ts before calling Pegasus.

import { createSdkMcpServer, tool } from "@anthropic-ai/claude-agent-sdk";
import { z } from "zod";
import type {
  WhatsAppCandidateCase,
  WhatsAppClassifierPegasus,
  WhatsAppExpectedVersion,
  WhatsAppWindowDetail,
  WhatsAppWindowSummary,
} from "./contract.js";
import {
  buildOperationKey,
  checkLinkCaseDestination,
  checkMarkNoCasePolicy,
  checkWindowWriteMessages,
  normalizeReason,
  normalizeUniqueMessageIds,
} from "./guardrails.js";
import { messageOf, type RunOutcomes } from "./runs.js";

export const ServerName = "whatsapp-classifier";

export const ToolNames = [
  "list_eligible_windows",
  "read_window",
  "search_cases",
  "read_case",
  "link_case",
  "mark_no_case",
  "leave_messages",
] as const;

export type WhatsAppToolName = (typeof ToolNames)[number];

export const BodyLimit = 4000;
export const PdfTextLimit = 6000;
/** Hard serialized UTF-8 byte budget for one read_window tool response. */
export const ReadWindowMaxResponseChars = 20_000;
const SearchLimit = 10;

export interface ToolCallResult {
  text: string;
  isError: boolean;
}

export interface WhatsAppWindowReadPage extends WhatsAppWindowDetail {
  page: {
    startIndex: number;
    endIndex: number;
    totalMessages: number;
    hasMore: boolean;
    nextCursor: string | null;
  };
}

export interface Logger {
  (message: string, properties?: Record<string, unknown>): void;
}

/** Tracks read_window calls in order during one model run. */
export interface ReadWindowActivity {
  /** Windows whose content read_window returned during this run. */
  opened: Set<string>;
  /** Latest call sequence number of a non-abstain failed read_window per windowId. */
  failedReads: Map<string, number>;
  /** Monotonic sequence counter for read_window outcomes in this run. */
  nextSeq: number;
  /** Sequence number of the last read_window call that returned content, or -1. */
  lastSucceededSeq: number;
}

export interface WhatsAppClassifierToolOptions {
  runId: string;
  pegasus: WhatsAppClassifierPegasus;
  batch: ReadonlyMap<string, WhatsAppWindowSummary>;
  outcomes: RunOutcomes;
  /** Tracks opened windows and failed re-reads in call order for this run. */
  readWindowActivity?: ReadWindowActivity;
  dryRun: boolean;
  log: Logger;
  now?: () => string;
}

function text(value: unknown, isError = false) {
  return {
    content: [
      {
        type: "text" as const,
        text: typeof value === "string" ? value : JSON.stringify(value, null, 2),
      },
    ],
    ...(isError ? { isError: true } : {}),
  };
}

function clip(value: string | null | undefined, limit: number): string | null {
  if (value === null || value === undefined) {
    return null;
  }
  if (value.length <= limit) {
    return value;
  }
  const end = safeSliceEnd(value, 0, limit);
  return `${value.slice(0, end)}…`;
}

/** The tools without the MCP server wrapper, so replay drivers and unit tests can invoke handlers directly. */
export function createWhatsAppClassifierTools(options: WhatsAppClassifierToolOptions) {
  const { runId, pegasus, batch, outcomes, readWindowActivity, dryRun, log } = options;
  const nowIso = options.now ?? (() => new Date().toISOString());

  // Cases the agent is allowed to link a given window to: candidateCases from
  // read_window plus open Cases returned by search_cases for that window.
  const allowedCasesByWindow = new Map<string, Map<string, WhatsAppCandidateCase>>();
  // Observed message versions per window at read_window time so late edits/context
  // changes between read and write fail safely as stale_version.
  const observedVersionsByWindow = new Map<string, Map<string, number>>();
  // Consistent paged read snapshot per window across read_window turns (populated
  // on fresh page-1 reads when cursor is omitted; writes always re-read live state).
  const windowReadSnapshots = new Map<string, { detail: WhatsAppWindowDetail; pages: BuiltReadWindowPage[] }>();

  function allowedCasesFor(windowId: string): Map<string, WhatsAppCandidateCase> {
    let map = allowedCasesByWindow.get(windowId);
    if (!map) {
      map = new Map();
      allowedCasesByWindow.set(windowId, map);
    }
    return map;
  }

  function registerCases(windowId: string, cases: readonly WhatsAppCandidateCase[]): void {
    const map = allowedCasesFor(windowId);
    for (const item of cases) {
      map.set(item.caseId.toLowerCase(), item);
    }
  }

  function recordObservedVersions(windowId: string, detail: WhatsAppWindowDetail): void {
    const map = new Map<string, number>();
    for (const msg of detail.messages) {
      map.set(msg.messageId.toLowerCase(), msg.version ?? 1);
    }
    observedVersionsByWindow.set(windowId, map);
  }

  function checkAndBuildExpectedVersions(
    windowId: string,
    fresh: WhatsAppWindowDetail,
    uniqueIds: readonly string[],
  ): { ok: true; expectedVersions: WhatsAppExpectedVersion[] } | { ok: false; message: string; staleIds: string[] } {
    const observed = observedVersionsByWindow.get(windowId);
    const freshById = new Map(fresh.messages.map((m) => [m.messageId.toLowerCase(), m]));
    const expectedVersions: WhatsAppExpectedVersion[] = [];
    const staleIds: string[] = [];

    for (const id of uniqueIds) {
      const lower = id.toLowerCase();
      const msg = freshById.get(lower);
      const currentVersion = msg?.version ?? 1;
      const seenVersion = observed?.get(lower);
      if (seenVersion !== undefined && seenVersion !== currentVersion) {
        staleIds.push(id);
      } else {
        expectedVersions.push({ messageId: id, version: currentVersion });
      }
    }

    if (staleIds.length > 0) {
      return {
        ok: false,
        staleIds,
        message: `Target message(s) changed since read_window (${staleIds.join(", ")}); re-read window before deciding.`,
      };
    }
    return { ok: true, expectedVersions };
  }

  function isLostResponseError(error: unknown): boolean {
    const msg = messageOf(error).toLowerCase();
    return msg.includes("timed out")
      || msg.includes("timeout")
      || msg.includes("econnreset")
      || msg.includes("socket hang up")
      || msg.includes("fetch failed");
  }

  function hasCommittedWriteDecision(messageId: string): boolean {
    const prior = outcomes.decisions.get(messageId);
    return prior?.action === "link_case" || prior?.action === "mark_no_case";
  }

  function recordRefusal(
    windowId: string,
    messageIds: readonly string[],
    toolName: string,
    code: string,
    reason: string,
    abstainForStaff: boolean,
  ): void {
    const at = nowIso();
    for (const messageId of messageIds) {
      outcomes.refusals.push({ windowId, messageId, tool: toolName, code, message: reason });
      // Never overwrite an already-committed link_case or mark_no_case decision
      // (including on a late cancellation refusal).
      if (hasCommittedWriteDecision(messageId)) {
        continue;
      }
      if (abstainForStaff) {
        outcomes.verdicts.add(messageId);
        outcomes.failed.delete(messageId);
        outcomes.acts.set(messageId, { action: "left_for_staff", reason, refusal: code, at });
        outcomes.decisions.set(messageId, { action: "abstain", reason, refusalCode: code });
      } else if (!outcomes.verdicts.has(messageId)) {
        outcomes.failed.set(messageId, `${code}: ${reason}`);
      }
    }
  }

  function scopeDetailToBatch(windowId: string, detail: WhatsAppWindowDetail): WhatsAppWindowDetail {
    const assigned = batch.get(windowId);
    if (!assigned) {
      return detail;
    }
    const assignedLower = new Set(assigned.targetMessageIds.map((id) => id.toLowerCase()));
    const scopedTargets = detail.summary.targetMessageIds.filter((id) => assignedLower.has(id.toLowerCase()));
    const scopedTargetSet = new Set(scopedTargets.map((id) => id.toLowerCase()));
    const scopedMessages = detail.messages.map((msg) => ({
      ...msg,
      isTarget: scopedTargetSet.has(msg.messageId.toLowerCase()),
    }));
    const latestTarget = scopedMessages.filter((m) => m.isTarget).at(-1);
    return {
      ...detail,
      summary: {
        ...detail.summary,
        targetMessageIds: scopedTargets,
        latestTargetUtc: latestTarget?.timestampUtc ?? detail.summary.latestTargetUtc,
      },
      messages: scopedMessages,
    };
  }

  const listEligibleWindows = tool(
    "list_eligible_windows",
    "Lists the undecided WhatsApp chat windows in this run's batch (headers only). Call this first.",
    {},
    async () => {
      const items = [...batch.values()];
      log("list_eligible_windows", { count: items.length });
      return text({ count: items.length, windows: items });
    },
    { annotations: { readOnlyHint: true, openWorldHint: false } },
  );

  const readWindow = tool(
    "read_window",
    "Reads one eligible chat window: confirmed contacts, ±5 surrounding messages, photo plate reads, extracted PDF text, and candidate open Cases. Large windows are paged in bounded UTF-8 pages; when page.hasMore is true, call read_window again with cursor=page.nextCursor until page.hasMore is false. Each page returns structured messages (and paged candidateCases on initial page(s)) with that page's targetMessageIds.",
    {
      windowId: z.string().min(1).describe("windowId from list_eligible_windows"),
      cursor: z.string().min(1).optional().describe("Optional page cursor returned as page.nextCursor by a previous read_window call for this window"),
    },
    async (args) => {
      const assigned = batch.get(args.windowId);
      if (!assigned) {
        return text(`Window '${args.windowId}' is not in this run's eligible batch.`, true);
      }
      const isContinuation = args.cursor !== undefined;
      let pageIndex = 0;
      if (isContinuation) {
        const trimmedCursor = args.cursor!.trim();
        if (!/^\d+$/.test(trimmedCursor)) {
          return text(`Invalid read_window cursor '${args.cursor}' for window '${args.windowId}'.`, true);
        }
        pageIndex = Number(trimmedCursor);
      }

      let snapshot: { detail: WhatsAppWindowDetail; pages: BuiltReadWindowPage[] };
      if (isContinuation) {
        const cached = windowReadSnapshots.get(args.windowId);
        if (!cached) {
          return text(
            `Call read_window without cursor first before paging window '${args.windowId}'.`,
            true,
          );
        }
        snapshot = cached;
      } else {
        let rawDetail: WhatsAppWindowDetail | null;
        try {
          rawDetail = await pegasus.getWindow(args.windowId);
        } catch (error) {
          const msg = messageOf(error);
          const abstain = error instanceof Error && error.name === "EvidenceUnavailableError";
          if (!abstain && readWindowActivity) {
            readWindowActivity.failedReads.set(args.windowId, readWindowActivity.nextSeq++);
          }
          recordRefusal(args.windowId, assigned.targetMessageIds, "read_window", "evidence_unavailable", msg, abstain);
          log("read_window failed", { windowId: args.windowId, error: msg, abstain });
          return text(`Window '${args.windowId}' evidence is unavailable: ${msg}`, true);
        }
        if (!rawDetail) {
          return text(`Window '${args.windowId}' is no longer available.`, true);
        }
        const detail = scopeDetailToBatch(args.windowId, rawDetail);
        const pages = buildReadWindowPages(detail, ReadWindowMaxResponseChars);
        snapshot = { detail, pages };
        windowReadSnapshots.set(args.windowId, snapshot);
        registerCases(args.windowId, detail.candidateCases);
        // Pin observed versions once for ALL messages in the initial snapshot
        // (including default version 1); continuation pages never refresh them.
        recordObservedVersions(args.windowId, detail);
      }

      const selectedPage = snapshot.pages[pageIndex];
      if (!selectedPage) {
        return text(
          `Invalid read_window cursor '${args.cursor}' for window '${args.windowId}' (totalPages=${snapshot.pages.length}).`,
          true,
        );
      }

      const responseBytes = Buffer.byteLength(selectedPage.serialized, "utf8");
      if (responseBytes > ReadWindowMaxResponseChars) {
        const msg = `Window '${args.windowId}' evidence is unavailable: serialized page ${pageIndex} (${responseBytes} UTF-8 bytes) exceeds the ${ReadWindowMaxResponseChars}-byte read_window limit.`;
        const affectedTargets = selectedPage.payload.summary.targetMessageIds.length > 0
          ? selectedPage.payload.summary.targetMessageIds
          : assigned.targetMessageIds;
        recordRefusal(args.windowId, affectedTargets, "read_window", "evidence_unavailable", msg, true);
        log("read_window failed", { windowId: args.windowId, pageIndex, responseBytes, error: msg, abstain: true });
        return text(msg, true);
      }

      if (readWindowActivity) {
        readWindowActivity.opened.add(args.windowId);
        // Only a fresh read that actually called Pegasus proves Pegasus answered;
        // continuation pages come from windowReadSnapshots without a server call.
        if (!isContinuation) {
          readWindowActivity.lastSucceededSeq = readWindowActivity.nextSeq++;
        }
      }
      log("read_window", {
        windowId: args.windowId,
        targets: snapshot.detail.summary.targetMessageIds.length,
        pageIndex,
        totalPages: snapshot.pages.length,
        messages: selectedPage.payload.messages.length,
        totalMessages: selectedPage.payload.page.totalMessages,
        startIndex: selectedPage.payload.page.startIndex,
        endIndex: selectedPage.payload.page.endIndex,
        hasMore: selectedPage.payload.page.hasMore,
        responseBytes,
        candidateCases: selectedPage.payload.candidateCases.length,
      });
      return text(selectedPage.serialized);
    },
    { annotations: { readOnlyHint: true, openWorldHint: false } },
  );

  const searchCases = tool(
    "search_cases",
    "Read-only. Searches open Pegasus Cases by Case/PO reference, vehicle registration, claimant name, or claim number for one window.",
    {
      windowId: z.string().min(1).describe("windowId from list_eligible_windows this search is for"),
      query: z.string().min(1).max(200).describe("Reference, registration, claimant, or claim number"),
    },
    async (args) => {
      if (!batch.has(args.windowId)) {
        return text(`Window '${args.windowId}' is not in this run's eligible batch.`, true);
      }
      try {
        const hits = await pegasus.searchCases(args.query, SearchLimit);
        registerCases(args.windowId, hits);
        log("search_cases", { windowId: args.windowId, query: args.query, hits: hits.length });
        return text({ query: args.query, count: hits.length, cases: hits });
      } catch (error) {
        log("search_cases failed", { windowId: args.windowId, query: args.query, error: messageOf(error) });
        return text(`Pegasus refused the Case search: ${messageOf(error)}`, true);
      }
    },
    { annotations: { readOnlyHint: true, openWorldHint: false } },
  );

  const readCase = tool(
    "read_case",
    "Read-only. Reads one Pegasus Case's reference, registration, claimant, claim number, Principal, and stage.",
    {
      caseId: z.string().min(1).describe("Case identifier"),
    },
    async (args) => {
      const found = await pegasus.getCase(args.caseId);
      if (!found) {
        return text(`Case '${args.caseId}' was not found.`, true);
      }
      log("read_case", { caseId: found.caseId, caseReference: found.caseReference });
      return text(found);
    },
    { annotations: { readOnlyHint: true, openWorldHint: false } },
  );

  const linkCase = tool(
    "link_case",
    "Links 1 to 100 undecided target messages in an eligible window to one open Pegasus Case (no follow-on actions). Refuses staff-decided, already-linked, revoked, excluded, or cancellation-wording messages.",
    {
      windowId: z.string().min(1).describe("windowId from list_eligible_windows"),
      caseId: z.string().min(1).describe("Case identifier from read_window candidateCases or search_cases"),
      messageIds: z.array(z.string().min(1)).min(1).max(100).describe("Target messageIds in this window"),
      reason: z.string().min(1).max(900).describe("Short evidence-backed reason for linking"),
    },
    async (args) => {
      const uniqueIds = normalizeUniqueMessageIds(args.messageIds);
      if (!batch.has(args.windowId)) {
        recordRefusal(args.windowId, uniqueIds, "link_case", "outside_batch", `Window '${args.windowId}' is not in this run's eligible batch.`, false);
        return text(`Window '${args.windowId}' is not in this run's eligible batch.`, true);
      }

      let rawFresh: WhatsAppWindowDetail | null;
      try {
        rawFresh = await pegasus.getWindow(args.windowId);
      } catch (error) {
        const msg = messageOf(error);
        const abstain = error instanceof Error && error.name === "EvidenceUnavailableError";
        recordRefusal(args.windowId, uniqueIds, "link_case", "evidence_unavailable", msg, abstain);
        log("link_case failed", { windowId: args.windowId, error: msg, abstain });
        return text(`Window '${args.windowId}' evidence is unavailable: ${msg}`, true);
      }
      if (!rawFresh) {
        recordRefusal(args.windowId, uniqueIds, "link_case", "outside_batch", `Window '${args.windowId}' is no longer available.`, false);
        return text(`Window '${args.windowId}' is no longer available.`, true);
      }
      const fresh = scopeDetailToBatch(args.windowId, rawFresh);
      registerCases(args.windowId, fresh.candidateCases);

      const messageCheck = checkWindowWriteMessages(fresh, uniqueIds, "link_case");
      if (!messageCheck.ok) {
        const abstain = messageCheck.code === "cancellation_wording"
          || messageCheck.code === "picture_left_to_grouping";
        recordRefusal(args.windowId, uniqueIds, "link_case", messageCheck.code, messageCheck.message, abstain);
        log("link_case refused", { windowId: args.windowId, code: messageCheck.code, messageIds: uniqueIds });
        return text(messageCheck.message, true);
      }

      for (const id of uniqueIds) {
        const prior = outcomes.decisions.get(id);
        if (prior?.action === "link_case") {
          const code = "already_linked";
          const msg = `Message ${id} was already linked to ${prior.caseReference} in this run; never link one message to multiple distinct Cases.`;
          recordRefusal(args.windowId, [id], "link_case", code, msg, false);
          return text(msg, true);
        }
        if (prior?.action === "mark_no_case") {
          const code = "already_marked";
          const msg = `Message ${id} was already marked ${prior.decision} in this run.`;
          recordRefusal(args.windowId, [id], "link_case", code, msg, false);
          return text(msg, true);
        }
      }

      const allowedCases = allowedCasesFor(args.windowId);
      const caseCheck = checkLinkCaseDestination(args.caseId, allowedCases);
      if (!caseCheck.ok) {
        const abstain = caseCheck.code === "ineligible_case_destination";
        recordRefusal(args.windowId, uniqueIds, "link_case", caseCheck.code, caseCheck.message, abstain);
        log("link_case refused", { windowId: args.windowId, code: caseCheck.code, caseId: args.caseId, abstain });
        return text(caseCheck.message, true);
      }

      const targetCase = allowedCases.get(args.caseId.trim().toLowerCase());
      if (!targetCase) {
        recordRefusal(args.windowId, uniqueIds, "link_case", "unknown_case", `Case ${args.caseId} was not found.`, false);
        return text(`Case ${args.caseId} was not found.`, true);
      }

      const versionCheck = checkAndBuildExpectedVersions(args.windowId, fresh, uniqueIds);
      if (!versionCheck.ok) {
        recordRefusal(args.windowId, versionCheck.staleIds, "link_case", "stale_version", versionCheck.message, false);
        log("link_case refused", { windowId: args.windowId, code: "stale_version", messageIds: versionCheck.staleIds });
        return text(versionCheck.message, true);
      }

      const reason = normalizeReason(args.reason);
      const opKey = buildOperationKey("link", runId, args.windowId, uniqueIds, targetCase.caseId);
      const at = nowIso();

      if (dryRun) {
        for (const id of uniqueIds) {
          outcomes.verdicts.add(id);
          outcomes.failed.delete(id);
          outcomes.acts.set(id, {
            action: "linked",
            caseId: targetCase.caseId,
            caseReference: targetCase.caseReference,
            reason,
            at,
          });
          outcomes.decisions.set(id, {
            action: "link_case",
            caseId: targetCase.caseId,
            caseReference: targetCase.caseReference,
            reason,
          });
        }
        log("link_case dry_run", { windowId: args.windowId, caseReference: targetCase.caseReference, count: uniqueIds.length });
        return text(`Dry run: would link ${uniqueIds.length} message(s) to ${targetCase.caseReference}.`);
      }

      const linkPayload = {
        caseId: targetCase.caseId,
        messageIds: uniqueIds,
        reason,
        operationKey: opKey,
        eligibleOnly: true,
        expectedVersions: versionCheck.expectedVersions,
      };

      try {
        let result;
        let retried = false;
        try {
          result = await pegasus.linkCase(linkPayload);
        } catch (firstError) {
          if (!isLostResponseError(firstError)) {
            throw firstError;
          }
          retried = true;
          log("link_case lost_response_retry", { windowId: args.windowId, operationKey: opKey, error: messageOf(firstError) });
          result = await pegasus.linkCase(linkPayload);
        }

        const allowAlreadyLinkedAsSettled = retried || result.replayed;
        const settledIds = [
          ...result.linkedMessageIds,
          ...(allowAlreadyLinkedAsSettled ? result.alreadyLinkedMessageIds : []),
        ];
        const unexpectedAlreadyLinkedIds = allowAlreadyLinkedAsSettled ? [] : result.alreadyLinkedMessageIds;
        const accountedLower = new Set(
          [...result.linkedMessageIds, ...result.alreadyLinkedMessageIds, ...result.refusedMessageIds]
            .map((id) => id.toLowerCase()),
        );
        const unaccountedIds = uniqueIds.filter((id) => !accountedLower.has(id.toLowerCase()));
        const caseReference = targetCase.caseReference;

        for (const id of settledIds) {
          outcomes.verdicts.add(id);
          outcomes.written.add(id);
          outcomes.failed.delete(id);
          outcomes.acts.set(id, {
            action: "linked",
            caseId: targetCase.caseId,
            caseReference,
            reason,
            at,
          });
          outcomes.decisions.set(id, {
            action: "link_case",
            caseId: targetCase.caseId,
            caseReference,
            reason,
          });
        }
        if (unexpectedAlreadyLinkedIds.length > 0) {
          recordRefusal(
            args.windowId,
            unexpectedAlreadyLinkedIds,
            "link_case",
            "already_linked",
            `Pegasus reported ${unexpectedAlreadyLinkedIds.length} message(s) already linked to ${caseReference} before this write.`,
            false,
          );
        }
        if (result.refusedMessageIds.length > 0) {
          recordRefusal(
            args.windowId,
            result.refusedMessageIds,
            "link_case",
            "pegasus_refused",
            `Pegasus refused linking ${result.refusedMessageIds.length} message(s) to ${caseReference}.`,
            false,
          );
        }
        if (unaccountedIds.length > 0) {
          recordRefusal(
            args.windowId,
            unaccountedIds,
            "link_case",
            "pegasus_error",
            `Pegasus returned no outcome for ${unaccountedIds.length} requested message(s).`,
            false,
          );
        }
        const totalNotLinked = unexpectedAlreadyLinkedIds.length + result.refusedMessageIds.length + unaccountedIds.length;
        if (totalNotLinked > 0) {
          return text(
            `Linked ${settledIds.length} message(s) to ${caseReference}; Pegasus did not link ${totalNotLinked} message(s).`,
            true,
          );
        }
        log("link_case", { windowId: args.windowId, caseReference, count: settledIds.length, replayed: retried || result.replayed });
        return text(`Linked ${settledIds.length} message(s) to ${caseReference}.`);
      } catch (error) {
        const msg = messageOf(error);
        recordRefusal(args.windowId, uniqueIds, "link_case", "pegasus_error", msg, false);
        log("link_case failed", { windowId: args.windowId, caseId: targetCase.caseId, error: msg });
        return text(`Pegasus refused link_case: ${msg}`, true);
      }
    },
    { annotations: { readOnlyHint: false, destructiveHint: false, idempotentHint: true, openWorldHint: false } },
  );

  const markNoCase = tool(
    "mark_no_case",
    "Marks 1 to 100 undecided target messages in an eligible window as NoCaseNeeded or PrePegasusCase. Never overwrites staff or rule decisions, and always refuses cancellation wording.",
    {
      windowId: z.string().min(1).describe("windowId from list_eligible_windows"),
      messageIds: z.array(z.string().min(1)).min(1).max(100).describe("Target messageIds in this window"),
      decision: z.enum(["NoCaseNeeded", "PrePegasusCase"]).describe("NoCaseNeeded for chatter, PrePegasusCase for pre-Pegasus jobs"),
      reason: z.string().min(1).max(900).describe("Short evidence-backed reason for marking"),
    },
    async (args) => {
      const uniqueIds = normalizeUniqueMessageIds(args.messageIds);
      if (!batch.has(args.windowId)) {
        recordRefusal(args.windowId, uniqueIds, "mark_no_case", "outside_batch", `Window '${args.windowId}' is not in this run's eligible batch.`, false);
        return text(`Window '${args.windowId}' is not in this run's eligible batch.`, true);
      }

      let rawFresh: WhatsAppWindowDetail | null;
      try {
        rawFresh = await pegasus.getWindow(args.windowId);
      } catch (error) {
        const msg = messageOf(error);
        const abstain = error instanceof Error && error.name === "EvidenceUnavailableError";
        recordRefusal(args.windowId, uniqueIds, "mark_no_case", "evidence_unavailable", msg, abstain);
        log("mark_no_case failed", { windowId: args.windowId, error: msg, abstain });
        return text(`Window '${args.windowId}' evidence is unavailable: ${msg}`, true);
      }
      if (!rawFresh) {
        recordRefusal(args.windowId, uniqueIds, "mark_no_case", "outside_batch", `Window '${args.windowId}' is no longer available.`, false);
        return text(`Window '${args.windowId}' is no longer available.`, true);
      }
      const fresh = scopeDetailToBatch(args.windowId, rawFresh);

      const messageCheck = checkWindowWriteMessages(fresh, uniqueIds, "mark_no_case");
      if (!messageCheck.ok) {
        const abstain = messageCheck.code === "cancellation_wording";
        recordRefusal(args.windowId, uniqueIds, "mark_no_case", messageCheck.code, messageCheck.message, abstain);
        log("mark_no_case refused", { windowId: args.windowId, code: messageCheck.code, messageIds: uniqueIds });
        return text(messageCheck.message, true);
      }

      for (const id of uniqueIds) {
        const prior = outcomes.decisions.get(id);
        if (prior?.action === "link_case") {
          const msg = `Message ${id} was already linked to ${prior.caseReference} in this run.`;
          recordRefusal(args.windowId, [id], "mark_no_case", "already_linked", msg, false);
          return text(msg, true);
        }
        if (prior?.action === "mark_no_case") {
          const msg = `Message ${id} was already marked ${prior.decision} in this run.`;
          recordRefusal(args.windowId, [id], "mark_no_case", "already_marked", msg, false);
          return text(msg, true);
        }
      }

      const freshById = new Map(fresh.messages.map((m) => [m.messageId.toLowerCase(), m]));
      const targetMessages = uniqueIds
        .map((id) => freshById.get(id.toLowerCase()))
        .filter((m): m is NonNullable<typeof m> => m !== undefined);
      const markPolicy = checkMarkNoCasePolicy(targetMessages, args.decision);
      if (!markPolicy.ok) {
        recordRefusal(args.windowId, uniqueIds, "mark_no_case", markPolicy.code, markPolicy.message, true);
        log("mark_no_case refused", { windowId: args.windowId, code: markPolicy.code, messageIds: uniqueIds });
        return text(markPolicy.message, true);
      }

      const versionCheck = checkAndBuildExpectedVersions(args.windowId, fresh, uniqueIds);
      if (!versionCheck.ok) {
        recordRefusal(args.windowId, versionCheck.staleIds, "mark_no_case", "stale_version", versionCheck.message, false);
        log("mark_no_case refused", { windowId: args.windowId, code: "stale_version", messageIds: versionCheck.staleIds });
        return text(versionCheck.message, true);
      }

      const reason = normalizeReason(args.reason);
      const opKey = buildOperationKey("mark", runId, args.windowId, uniqueIds, args.decision);
      const at = nowIso();

      if (dryRun) {
        for (const id of uniqueIds) {
          outcomes.verdicts.add(id);
          outcomes.failed.delete(id);
          outcomes.acts.set(id, { action: "marked", category: args.decision, reason, at });
          outcomes.decisions.set(id, { action: "mark_no_case", decision: args.decision, reason });
        }
        log("mark_no_case dry_run", { windowId: args.windowId, decision: args.decision, count: uniqueIds.length });
        return text(`Dry run: would mark ${uniqueIds.length} message(s) as ${args.decision}.`);
      }

      const markPayload = {
        messageIds: uniqueIds,
        decision: args.decision,
        reason,
        operationKey: opKey,
        eligibleOnly: true,
        expectedVersions: versionCheck.expectedVersions,
      };

      try {
        let result;
        let retried = false;
        try {
          result = await pegasus.markNoCase(markPayload);
        } catch (firstError) {
          if (!isLostResponseError(firstError)) {
            throw firstError;
          }
          retried = true;
          log("mark_no_case lost_response_retry", { windowId: args.windowId, operationKey: opKey, error: messageOf(firstError) });
          result = await pegasus.markNoCase(markPayload);
        }
        const allowAlreadyMarkedAsSettled = retried || result.replayed;
        const settled: string[] = [];
        const refused: string[] = [];
        const seenLower = new Set<string>();
        for (const item of result.items) {
          seenLower.add(item.messageId.toLowerCase());
          if (item.outcome === "Marked" || (allowAlreadyMarkedAsSettled && item.outcome === "AlreadyMarked")) {
            settled.push(item.messageId);
            outcomes.verdicts.add(item.messageId);
            outcomes.written.add(item.messageId);
            outcomes.failed.delete(item.messageId);
            outcomes.acts.set(item.messageId, { action: "marked", category: args.decision, reason, at });
            outcomes.decisions.set(item.messageId, { action: "mark_no_case", decision: args.decision, reason });
          } else {
            refused.push(item.messageId);
          }
        }
        const unaccounted = uniqueIds.filter((id) => !seenLower.has(id.toLowerCase()));
        if (refused.length > 0) {
          recordRefusal(
            args.windowId,
            refused,
            "mark_no_case",
            "pegasus_refused",
            `Pegasus did not mark ${refused.length} message(s) as ${args.decision}.`,
            false,
          );
        }
        if (unaccounted.length > 0) {
          recordRefusal(
            args.windowId,
            unaccounted,
            "mark_no_case",
            "pegasus_error",
            `Pegasus returned no mark outcome for ${unaccounted.length} requested message(s).`,
            false,
          );
        }
        if (refused.length > 0 || unaccounted.length > 0) {
          return text(
            `Marked ${settled.length} message(s) as ${args.decision}; ${refused.length + unaccounted.length} message(s) were not marked.`,
            true,
          );
        }
        log("mark_no_case", { windowId: args.windowId, decision: args.decision, count: settled.length, replayed: retried || result.replayed });
        return text(`Marked ${settled.length} message(s) as ${args.decision}.`);
      } catch (error) {
        const msg = messageOf(error);
        recordRefusal(args.windowId, uniqueIds, "mark_no_case", "pegasus_error", msg, false);
        log("mark_no_case failed", { windowId: args.windowId, decision: args.decision, error: msg });
        return text(`Pegasus refused mark_no_case: ${msg}`, true);
      }
    },
    { annotations: { readOnlyHint: false, destructiveHint: false, idempotentHint: true, openWorldHint: false } },
  );

  const leaveMessages = tool(
    "leave_messages",
    "Abstains and leaves 1 to 100 target messages Undecided for staff (use when evidence is ambiguous, insufficient, or contains cancellation wording).",
    {
      windowId: z.string().min(1).describe("windowId from list_eligible_windows"),
      messageIds: z.array(z.string().min(1)).min(1).max(100).describe("Target messageIds to leave for staff"),
      reason: z.string().min(1).max(900).describe("Short reason why staff should decide"),
    },
    async (args) => {
      const uniqueIds = normalizeUniqueMessageIds(args.messageIds);
      const summary = batch.get(args.windowId);
      if (!summary) {
        recordRefusal(args.windowId, uniqueIds, "leave_messages", "outside_batch", `Window '${args.windowId}' is not in this run's eligible batch.`, false);
        return text(`Window '${args.windowId}' is not in this run's eligible batch.`, true);
      }
      const allowedTargets = new Set(summary.targetMessageIds.map((id) => id.toLowerCase()));
      for (const id of uniqueIds) {
        if (!allowedTargets.has(id.toLowerCase())) {
          recordRefusal(args.windowId, [id], "leave_messages", "outside_batch", `Message ${id} is not an eligible target in window ${args.windowId}.`, false);
          return text(`Message ${id} is not an eligible target in window ${args.windowId}.`, true);
        }
        const prior = outcomes.decisions.get(id);
        if (prior?.action === "link_case") {
          const msg = `Message ${id} was already linked to ${prior.caseReference} in this run; leave_messages cannot replace a committed link.`;
          recordRefusal(args.windowId, [id], "leave_messages", "already_linked", msg, false);
          return text(msg, true);
        }
        if (prior?.action === "mark_no_case") {
          const msg = `Message ${id} was already marked ${prior.decision} in this run; leave_messages cannot replace a committed mark.`;
          recordRefusal(args.windowId, [id], "leave_messages", "already_marked", msg, false);
          return text(msg, true);
        }
      }
      const reason = normalizeReason(args.reason);
      const at = nowIso();
      for (const id of uniqueIds) {
        outcomes.verdicts.add(id);
        outcomes.failed.delete(id);
        outcomes.acts.set(id, { action: "left_for_staff", reason, at });
        outcomes.decisions.set(id, { action: "abstain", reason });
      }
      log("leave_messages", { windowId: args.windowId, count: uniqueIds.length });
      return text(`Left ${uniqueIds.length} message(s) for staff.`);
    },
    { annotations: { readOnlyHint: true, openWorldHint: false } },
  );

  return [
    listEligibleWindows,
    readWindow,
    searchCases,
    readCase,
    linkCase,
    markNoCase,
    leaveMessages,
  ];
}

export function createToolCaller(
  tools: ReturnType<typeof createWhatsAppClassifierTools>,
): (name: string, args: Record<string, unknown>) => Promise<ToolCallResult> {
  return async (name, args) => {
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
}

export function createWhatsAppClassifierServer(options: WhatsAppClassifierToolOptions) {
  return createSdkMcpServer({
    name: ServerName,
    version: "1.0.0",
    tools: createWhatsAppClassifierTools(options),
    alwaysLoad: true,
  });
}

interface BuiltReadWindowPage {
  payload: WhatsAppWindowReadPage;
  serialized: string;
}

interface PendingReadWindowPage {
  payload: Omit<WhatsAppWindowReadPage, "page"> & {
    page: { startIndex: number; endIndex: number; totalMessages: number };
  };
}

const PlaceholderNextCursor = "999999";
const MaxHeaderContacts = 20;
const MaxHeaderTextChars = 200;

function safeSliceEnd(value: string, start: number, end: number): number {
  if (end <= start || end >= value.length) {
    return end;
  }
  const lastCode = value.charCodeAt(end - 1);
  if (lastCode >= 0xd800 && lastCode <= 0xdbff && end - 1 > start) {
    return end - 1;
  }
  return end;
}

function boundedSummaryHeader(
  summary: WhatsAppWindowSummary,
  options: { includeContacts: boolean; targetMessageIds: string[] },
): WhatsAppWindowSummary {
  const contacts = options.includeContacts
    ? summary.confirmedContacts.slice(0, MaxHeaderContacts).map((c) => ({
        ...c,
        name: clip(c.name, MaxHeaderTextChars) ?? "",
      }))
    : [];
  return {
    windowId: summary.windowId,
    chatId: summary.chatId,
    chatName: clip(summary.chatName, MaxHeaderTextChars) ?? "",
    chatIsGroup: summary.chatIsGroup,
    auditCategory: summary.auditCategory,
    confirmedContacts: contacts,
    targetMessageIds: options.targetMessageIds,
    messageCount: summary.messageCount,
    latestTargetUtc: summary.latestTargetUtc,
  };
}

function clipCandidateCase(item: WhatsAppCandidateCase): WhatsAppCandidateCase {
  return {
    ...item,
    claimant: clip(item.claimant, MaxHeaderTextChars),
    claimNumber: clip(item.claimNumber, MaxHeaderTextChars),
    registration: clip(item.registration, MaxHeaderTextChars),
  };
}

function clipWindowMessage(
  msg: WhatsAppWindowDetail["messages"][number],
  bodyLimit = BodyLimit,
  pdfLimit = PdfTextLimit,
): WhatsAppWindowDetail["messages"][number] {
  return {
    ...msg,
    senderName: clip(msg.senderName, MaxHeaderTextChars),
    fileName: clip(msg.fileName, MaxHeaderTextChars),
    body: clip(msg.body, bodyLimit),
    caption: clip(msg.caption, bodyLimit),
    quotedBody: clip(msg.quotedBody, bodyLimit),
    ...(msg.pdfText !== undefined ? { pdfText: clip(msg.pdfText, pdfLimit) } : {}),
  };
}

function probePageSizeBytes(page: PendingReadWindowPage): number {
  const probe: WhatsAppWindowReadPage = {
    ...page.payload,
    page: {
      ...page.payload.page,
      hasMore: true,
      nextCursor: PlaceholderNextCursor,
    },
  };
  return Buffer.byteLength(JSON.stringify(probe), "utf8");
}

function fitOversizedMessageToPage(
  msg: WhatsAppWindowDetail["messages"][number],
  makePage: (fitted: WhatsAppWindowDetail["messages"][number]) => PendingReadWindowPage,
  maxResponseBytes: number,
): PendingReadWindowPage {
  let low = 0;
  let high = PdfTextLimit;
  let best = makePage(clipWindowMessage(msg, 0, 0));

  while (low <= high) {
    const mid = Math.floor((low + high) / 2);
    const candidate = makePage(
      clipWindowMessage(msg, Math.min(BodyLimit, mid), Math.min(PdfTextLimit, mid)),
    );
    if (probePageSizeBytes(candidate) <= maxResponseBytes) {
      best = candidate;
      low = mid + 1;
    } else {
      high = mid - 1;
    }
  }

  return best;
}

function buildReadWindowPages(
  detail: WhatsAppWindowDetail,
  maxResponseBytes: number,
): BuiltReadWindowPage[] {
  const clippedMessages = detail.messages.map((msg) => clipWindowMessage(msg));
  const clippedCases = detail.candidateCases.map(clipCandidateCase);
  const totalMessages = clippedMessages.length;
  const pending: PendingReadWindowPage[] = [];

  const makePage = (input: {
    includeContacts: boolean;
    messages: WhatsAppWindowDetail["messages"];
    candidateCases: WhatsAppCandidateCase[];
    startIndex: number;
    endIndex: number;
  }): PendingReadWindowPage => ({
    payload: {
      summary: boundedSummaryHeader(detail.summary, {
        includeContacts: input.includeContacts,
        targetMessageIds: input.messages.filter((m) => m.isTarget).map((m) => m.messageId),
      }),
      messages: input.messages,
      candidateCases: input.candidateCases,
      page: {
        startIndex: input.startIndex,
        endIndex: input.endIndex,
        totalMessages,
      },
    },
  });

  let caseIdx = 0;
  let msgIdx = 0;
  let contactsIncluded = false;

  // Step 1: Deliver candidateCases as structured records. When all candidateCases fit
  // on page 1 alongside messages, pack them together on page 1; otherwise page
  // candidateCases across structured header pages before message pages.
  if (totalMessages === 0) {
    if (clippedCases.length === 0) {
      pending.push(makePage({ includeContacts: true, messages: [], candidateCases: [], startIndex: 0, endIndex: 0 }));
    } else {
      while (caseIdx < clippedCases.length) {
        const includeContacts = !contactsIncluded;
        let endCase = caseIdx + 1;
        let best = makePage({
          includeContacts,
          messages: [],
          candidateCases: clippedCases.slice(caseIdx, endCase),
          startIndex: 0,
          endIndex: 0,
        });
        for (let next = caseIdx + 2; next <= clippedCases.length; next++) {
          const candidate = makePage({
            includeContacts,
            messages: [],
            candidateCases: clippedCases.slice(caseIdx, next),
            startIndex: 0,
            endIndex: 0,
          });
          if (probePageSizeBytes(candidate) > maxResponseBytes) {
            break;
          }
          best = candidate;
          endCase = next;
        }
        pending.push(best);
        contactsIncluded = true;
        caseIdx = endCase;
      }
    }
  } else {
    // Check whether all candidateCases fit together with message[0] on page 1.
    const firstMsg = clippedMessages[0]!;
    const page1WithAllCases = makePage({
      includeContacts: true,
      messages: [firstMsg],
      candidateCases: clippedCases,
      startIndex: 0,
      endIndex: 1,
    });

    if (probePageSizeBytes(page1WithAllCases) <= maxResponseBytes) {
      let best = page1WithAllCases;
      let bestEnd = 1;
      for (let end = 2; end <= totalMessages; end++) {
        const candidate = makePage({
          includeContacts: true,
          messages: clippedMessages.slice(0, end),
          candidateCases: clippedCases,
          startIndex: 0,
          endIndex: end,
        });
        if (probePageSizeBytes(candidate) > maxResponseBytes) {
          break;
        }
        best = candidate;
        bestEnd = end;
      }
      pending.push(best);
      contactsIncluded = true;
      caseIdx = clippedCases.length;
      msgIdx = bestEnd;
    } else {
      // Page candidateCases as structured records first (if any).
      while (caseIdx < clippedCases.length) {
        const includeContacts = !contactsIncluded;
        let endCase = caseIdx + 1;
        let best = makePage({
          includeContacts,
          messages: [],
          candidateCases: clippedCases.slice(caseIdx, endCase),
          startIndex: 0,
          endIndex: 0,
        });
        for (let next = caseIdx + 2; next <= clippedCases.length; next++) {
          const candidate = makePage({
            includeContacts,
            messages: [],
            candidateCases: clippedCases.slice(caseIdx, next),
            startIndex: 0,
            endIndex: 0,
          });
          if (probePageSizeBytes(candidate) > maxResponseBytes) {
            break;
          }
          best = candidate;
          endCase = next;
        }
        pending.push(best);
        contactsIncluded = true;
        caseIdx = endCase;
      }
    }
  }

  // Step 2: Pack remaining messages as normal structured records under maxResponseBytes.
  // If a single row alone exceeds maxResponseBytes (e.g. heavily escaped / 4-byte UTF-8
  // body/caption/quotedBody/pdfText), clip its text fields with visible "…" ellipsis to fit.
  while (msgIdx < totalMessages) {
    const includeContacts = !contactsIncluded;
    const oneMsg = clippedMessages[msgIdx]!;
    const oneMsgPage = makePage({
      includeContacts,
      messages: [oneMsg],
      candidateCases: [],
      startIndex: msgIdx,
      endIndex: msgIdx + 1,
    });

    if (probePageSizeBytes(oneMsgPage) <= maxResponseBytes) {
      let best = oneMsgPage;
      let bestEnd = msgIdx + 1;
      for (let end = msgIdx + 2; end <= totalMessages; end++) {
        const candidate = makePage({
          includeContacts,
          messages: clippedMessages.slice(msgIdx, end),
          candidateCases: [],
          startIndex: msgIdx,
          endIndex: end,
        });
        if (probePageSizeBytes(candidate) > maxResponseBytes) {
          break;
        }
        best = candidate;
        bestEnd = end;
      }
      pending.push(best);
      contactsIncluded = true;
      msgIdx = bestEnd;
    } else {
      const fittedPage = fitOversizedMessageToPage(
        oneMsg,
        (fitted) => makePage({
          includeContacts,
          messages: [fitted],
          candidateCases: [],
          startIndex: msgIdx,
          endIndex: msgIdx + 1,
        }),
        maxResponseBytes,
      );
      pending.push(fittedPage);
      contactsIncluded = true;
      msgIdx++;
    }
  }

  // Step 3: Finalize hasMore / nextCursor and exact serialized string for every page.
  return pending.map((entry, idx) => {
    const hasMore = idx < pending.length - 1;
    const payload: WhatsAppWindowReadPage = {
      ...entry.payload,
      page: {
        ...entry.payload.page,
        hasMore,
        nextCursor: hasMore ? String(idx + 1) : null,
      },
    };
    return {
      payload,
      serialized: JSON.stringify(payload),
    };
  });
}
