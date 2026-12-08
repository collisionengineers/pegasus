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
const SearchLimit = 10;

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
      if (msg.version !== undefined) {
        map.set(msg.messageId.toLowerCase(), msg.version);
      }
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
    "Reads one eligible chat window: confirmed contacts, ±5 surrounding messages, photo plate reads, extracted PDF text, and candidate open Cases.",
    {
      windowId: z.string().min(1).describe("windowId from list_eligible_windows"),
    },
    async (args) => {
      if (!batch.has(args.windowId)) {
        return text(`Window '${args.windowId}' is not in this run's eligible batch.`, true);
      }
      const detail = await pegasus.getWindow(args.windowId);
      if (!detail) {
        return text(`Window '${args.windowId}' is no longer available.`, true);
      }
      registerCases(args.windowId, detail.candidateCases);
      recordObservedVersions(args.windowId, detail);
      log("read_window", {
        windowId: args.windowId,
        targets: detail.summary.targetMessageIds.length,
        messages: detail.messages.length,
        candidateCases: detail.candidateCases.length,
      });
      return text(projectWindowForTool(detail));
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

      const fresh = await pegasus.getWindow(args.windowId);
      if (!fresh) {
        recordRefusal(args.windowId, uniqueIds, "link_case", "outside_batch", `Window '${args.windowId}' is no longer available.`, false);
        return text(`Window '${args.windowId}' is no longer available.`, true);
      }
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
        recordRefusal(args.windowId, uniqueIds, "link_case", caseCheck.code, caseCheck.message, false);
        log("link_case refused", { windowId: args.windowId, code: caseCheck.code, caseId: args.caseId });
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
        try {
          result = await pegasus.linkCase(linkPayload);
        } catch (firstError) {
          if (!isLostResponseError(firstError)) {
            throw firstError;
          }
          log("link_case lost_response_retry", { windowId: args.windowId, operationKey: opKey, error: messageOf(firstError) });
          result = await pegasus.linkCase(linkPayload);
        }
        for (const id of [...result.linkedMessageIds, ...result.alreadyLinkedMessageIds]) {
          outcomes.verdicts.add(id);
          outcomes.written.add(id);
          outcomes.failed.delete(id);
          outcomes.acts.set(id, {
            action: "linked",
            caseId: result.caseId,
            caseReference: result.caseReference,
            reason,
            at,
          });
          outcomes.decisions.set(id, {
            action: "link_case",
            caseId: result.caseId,
            caseReference: result.caseReference,
            reason,
          });
        }
        if (result.refusedMessageIds.length > 0) {
          recordRefusal(
            args.windowId,
            result.refusedMessageIds,
            "link_case",
            "pegasus_refused",
            `Pegasus refused linking ${result.refusedMessageIds.length} message(s) to ${result.caseReference}.`,
            false,
          );
          return text(
            `Linked ${result.linkedMessageIds.length} message(s) to ${result.caseReference}; Pegasus refused ${result.refusedMessageIds.length} message(s).`,
            true,
          );
        }
        log("link_case", { windowId: args.windowId, caseReference: result.caseReference, count: result.linkedMessageIds.length, replayed: result.replayed });
        return text(`Linked ${result.linkedMessageIds.length} message(s) to ${result.caseReference}.`);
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

      const fresh = await pegasus.getWindow(args.windowId);
      if (!fresh) {
        recordRefusal(args.windowId, uniqueIds, "mark_no_case", "outside_batch", `Window '${args.windowId}' is no longer available.`, false);
        return text(`Window '${args.windowId}' is no longer available.`, true);
      }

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
        try {
          result = await pegasus.markNoCase(markPayload);
        } catch (firstError) {
          if (!isLostResponseError(firstError)) {
            throw firstError;
          }
          log("mark_no_case lost_response_retry", { windowId: args.windowId, operationKey: opKey, error: messageOf(firstError) });
          result = await pegasus.markNoCase(markPayload);
        }
        const refused: string[] = [];
        for (const item of result.items) {
          if (item.outcome === "Marked" || (result.replayed && item.outcome === "AlreadyMarked")) {
            outcomes.verdicts.add(item.messageId);
            outcomes.written.add(item.messageId);
            outcomes.failed.delete(item.messageId);
            outcomes.acts.set(item.messageId, { action: "marked", category: args.decision, reason, at });
            outcomes.decisions.set(item.messageId, { action: "mark_no_case", decision: args.decision, reason });
          } else {
            refused.push(item.messageId);
          }
        }
        if (refused.length > 0) {
          recordRefusal(
            args.windowId,
            refused,
            "mark_no_case",
            "pegasus_refused",
            `Pegasus did not mark ${refused.length} message(s) as ${args.decision}.`,
            false,
          );
          return text(
            `Marked ${result.markedCount} message(s) as ${args.decision}; ${refused.length} message(s) were not marked.`,
            true,
          );
        }
        log("mark_no_case", { windowId: args.windowId, decision: args.decision, count: result.markedCount, replayed: result.replayed });
        return text(`Marked ${result.markedCount} message(s) as ${args.decision}.`);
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

export function createWhatsAppClassifierServer(options: WhatsAppClassifierToolOptions) {
  return createSdkMcpServer({
    name: ServerName,
    version: "1.0.0",
    tools: createWhatsAppClassifierTools(options),
    alwaysLoad: true,
  });
}

function projectWindowForTool(detail: WhatsAppWindowDetail): WhatsAppWindowDetail {
  return {
    summary: detail.summary,
    messages: detail.messages.map((msg) => ({
      ...msg,
      body: clip(msg.body, BodyLimit),
      caption: clip(msg.caption, BodyLimit),
      quotedBody: clip(msg.quotedBody, BodyLimit),
      ...(msg.pdfText !== undefined ? { pdfText: clip(msg.pdfText, PdfTextLimit) } : {}),
    })),
    candidateCases: detail.candidateCases,
  };
}
