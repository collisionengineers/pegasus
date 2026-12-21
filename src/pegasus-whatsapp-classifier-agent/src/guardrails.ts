// Deterministic hard guardrails shared by offline replay (PR 03) and the
// test-instance classifier runtime (PR 06).
//
// Enforced rules:
// - Never touch Private or CE internal chats.
// - Never overwrite a staff or rule decision (existing link, staff-ended link,
//   or non-Undecided triage disposition), and never act on revoked messages.
// - Always abstain when cancellation wording is present in target messages or
//   their surrounding window context.
// - Never link to an unknown or archived Case, and never pass link follow-ons.
// - Generate bounded, deterministic mcp: operation keys (<= 60 chars).

import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import type {
  WhatsAppCandidateCase,
  WhatsAppTriageDecision,
  WhatsAppWindowDetail,
  WhatsAppWindowMessage,
} from "./contract.js";

export const MaximumWriteBatchMessages = 100;
export const MaximumOperationKeyLength = 60;
export const MaximumReasonLength = 1000;

export const ExcludedAuditCategories: ReadonlySet<string> = new Set([
  "private",
  "ce internal",
]);

/**
 * Non-content WhatsApp system message types and album containers excluded from
 * classifier eligibility (Lead Q3 ruling).
 */
export const IneligibleMessageTypes: ReadonlySet<string> = new Set(
  JSON.parse(readFileSync(new URL("./non-content-types.json", import.meta.url), "utf8")) as string[],
);

export type GuardrailRefusalCode =
  | "outside_batch"
  | "excluded_chat_category"
  | "ineligible_message_type"
  | "revoked_message"
  | "already_linked"
  | "staff_unlinked"
  | "already_marked"
  | "stale_version"
  | "cancellation_wording"
  | "vehicle_bearing_no_case"
  | "vehicle_bearing_post_cutover"
  | "picture_left_to_grouping"
  | "unknown_case"
  | "archived_case"
  | "ineligible_case_destination"
  | "invalid_decision"
  | "empty_messages"
  | "too_many_messages"
  | "follow_on_forbidden";

/** Pegasus production cutover (AGENTS.md): 2 November 2026 UTC. */
export const PegasusCutoverUtc = "2026-11-02T00:00:00Z";

export interface GuardrailFailure {
  ok: false;
  code: GuardrailRefusalCode;
  message: string;
  messageIds?: string[];
  matchedPhrase?: string;
}

export interface GuardrailPass {
  ok: true;
}

export type GuardrailResult = GuardrailPass | GuardrailFailure;

export interface CancellationMatch {
  matched: boolean;
  matchedMessageIds: string[];
  matchedPhrase: string | null;
}

