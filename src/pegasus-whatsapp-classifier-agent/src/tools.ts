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

export interface WhatsAppWindowOverflowFragment {
  kind: "metadata" | "message";
  messageId?: string;
  partIndex: number;
  totalParts: number;
  jsonChunk: string;
}

export interface WhatsAppWindowReadPage extends WhatsAppWindowDetail {
  overflowFragment?: WhatsAppWindowOverflowFragment;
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

export interface WhatsAppClassifierToolOptions {
  runId: string;
  pegasus: WhatsAppClassifierPegasus;
  batch: ReadonlyMap<string, WhatsAppWindowSummary>;
  outcomes: RunOutcomes;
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
  return value.length > limit ? `${value.slice(0, limit)}…` : value;
}

/** The tools without the MCP server wrapper, so replay drivers and unit tests can invoke handlers directly. */
export function createWhatsAppClassifierTools(options: WhatsAppClassifierToolOptions) {
  const { runId, pegasus, batch, outcomes, dryRun, log } = options;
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

  function recordObservedVersions(
    windowId: string,
    messages: readonly WhatsAppWindowDetail["messages"][number][],
    reset: boolean,
  ): void {
    let map = reset ? undefined : observedVersionsByWindow.get(windowId);
    if (!map) {
      map = new Map<string, number>();
      observedVersionsByWindow.set(windowId, map);
    }
    for (const msg of messages) {
      if (msg.version !== undefined) {
        const lower = msg.messageId.toLowerCase();
        if (reset || !map.has(lower)) {
          map.set(lower, msg.version);
        }
      }
    }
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
    "Reads one eligible chat window: confirmed contacts, ±5 surrounding messages, photo plate reads, extracted PDF text, and candidate open Cases. Large windows are paged in bounded UTF-8 chunks; when page.hasMore is true, call read_window again with cursor=page.nextCursor until page.hasMore is false. Oversized metadata or single messages are emitted losslessly as overflowFragment jsonChunk parts across consecutive pages. candidateCases is returned on the first page (or metadata fragments).",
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
      }

      const selectedPage = snapshot.pages[pageIndex];
      if (!selectedPage) {
        return text(
          `Invalid read_window cursor '${args.cursor}' for window '${args.windowId}' (totalPages=${snapshot.pages.length}).`,
          true,
        );
      }

      // Record observed versions strictly for the messages shown on this page;
      // continuation pages reuse the page-1 snapshot and never refresh earlier pages' versions.
      recordObservedVersions(args.windowId, selectedPage.observedMessages, !isContinuation);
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
        ...(selectedPage.payload.overflowFragment
          ? {
              overflowKind: selectedPage.payload.overflowFragment.kind,
              overflowPart: `${selectedPage.payload.overflowFragment.partIndex + 1}/${selectedPage.payload.overflowFragment.totalParts}`,
            }
          : {}),
        responseBytes: Buffer.byteLength(selectedPage.serialized, "utf8"),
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
    "Read-only. Reads one Pegasus Case's reference, registration, claimant, claim number, Principal, stage, and archive flag.",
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

      const messageCheck = checkWindowWriteMessages(fresh, uniqueIds);
      if (!messageCheck.ok) {
        const abstain = messageCheck.code === "cancellation_wording";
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
        const abstain = caseCheck.code === "archived_case" || caseCheck.code === "ineligible_case_destination";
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

      const messageCheck = checkWindowWriteMessages(fresh, uniqueIds);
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
  observedMessages: WhatsAppWindowDetail["messages"];
}

interface PendingReadWindowPage {
  payload: Omit<WhatsAppWindowReadPage, "page"> & {
    page: { startIndex: number; endIndex: number; totalMessages: number };
  };
  observedMessages: WhatsAppWindowDetail["messages"];
}

const PlaceholderNextCursor = "999999";

function minimalSummaryHeader(summary: WhatsAppWindowSummary): WhatsAppWindowSummary {
  return {
    windowId: summary.windowId,
    chatId: summary.chatId,
    chatName: clip(summary.chatName, 200) ?? "",
    chatIsGroup: summary.chatIsGroup,
    auditCategory: summary.auditCategory,
    confirmedContacts: [],
    targetMessageIds: [],
    messageCount: summary.messageCount,
    latestTargetUtc: summary.latestTargetUtc,
  };
}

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

function buildOverflowFragmentPages(
  detail: WhatsAppWindowDetail,
  totalMessages: number,
  maxResponseBytes: number,
  input: {
    kind: "metadata" | "message";
    fullJson: string;
    startIndex: number;
    endIndex: number;
    message?: WhatsAppWindowDetail["messages"][number];
  },
): PendingReadWindowPage[] {
  const header = minimalSummaryHeader(detail.summary);
  const chunks: string[] = [];
  let pos = 0;

  while (pos < input.fullJson.length) {
    let minEnd = pos + 1;
    if (
      pos + 1 < input.fullJson.length
      && input.fullJson.charCodeAt(pos) >= 0xd800
      && input.fullJson.charCodeAt(pos) <= 0xdbff
    ) {
      minEnd = pos + 2;
    }
    let low = minEnd;
    let high = input.fullJson.length;
    let bestEnd = minEnd;

    while (low <= high) {
      const rawMid = Math.floor((low + high) / 2);
      const mid = safeSliceEnd(input.fullJson, pos, rawMid);
      const chunk = input.fullJson.slice(pos, mid);
      const probePage: PendingReadWindowPage = {
        payload: {
          summary: header,
          messages: [],
          candidateCases: [],
          overflowFragment: {
            kind: input.kind,
            ...(input.message ? { messageId: input.message.messageId } : {}),
            partIndex: 9999,
            totalParts: 9999,
            jsonChunk: chunk,
          },
          page: {
            startIndex: input.startIndex,
            endIndex: input.endIndex,
            totalMessages,
          },
        },
        observedMessages: [],
      };
      if (probePageSizeBytes(probePage) <= maxResponseBytes) {
        bestEnd = mid;
        low = rawMid + 1;
      } else {
        high = rawMid - 1;
      }
    }

    chunks.push(input.fullJson.slice(pos, bestEnd));
    pos = bestEnd;
  }

  return chunks.map((jsonChunk, partIndex) => ({
    payload: {
      summary: header,
      messages: [],
      candidateCases: [],
      overflowFragment: {
        kind: input.kind,
        ...(input.message ? { messageId: input.message.messageId } : {}),
        partIndex,
        totalParts: chunks.length,
        jsonChunk,
      },
      page: {
        startIndex: input.startIndex,
        endIndex: input.endIndex,
        totalMessages,
      },
    },
    observedMessages: partIndex === 0 && input.message ? [input.message] : [],
  }));
}

function buildReadWindowPages(
  detail: WhatsAppWindowDetail,
  maxResponseBytes: number,
): BuiltReadWindowPage[] {
  const clippedMessages = detail.messages.map((msg) => ({
    ...msg,
    body: clip(msg.body, BodyLimit),
    caption: clip(msg.caption, BodyLimit),
    quotedBody: clip(msg.quotedBody, BodyLimit),
    ...(msg.pdfText !== undefined ? { pdfText: clip(msg.pdfText, PdfTextLimit) } : {}),
  }));
  const totalMessages = clippedMessages.length;
  const pending: PendingReadWindowPage[] = [];

  const makeFirstPage = (endExclusive: number): PendingReadWindowPage => ({
    payload: {
      summary: detail.summary,
      messages: clippedMessages.slice(0, endExclusive),
      candidateCases: detail.candidateCases,
      page: {
        startIndex: 0,
        endIndex: endExclusive,
        totalMessages,
      },
    },
    observedMessages: clippedMessages.slice(0, endExclusive),
  });

  const makeContinuationPage = (startIndex: number, endExclusive: number): PendingReadWindowPage => {
    const slice = clippedMessages.slice(startIndex, endExclusive);
    const pageTargetIds = slice.filter((m) => m.isTarget).map((m) => m.messageId);
    return {
      payload: {
        summary: {
          ...minimalSummaryHeader(detail.summary),
          targetMessageIds: pageTargetIds,
        },
        messages: slice,
        candidateCases: [],
        page: {
          startIndex,
          endIndex: endExclusive,
          totalMessages,
        },
      },
      observedMessages: slice,
    };
  };

  let cursorIdx = 0;

  // Step 1: First page / metadata. Guarantee the metadata page is <= maxResponseBytes,
  // emitting lossless metadata JSON fragments if summary + candidateCases alone overflow.
  if (totalMessages === 0) {
    const emptyPage = makeFirstPage(0);
    if (probePageSizeBytes(emptyPage) <= maxResponseBytes) {
      pending.push(emptyPage);
    } else {
      pending.push(
        ...buildOverflowFragmentPages(detail, 0, maxResponseBytes, {
          kind: "metadata",
          fullJson: JSON.stringify({ summary: detail.summary, candidateCases: detail.candidateCases }),
          startIndex: 0,
          endIndex: 0,
        }),
      );
    }
  } else {
    const firstWithOne = makeFirstPage(1);
    if (probePageSizeBytes(firstWithOne) <= maxResponseBytes) {
      let best = firstWithOne;
      let bestEnd = 1;
      for (let end = 2; end <= totalMessages; end++) {
        const candidate = makeFirstPage(end);
        if (probePageSizeBytes(candidate) > maxResponseBytes) {
          break;
        }
        best = candidate;
        bestEnd = end;
      }
      pending.push(best);
      cursorIdx = bestEnd;
    } else {
      const metadataOnly = makeFirstPage(0);
      if (probePageSizeBytes(metadataOnly) <= maxResponseBytes) {
        pending.push(metadataOnly);
      } else {
        pending.push(
          ...buildOverflowFragmentPages(detail, totalMessages, maxResponseBytes, {
            kind: "metadata",
            fullJson: JSON.stringify({ summary: detail.summary, candidateCases: detail.candidateCases }),
            startIndex: 0,
            endIndex: 0,
          }),
        );
      }
      cursorIdx = 0;
    }
  }

  // Step 2: Remaining messages. Pack greedily under maxResponseBytes; if a single message
  // exceeds maxResponseBytes on its own (e.g. heavily escaped body/caption/quoted/PDF),
  // emit lossless message JSON fragments.
  while (cursorIdx < totalMessages) {
    const oneMsgPage = makeContinuationPage(cursorIdx, cursorIdx + 1);
    if (probePageSizeBytes(oneMsgPage) <= maxResponseBytes) {
      let best = oneMsgPage;
      let bestEnd = cursorIdx + 1;
      for (let end = cursorIdx + 2; end <= totalMessages; end++) {
        const candidate = makeContinuationPage(cursorIdx, end);
        if (probePageSizeBytes(candidate) > maxResponseBytes) {
          break;
        }
        best = candidate;
        bestEnd = end;
      }
      pending.push(best);
      cursorIdx = bestEnd;
    } else {
      const oversizedMsg = clippedMessages[cursorIdx]!;
      pending.push(
        ...buildOverflowFragmentPages(detail, totalMessages, maxResponseBytes, {
          kind: "message",
          fullJson: JSON.stringify(oversizedMsg),
          startIndex: cursorIdx,
          endIndex: cursorIdx + 1,
          message: oversizedMsg,
        }),
      );
      cursorIdx++;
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
      observedMessages: entry.observedMessages,
    };
  });
}