const CancellationPatterns: readonly RegExp[] = [
  /\bcancel(?:l?ed|l?ing|lation|s)?\b/i,
  /\bwithdraw(?:n|ing|al)?\b/i,
  /\bdo\s+not\s+proceed\b/i,
  /\bdon['’]?t\s+proceed\b/i,
  /\bno\s+longer\s+(?:wants?\s+to\s+proceed|required|needed|going\s+ahead)\b/i,
  /\bnot\s+going\s+ahead\b/i,
  /\bstand\s+down\b/i,
  /\babort(?:ed|ing)?\b/i,
  /\bclose\s+(?:the\s+|this\s+)?(?:file|case|claim|instruction)\b/i,
];

/** Dated UK registration pattern used to detect vehicle-bearing PDF text when registrations[] is empty. */
const DatedUkVrmPattern = /\b(?:[A-Z]{2}\d{2}\s?[A-Z]{3}|[A-Z]\d{1,3}\s?[A-Z]{3}|[A-Z]{3}\s?\d{1,3}[A-Z])\b/i;

export function isExcludedAuditCategory(auditCategory: string | null | undefined): boolean {
  if (!auditCategory) {
    return false;
  }
  return ExcludedAuditCategories.has(auditCategory.trim().toLowerCase());
}

export function isIneligibleMessageType(messageType: string | null | undefined): boolean {
  if (!messageType) {
    return true;
  }
  return IneligibleMessageTypes.has(messageType.trim().toLowerCase());
}

/** Whether a message is a picture (messageType 'image' or an image/* media type, excluding stickers). */
export function isPictureMessage(
  message: Pick<WhatsAppWindowMessage, "messageType" | "mimeType">,
): boolean {
  const type = message.messageType.trim().toLowerCase();
  if (type === "sticker") {
    return false;
  }
  if (type === "image") {
    return true;
  }
  const mime = message.mimeType?.trim().toLowerCase() ?? "";
  return mime.startsWith("image/");
}

/** Whether one message is eligible for classifier action based strictly on live Pegasus facts. */
export function checkMessageEligibility(
  auditCategory: string | null | undefined,
  message: WhatsAppWindowMessage,
): GuardrailResult {
  if (isExcludedAuditCategory(auditCategory)) {
    return {
      ok: false,
      code: "excluded_chat_category",
      message: `Chat audit category '${auditCategory ?? ""}' is excluded from classifier writes.`,
      messageIds: [message.messageId],
    };
  }
  if (message.revoked) {
    return {
      ok: false,
      code: "revoked_message",
      message: `Message ${message.messageId} is revoked.`,
      messageIds: [message.messageId],
    };
  }
  if (isIneligibleMessageType(message.messageType)) {
    return {
      ok: false,
      code: "ineligible_message_type",
      message: `Message ${message.messageId} has non-content type '${message.messageType}' and is excluded from classifier writes.`,
      messageIds: [message.messageId],
    };
  }
  if (message.linkedCaseIds.length > 0) {
    return {
      ok: false,
      code: "already_linked",
      message: `Message ${message.messageId} is already linked to a Case; never overwrite an existing link.`,
      messageIds: [message.messageId],
    };
  }
  if (message.endedCaseIds.length > 0) {
    return {
      ok: false,
      code: "staff_unlinked",
      message: `Message ${message.messageId} was unlinked by staff; never re-link or override a staff decision.`,
      messageIds: [message.messageId],
    };
  }
  if (message.triageDisposition !== "Undecided") {
    return {
      ok: false,
      code: "already_marked",
      message: `Message ${message.messageId} is already marked '${message.triageDisposition}'; never overwrite an existing decision.`,
      messageIds: [message.messageId],
    };
  }
  return { ok: true };
}

/**
 * Detects cancellation wording across ALL agent-visible textual fields on
 * non-revoked messages in a window: body, caption, quotedBody, pdfText, and
 * fileName. Per brief, the classifier must never act on cancellation wording.
 */
export function detectCancellationWording(
  messages: readonly Pick<
    WhatsAppWindowMessage,
    "messageId" | "body" | "caption" | "quotedBody" | "pdfText" | "fileName" | "revoked"
  >[],
): CancellationMatch {
  const matchedMessageIds: string[] = [];
  let matchedPhrase: string | null = null;

  for (const message of messages) {
    if (message.revoked) {
      continue;
    }
    const fields = [message.body, message.caption, message.quotedBody, message.pdfText, message.fileName];
    let hitForMessage = false;
    for (const field of fields) {
      if (!field) {
        continue;
      }
      // Treat underscores as word separators so snake_case filenames such as
      // "Cancellation_Letter.pdf" or "do_not_proceed.pdf" match word boundaries.
      const normalized = field.replaceAll("_", " ");
      for (const pattern of CancellationPatterns) {
        const match = pattern.exec(normalized);
        if (match !== null) {
          if (matchedPhrase === null) {
            matchedPhrase = match[0];
          }
          hitForMessage = true;
          break;
        }
      }
      if (hitForMessage) {
        break;
      }
    }
    if (hitForMessage) {
      matchedMessageIds.push(message.messageId);
    }
  }

  return {
    matched: matchedMessageIds.length > 0,
    matchedMessageIds,
    matchedPhrase,
  };
}

/** Non-terminal Pegasus CaseLifecycleState values eligible for classifier linking (CS1/CS2). */
export const LinkableCaseLifecycleStates: ReadonlySet<string> = new Set([
  "notready",
  "held",
  "review",
  "reportpreparation",
  "reportsent",
]);

export function isLinkableCaseState(state: string | null | undefined): boolean {
  if (!state) {
    return false;
  }
  return LinkableCaseLifecycleStates.has(state.trim().toLowerCase());
}

/**
 * Shared usable-plate predicate (MR1): only Suggested, non-Dismissed OCR
 * readings with a non-empty registration are usable for Case search and
 * vehicle-bearing classification.
 */
export function isUsablePlateRead(
  read: Pick<NonNullable<WhatsAppWindowMessage["plateReads"]>[number], "registration" | "outcome" | "disposition">,
): boolean {
  return read.outcome.trim().toLowerCase() === "suggested"
    && read.disposition.trim().toLowerCase() !== "dismissed"
    && read.registration !== null
    && read.registration.trim().length > 0;
}

/** Whether a message carries vehicle registration evidence (text, quote, usable plate reads, or PDF text). */
export function isVehicleBearingMessage(
  message: Pick<
    WhatsAppWindowMessage,
    "registrations" | "quotedRegistrations" | "photoPlateRead" | "plateReads" | "pdfText"
  >,
): boolean {
  if (message.registrations.length > 0 || message.quotedRegistrations.length > 0) {
    return true;
  }
  if ((message.photoPlateRead?.registrations.length ?? 0) > 0) {
    return true;
  }
  if (message.plateReads?.some((p) => isUsablePlateRead(p))) {
    return true;
  }
  if (message.pdfText && DatedUkVrmPattern.test(message.pdfText)) {
    return true;
  }
  return false;
}

/**
 * Shared mark_no_case guardrail (Lead Q1 ruling):
 * - A vehicle-bearing message is never social chatter (refuse NoCaseNeeded).
 * - A post-cutover (>= 2026-11-02T00:00:00Z) vehicle-bearing message with no
 *   known Case in Pegasus must be left for staff rather than marked PrePegasusCase.
 */
export function checkMarkNoCasePolicy(
  messages: readonly Pick<
    WhatsAppWindowMessage,
    "messageId" | "timestampUtc" | "registrations" | "quotedRegistrations" | "photoPlateRead" | "plateReads" | "pdfText"
  >[],
  decision: WhatsAppTriageDecision,
): GuardrailResult {
  const cutoverMs = Date.parse(PegasusCutoverUtc);
  for (const message of messages) {
    if (!isVehicleBearingMessage(message)) {
      continue;
    }
    if (decision === "NoCaseNeeded") {
      return {
        ok: false,
        code: "vehicle_bearing_no_case",
        message: `Message ${message.messageId} carries a vehicle registration and must not be marked NoCaseNeeded; leave for staff.`,
        messageIds: [message.messageId],
      };
    }
    const msgMs = Date.parse(message.timestampUtc);
    if (!Number.isNaN(msgMs) && msgMs >= cutoverMs) {
      return {
        ok: false,
        code: "vehicle_bearing_post_cutover",
        message: `Message ${message.messageId} is post-cutover and carries a vehicle registration; leave for staff rather than marking PrePegasusCase.`,
        messageIds: [message.messageId],
      };
    }
  }
  return { ok: true };
}

export function normalizeUniqueMessageIds(messageIds: readonly string[]): string[] {
  const seen = new Set<string>();
  const unique: string[] = [];
  for (const raw of messageIds) {
    const trimmed = raw.trim();
    if (trimmed.length === 0) {
      continue;
    }
    const key = trimmed.toLowerCase();
    if (!seen.has(key)) {
      seen.add(key);
      unique.push(trimmed);
    }
  }
  return unique;
}

export function checkWindowWriteMessages(
  window: WhatsAppWindowDetail,
  requestedIds: readonly string[],
  action: "link_case" | "mark_no_case" = "link_case",
): GuardrailResult {
  const ids = normalizeUniqueMessageIds(requestedIds);
  if (ids.length === 0) {
    return {
      ok: false,
      code: "empty_messages",
      message: "At least one messageId is required.",
    };
  }
  if (ids.length > MaximumWriteBatchMessages) {
    return {
      ok: false,
      code: "too_many_messages",
      message: `At most ${MaximumWriteBatchMessages} messages may be written in one call.`,
    };
  }
  if (isExcludedAuditCategory(window.summary.auditCategory)) {
    return {
      ok: false,
      code: "excluded_chat_category",
      message: `Chat audit category '${window.summary.auditCategory ?? ""}' is excluded from classifier writes.`,
      messageIds: ids,
    };
  }

  const targetSet = new Set(window.summary.targetMessageIds.map((id) => id.toLowerCase()));
  const byId = new Map(window.messages.map((item) => [item.messageId.toLowerCase(), item]));

  for (const id of ids) {
    const lower = id.toLowerCase();
    const message = byId.get(lower);
    if (!message) {
      return {
        ok: false,
        code: "outside_batch",
        message: `Message ${id} was not found in window ${window.summary.windowId}.`,
        messageIds: [id],
      };
    }
    const eligibility = checkMessageEligibility(window.summary.auditCategory, message);
    if (!eligibility.ok) {
      return eligibility;
    }
    if (!targetSet.has(lower)) {
      return {
        ok: false,
        code: "outside_batch",
        message: `Message ${id} is not an eligible target in window ${window.summary.windowId}.`,
        messageIds: [id],
      };
    }
  }

  const cancellation = detectCancellationWording(window.messages);
  if (cancellation.matched) {
    return {
      ok: false,
      code: "cancellation_wording",
      message: `Window ${window.summary.windowId} contains cancellation wording ('${cancellation.matchedPhrase ?? "cancel"}'); classifier must abstain for staff.`,
      messageIds: ids,
      ...(cancellation.matchedPhrase !== null ? { matchedPhrase: cancellation.matchedPhrase } : {}),
    };
  }

  if (action === "link_case") {
    for (const id of ids) {
      const message = byId.get(id.toLowerCase());
      if (message && isPictureMessage(message)) {
        return {
          ok: false,
          code: "picture_left_to_grouping",
          message: `Message ${message.messageId} is a picture and must not be linked with link_case; leave for Pegasus grouping or staff.`,
          messageIds: [message.messageId],
        };
      }
    }
  }

  return { ok: true };
}

export function checkLinkCaseDestination(
  caseId: string,
  allowedCases: ReadonlyMap<string, WhatsAppCandidateCase>,
): GuardrailResult {
  const found = allowedCases.get(caseId.trim().toLowerCase());
  if (!found) {
    return {
      ok: false,
      code: "unknown_case",
      message: `Case ${caseId} was not returned as a candidate or search result for this window.`,
    };
  }
  if (found.archived) {
    return {
      ok: false,
      code: "archived_case",
      message: `Case ${found.caseReference} (${found.caseId}) is archived and cannot accept classifier links; abstain for staff.`,
    };
  }
  if (found.isTriage || found.caseType?.trim().toLowerCase() === "triage") {
    return {
      ok: false,
      code: "ineligible_case_destination",
      message: `Case ${found.caseReference} (${found.caseId}) is a Triage Case; classifier must abstain for staff.`,
    };
  }
  if (!isLinkableCaseState(found.state)) {
    return {
      ok: false,
      code: "ineligible_case_destination",
      message: `Case ${found.caseReference} (${found.caseId}) is in non-linkable state '${found.state}'; classifier links only to non-terminal, non-Triage, non-archived Cases.`,
    };
  }
  return { ok: true };
}

export function checkMarkDecision(decision: string): decision is WhatsAppTriageDecision {
  return decision === "NoCaseNeeded" || decision === "PrePegasusCase";
}

/**
 * Deterministic caller idempotency key prefixed with 'mcp:' and bounded to <= 60 chars,
 * matching Pegasus.Core.WhatsApp.LinkWhatsAppMessagesToCase.MaximumOperationKeyLength.
 */
export function buildOperationKey(
  kind: "link" | "mark",
  runId: string,
  windowId: string,
  messageIds: readonly string[],
  target: string,
): string {
  const normalizedIds = [...normalizeUniqueMessageIds(messageIds)]
    .map((id) => id.toLowerCase())
    .sort();
  const payload = JSON.stringify({ kind, runId, windowId, messageIds: normalizedIds, target: target.toLowerCase() });
  const digest = createHash("sha256").update(payload).digest("hex").slice(0, 32);
  return `mcp:wa-${kind}:${digest}`;
}

export function normalizeReason(reason: string): string {
  const trimmed = reason.trim();
  const prefixed = trimmed.startsWith("WhatsApp classifier:")
    ? trimmed
    : `WhatsApp classifier: ${trimmed}`;
  return prefixed.length > MaximumReasonLength
    ? prefixed.slice(0, MaximumReasonLength)
    : prefixed;
}
