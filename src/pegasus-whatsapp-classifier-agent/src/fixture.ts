// Anonymised offline replay fixture schema and blind in-memory Pegasus double.
//
// Blindness invariant: FixtureWhatsAppPegasus NEVER exposes adjudication,
// expected decisions, planner proposals, exclusion reasons, or diagnostic
// labels through any WhatsAppClassifierPegasus read method. Eligibility in
// listEligibleWindows is computed strictly from live Pegasus message/chat
// fields (auditCategory, revoked, linkedCaseIds, endedCaseIds,
// triageDisposition), identical to PR 04's live MCP contract.

import { randomUUID } from "node:crypto";
import type {
  RunRecord,
  RunRecorded,
  WhatsAppCandidateCase,
  WhatsAppClassifierPegasus,
  WhatsAppConfirmedContact,
  WhatsAppEligibleWindowPage,
  WhatsAppLinkCaseArgs,
  WhatsAppLinkCaseResult,
  WhatsAppMarkNoCaseArgs,
  WhatsAppMarkNoCaseResult,
  WhatsAppMarkedItem,
  WhatsAppTriageDecision,
  WhatsAppWindowDetail,
  WhatsAppWindowMessage,
  WhatsAppWindowSummary,
} from "./contract.js";
import {
  checkMarkDecision,
  checkMessageEligibility,
  detectCancellationWording,
  isExcludedAuditCategory,
  MaximumWriteBatchMessages,
  normalizeUniqueMessageIds,
} from "./guardrails.js";

export type AbstainReasonKind =
  | "ambiguous"
  | "cancellation_wording"
  | "insufficient_evidence"
  | "out_of_scope";

export type ExpectedOutcome =
  | { action: "link_case"; caseId: string; caseReference: string }
  | { action: "mark_no_case"; decision: WhatsAppTriageDecision }
  | { action: "abstain"; reasonKind: AbstainReasonKind };

export type ExclusionReason =
  | "private_chat"
  | "ce_internal"
  | "already_linked"
  | "staff_unlinked"
  | "staff_marked"
  | "revoked";

/**
 * Adjudication provenance is explicit so planner proposals are NEVER mixed
 * into staff/operator truth denominators, and unadjudicated windows stay blind
 * and separate.
 */
export type FixtureAdjudication =
  | {
      status: "staff_adjudicated";
      adjudicatedBy: string;
      adjudicatedAtUtc?: string;
      note?: string;
      expected: Record<string, ExpectedOutcome>;
    }
  | {
      status: "proposed";
      proposedBy: string;
      note?: string;
      expected: Record<string, ExpectedOutcome>;
    }
  | {
      status: "unadjudicated";
      note?: string;
    }
  | {
      status: "excluded";
      exclusionReason: ExclusionReason;
      note?: string;
    };

export interface FixtureWindow {
  windowId: string;
  chatId: string;
  chatName: string;
  chatIsGroup: boolean;
  auditCategory: string | null;
  confirmedContacts: WhatsAppConfirmedContact[];
  targetMessageIds: string[];
  messages: WhatsAppWindowMessage[];
  candidateCases: WhatsAppCandidateCase[];
  adjudication: FixtureAdjudication;
}

export interface FixtureSource {
  exportedAtUtc: string;
  environment: string;
  anonymised: boolean;
  note?: string;
}

export interface ReplayFixture {
  schemaVersion: 1;
  source: FixtureSource;
  cases: WhatsAppCandidateCase[];
  windows: FixtureWindow[];
}

export interface FixtureWrite {
  kind: "link_case" | "mark_no_case";
  windowId: string | null;
  messageIds: string[];
  caseId?: string;
  caseReference?: string;
  decision?: WhatsAppTriageDecision;
  reason: string;
  operationKey: string;
  dryRun: boolean;
}

export interface FixtureRefusal {
  kind: "link_case" | "mark_no_case";
  windowId: string | null;
  messageIds: string[];
  code: string;
  message: string;
  operationKey: string;
}

export function parseReplayFixture(raw: unknown): ReplayFixture {
  if (typeof raw !== "object" || raw === null) {
    throw new Error("Fixture must be a JSON object.");
  }
  const obj = raw as Record<string, unknown>;
  if (obj.schemaVersion !== 1) {
    throw new Error(`Unsupported fixture schemaVersion: ${String(obj.schemaVersion)} (expected 1).`);
  }
  if (typeof obj.source !== "object" || obj.source === null) {
    throw new Error("Fixture is missing 'source'.");
  }
  const source = obj.source as Record<string, unknown>;
  if (typeof source.exportedAtUtc !== "string" || typeof source.environment !== "string" || typeof source.anonymised !== "boolean") {
    throw new Error("Fixture 'source' must include exportedAtUtc, environment, and anonymised.");
  }
  if (!Array.isArray(obj.cases)) {
    throw new Error("Fixture is missing 'cases' array.");
  }
  if (!Array.isArray(obj.windows)) {
    throw new Error("Fixture is missing 'windows' array.");
  }

  const seenWindowIds = new Set<string>();
  for (const item of obj.windows) {
    if (typeof item !== "object" || item === null) {
      throw new Error("Every fixture window must be an object.");
    }
    const win = item as Record<string, unknown>;
    if (typeof win.windowId !== "string" || win.windowId.trim().length === 0) {
      throw new Error("Every fixture window must have a non-empty windowId.");
    }
    if (seenWindowIds.has(win.windowId)) {
      throw new Error(`Duplicate windowId in fixture: ${win.windowId}.`);
    }
    seenWindowIds.add(win.windowId);
    if (!Array.isArray(win.targetMessageIds) || !Array.isArray(win.messages) || !Array.isArray(win.candidateCases)) {
      throw new Error(`Window ${win.windowId} must include targetMessageIds, messages, and candidateCases arrays.`);
    }
    if (typeof win.adjudication !== "object" || win.adjudication === null) {
      throw new Error(`Window ${win.windowId} is missing 'adjudication'.`);
    }
    const adj = win.adjudication as Record<string, unknown>;
    if (
      adj.status !== "staff_adjudicated"
      && adj.status !== "proposed"
      && adj.status !== "unadjudicated"
      && adj.status !== "excluded"
    ) {
      throw new Error(`Window ${win.windowId} has invalid adjudication.status '${String(adj.status)}'.`);
    }
    if (adj.status === "staff_adjudicated" || adj.status === "proposed") {
      if (typeof adj.expected !== "object" || adj.expected === null) {
        throw new Error(`Window ${win.windowId} with status '${adj.status}' must provide an 'expected' map.`);
      }
    }
    if (adj.status === "excluded" && typeof adj.exclusionReason !== "string") {
      throw new Error(`Excluded window ${win.windowId} must provide 'exclusionReason'.`);
    }
  }

  return raw as ReplayFixture;
}

interface StoredWindow {
  windowId: string;
  chatId: string;
  chatName: string;
  chatIsGroup: boolean;
  auditCategory: string | null;
  confirmedContacts: WhatsAppConfirmedContact[];
  targetMessageIds: string[];
  messages: WhatsAppWindowMessage[];
  candidateCases: WhatsAppCandidateCase[];
}

export class FixtureWhatsAppPegasus implements WhatsAppClassifierPegasus {
  readonly writes: FixtureWrite[] = [];
  readonly refusals: FixtureRefusal[] = [];
  readonly runRecords: RunRecord[] = [];

  private readonly windowsById = new Map<string, StoredWindow>();
  private readonly windowOrder: string[] = [];
  private readonly messageOwner = new Map<string, { window: StoredWindow; message: WhatsAppWindowMessage }>();
  private readonly casesById = new Map<string, WhatsAppCandidateCase>();
  private readonly linkKeys = new Map<string, WhatsAppLinkCaseResult>();
  private readonly markKeys = new Map<string, WhatsAppMarkNoCaseResult>();
  private readonly runKeys = new Map<string, RunRecorded>();
  private readonly dryRun: boolean;

  constructor(fixture: ReplayFixture, options: { dryRun?: boolean } = {}) {
    this.dryRun = options.dryRun ?? false;

    for (const c of fixture.cases) {
      this.casesById.set(c.caseId.toLowerCase(), cloneCase(c));
    }

    for (const rawWindow of fixture.windows) {
      // Deliberately omit rawWindow.adjudication so no internal read path can
      // ever leak labels, proposals or exclusion reasons.
      const messages = rawWindow.messages.map(cloneMessage);
      const candidateCases = rawWindow.candidateCases.map(cloneCase);
      for (const c of candidateCases) {
        if (!this.casesById.has(c.caseId.toLowerCase())) {
          this.casesById.set(c.caseId.toLowerCase(), cloneCase(c));
        }
      }
      const stored: StoredWindow = {
        windowId: rawWindow.windowId,
        chatId: rawWindow.chatId,
        chatName: rawWindow.chatName,
        chatIsGroup: rawWindow.chatIsGroup,
        auditCategory: rawWindow.auditCategory,
        confirmedContacts: rawWindow.confirmedContacts.map((contact) => ({
          organizationId: contact.organizationId,
          name: contact.name,
          role: contact.role,
          ...(contact.principalCodes !== undefined ? { principalCodes: [...contact.principalCodes] } : {}),
        })),
        targetMessageIds: [...rawWindow.targetMessageIds],
        messages,
        candidateCases,
      };
      this.windowsById.set(stored.windowId, stored);
      this.windowOrder.push(stored.windowId);
      for (const msg of stored.messages) {
        this.messageOwner.set(msg.messageId.toLowerCase(), { window: stored, message: msg });
      }
    }
  }

  async listEligibleWindows(limit?: number): Promise<WhatsAppEligibleWindowPage> {
    const eligible: WhatsAppWindowSummary[] = [];
    let awaitingDecisionCount = 0;

    for (const id of this.windowOrder) {
      const window = this.windowsById.get(id);
      if (!window) {
        continue;
      }
      if (isExcludedAuditCategory(window.auditCategory)) {
        continue;
      }
      const eligibleTargetIds = eligibleTargetsOf(window);
      if (eligibleTargetIds.length === 0) {
        continue;
      }
      awaitingDecisionCount += eligibleTargetIds.length;
      eligible.push(projectSummary(window, eligibleTargetIds));
    }

    const capped = limit !== undefined && limit > 0 ? eligible.slice(0, limit) : eligible;
    return {
      items: capped,
      awaitingDecisionCount,
    };
  }

  async getWindow(windowId: string): Promise<WhatsAppWindowDetail | null> {
    const window = this.windowsById.get(windowId);
    if (!window) {
      return null;
    }
    const eligibleTargetIds = isExcludedAuditCategory(window.auditCategory)
      ? []
      : eligibleTargetsOf(window);
    return {
      summary: projectSummary(window, eligibleTargetIds),
      messages: window.messages.map(cloneMessage),
      candidateCases: window.candidateCases.map(cloneCase),
    };
  }

  async searchCases(query: string, limit = 10): Promise<WhatsAppCandidateCase[]> {
    const trimmed = query.trim();
    if (trimmed.length === 0) {
      return [];
    }
    const needle = trimmed.toLowerCase();
    const compact = needle.replace(/[\s-]+/g, "");
    const hits: WhatsAppCandidateCase[] = [];

    for (const item of this.casesById.values()) {
      if (item.archived) {
        continue;
      }
      const refMatch = item.caseReference.toLowerCase().includes(needle);
      const regMatch = item.registration !== null
        && item.registration.toLowerCase().replace(/[\s-]+/g, "").includes(compact);
      const claimantMatch = item.claimant !== null && item.claimant.toLowerCase().includes(needle);
      const claimMatch = item.claimNumber !== null && item.claimNumber.toLowerCase().includes(needle);
      if (refMatch || regMatch || claimantMatch || claimMatch) {
        hits.push(cloneCase(item));
        if (hits.length >= limit) {
          break;
        }
      }
    }
    return hits;
  }

  async getCase(caseId: string): Promise<WhatsAppCandidateCase | null> {
    const found = this.casesById.get(caseId.trim().toLowerCase());
    return found ? cloneCase(found) : null;
  }

  async linkCase(args: WhatsAppLinkCaseArgs): Promise<WhatsAppLinkCaseResult> {
    const existing = this.linkKeys.get(args.operationKey);
    if (existing) {
      return { ...existing, replayed: true };
    }

    const ids = normalizeUniqueMessageIds(args.messageIds);
    if (ids.length === 0 || ids.length > MaximumWriteBatchMessages) {
      this.recordRefusal("link_case", null, ids, "invalid_batch", "Give 1 to 100 message identifiers.", args.operationKey);
      throw new Error("Give 1 to 100 message identifiers.");
    }

    const targetCase = this.casesById.get(args.caseId.trim().toLowerCase());
    if (!targetCase) {
      this.recordRefusal("link_case", null, ids, "unknown_case", `Case ${args.caseId} was not found.`, args.operationKey);
      throw new Error(`Case ${args.caseId} was not found.`);
    }
    if (targetCase.archived) {
      this.recordRefusal("link_case", null, ids, "archived_case", `Case ${targetCase.caseReference} is archived.`, args.operationKey);
      throw new Error(`Case ${targetCase.caseReference} is archived.`);
    }

    const linkedMessageIds: string[] = [];
    const alreadyLinkedMessageIds: string[] = [];
    const refusedMessageIds: string[] = [];
    let ownerWindowId: string | null = null;

    // Commit-time rechecks mirroring PR 04 concurrency guards.
    for (const id of ids) {
      const owned = this.messageOwner.get(id.toLowerCase());
      if (!owned) {
        refusedMessageIds.push(id);
        this.recordRefusal("link_case", null, [id], "outside_batch", `Message ${id} not found.`, args.operationKey);
        continue;
      }
      ownerWindowId ??= owned.window.windowId;

      if (owned.message.linkedCaseIds.some((cid) => cid.toLowerCase() === targetCase.caseId.toLowerCase())) {
        alreadyLinkedMessageIds.push(owned.message.messageId);
        continue;
      }

      const eligibility = checkMessageEligibility(owned.window.auditCategory, owned.message);
      if (!eligibility.ok) {
        refusedMessageIds.push(owned.message.messageId);
        this.recordRefusal("link_case", owned.window.windowId, [owned.message.messageId], eligibility.code, eligibility.message, args.operationKey);
        continue;
      }

      const cancellation = detectCancellationWording(owned.window.messages);
      if (cancellation.matched) {
        refusedMessageIds.push(owned.message.messageId);
        this.recordRefusal(
          "link_case",
          owned.window.windowId,
          [owned.message.messageId],
          "cancellation_wording",
          `Window ${owned.window.windowId} contains cancellation wording.`,
          args.operationKey,
        );
        continue;
      }

      if (!this.dryRun) {
        owned.message.linkedCaseIds.push(targetCase.caseId);
      }
      linkedMessageIds.push(owned.message.messageId);
    }

    if (linkedMessageIds.length > 0) {
      this.writes.push({
        kind: "link_case",
        windowId: ownerWindowId,
        messageIds: [...linkedMessageIds],
        caseId: targetCase.caseId,
        caseReference: targetCase.caseReference,
        reason: args.reason,
        operationKey: args.operationKey,
        dryRun: this.dryRun,
      });
    }

    const result: WhatsAppLinkCaseResult = {
      caseId: targetCase.caseId,
      caseReference: targetCase.caseReference,
      linkedMessageIds,
      alreadyLinkedMessageIds,
      refusedMessageIds,
      replayed: false,
      operationKey: args.operationKey,
    };
    this.linkKeys.set(args.operationKey, result);
    return result;
  }

  async markNoCase(args: WhatsAppMarkNoCaseArgs): Promise<WhatsAppMarkNoCaseResult> {
    const existing = this.markKeys.get(args.operationKey);
    if (existing) {
      return { ...existing, replayed: true };
    }

    if (!checkMarkDecision(args.decision)) {
      this.recordRefusal("mark_no_case", null, args.messageIds, "invalid_decision", "The decision must be NoCaseNeeded or PrePegasusCase.", args.operationKey);
      throw new Error("The decision must be NoCaseNeeded or PrePegasusCase.");
    }

    const ids = normalizeUniqueMessageIds(args.messageIds);
    if (ids.length === 0 || ids.length > MaximumWriteBatchMessages) {
      this.recordRefusal("mark_no_case", null, ids, "invalid_batch", "Give 1 to 100 message identifiers.", args.operationKey);
      throw new Error("Give 1 to 100 message identifiers.");
    }

    const items: WhatsAppMarkedItem[] = [];
    const newlyMarked: string[] = [];
    let ownerWindowId: string | null = null;

    for (const id of ids) {
      const owned = this.messageOwner.get(id.toLowerCase());
      if (!owned) {
        items.push({ messageId: id, outcome: "NotFound" });
        this.recordRefusal("mark_no_case", null, [id], "outside_batch", `Message ${id} not found.`, args.operationKey);
        continue;
      }
      ownerWindowId ??= owned.window.windowId;

      if (isExcludedAuditCategory(owned.window.auditCategory)) {
        items.push({ messageId: owned.message.messageId, outcome: "AlreadyMarked" });
        this.recordRefusal(
          "mark_no_case",
          owned.window.windowId,
          [owned.message.messageId],
          "excluded_chat_category",
          `Chat audit category '${owned.window.auditCategory ?? ""}' is excluded.`,
          args.operationKey,
        );
        continue;
      }
      if (owned.message.revoked) {
        items.push({ messageId: owned.message.messageId, outcome: "Revoked" });
        this.recordRefusal("mark_no_case", owned.window.windowId, [owned.message.messageId], "revoked_message", "Message is revoked.", args.operationKey);
        continue;
      }
      if (owned.message.linkedCaseIds.length > 0 || owned.message.endedCaseIds.length > 0) {
        items.push({ messageId: owned.message.messageId, outcome: "AlreadyLinked" });
        const code = owned.message.endedCaseIds.length > 0 ? "staff_unlinked" : "already_linked";
        this.recordRefusal("mark_no_case", owned.window.windowId, [owned.message.messageId], code, "Message already has a Case link history.", args.operationKey);
        continue;
      }
      if (owned.message.triageDisposition !== "Undecided") {
        items.push({ messageId: owned.message.messageId, outcome: "AlreadyMarked" });
        this.recordRefusal("mark_no_case", owned.window.windowId, [owned.message.messageId], "already_marked", "Message already carries a triage decision.", args.operationKey);
        continue;
      }

      const cancellation = detectCancellationWording(owned.window.messages);
      if (cancellation.matched) {
        items.push({ messageId: owned.message.messageId, outcome: "AlreadyMarked" });
        this.recordRefusal(
          "mark_no_case",
          owned.window.windowId,
          [owned.message.messageId],
          "cancellation_wording",
          `Window ${owned.window.windowId} contains cancellation wording.`,
          args.operationKey,
        );
        continue;
      }

      if (!this.dryRun) {
        owned.message.triageDisposition = args.decision;
      }
      newlyMarked.push(owned.message.messageId);
      items.push({ messageId: owned.message.messageId, outcome: "Marked" });
    }

    if (newlyMarked.length > 0) {
      this.writes.push({
        kind: "mark_no_case",
        windowId: ownerWindowId,
        messageIds: [...newlyMarked],
        decision: args.decision,
        reason: args.reason,
        operationKey: args.operationKey,
        dryRun: this.dryRun,
      });
    }

    const result: WhatsAppMarkNoCaseResult = {
      items,
      markedCount: newlyMarked.length,
      replayed: false,
      operationKey: args.operationKey,
    };
    this.markKeys.set(args.operationKey, result);
    return result;
  }

  async recordRun(record: RunRecord): Promise<RunRecorded> {
    const existing = this.runKeys.get(record.operationKey);
    if (existing) {
      return { ...existing, isReplay: true };
    }
    this.runRecords.push(structuredClone(record));
    const now = new Date().toISOString();
    const recorded: RunRecorded = {
      runId: record.runId,
      stage: record.stage,
      isReplay: false,
      startedAtUtc: now,
      finishedAtUtc: record.stage === "close" ? now : null,
      correlationId: randomUUID(),
    };
    this.runKeys.set(record.operationKey, recorded);
    return recorded;
  }

  private recordRefusal(
    kind: FixtureRefusal["kind"],
    windowId: string | null,
    messageIds: string[],
    code: string,
    message: string,
    operationKey: string,
  ): void {
    this.refusals.push({ kind, windowId, messageIds: [...messageIds], code, message, operationKey });
  }
}

function eligibleTargetsOf(window: StoredWindow): string[] {
  const targetSet = new Set(window.targetMessageIds.map((id) => id.toLowerCase()));
  const eligible: string[] = [];
  for (const msg of window.messages) {
    if (!targetSet.has(msg.messageId.toLowerCase())) {
      continue;
    }
    if (checkMessageEligibility(window.auditCategory, msg).ok) {
      eligible.push(msg.messageId);
    }
  }
  return eligible;
}

function projectSummary(window: StoredWindow, eligibleTargetIds: string[]): WhatsAppWindowSummary {
  const targetSet = new Set(eligibleTargetIds.map((id) => id.toLowerCase()));
  let latestTargetUtc: string | null = null;
  for (const msg of window.messages) {
    if (!targetSet.has(msg.messageId.toLowerCase())) {
      continue;
    }
    if (latestTargetUtc === null || msg.timestampUtc > latestTargetUtc) {
      latestTargetUtc = msg.timestampUtc;
    }
  }
  return {
    windowId: window.windowId,
    chatId: window.chatId,
    chatName: window.chatName,
    chatIsGroup: window.chatIsGroup,
    auditCategory: window.auditCategory,
    confirmedContacts: window.confirmedContacts.map((contact) => ({
      organizationId: contact.organizationId,
      name: contact.name,
      role: contact.role,
      ...(contact.principalCodes !== undefined ? { principalCodes: [...contact.principalCodes] } : {}),
    })),
    targetMessageIds: [...eligibleTargetIds],
    messageCount: window.messages.length,
    latestTargetUtc,
  };
}

function cloneMessage(msg: WhatsAppWindowMessage): WhatsAppWindowMessage {
  return {
    messageId: msg.messageId,
    ...(msg.providerMessageId !== undefined ? { providerMessageId: msg.providerMessageId } : {}),
    timestampUtc: msg.timestampUtc,
    fromMe: msg.fromMe,
    isCollisionEngineersSender: msg.isCollisionEngineersSender,
    senderName: msg.senderName,
    senderPhone: msg.senderPhone,
    messageType: msg.messageType,
    ...(msg.subtype !== undefined ? { subtype: msg.subtype } : {}),
    body: msg.body,
    caption: msg.caption,
    fileName: msg.fileName,
    mimeType: msg.mimeType,
    revoked: msg.revoked,
    triageDisposition: msg.triageDisposition,
    linkedCaseIds: [...msg.linkedCaseIds],
    endedCaseIds: [...msg.endedCaseIds],
    registrations: [...msg.registrations],
    quotedRegistrations: [...msg.quotedRegistrations],
    quotedStanzaId: msg.quotedStanzaId,
    quotedBody: msg.quotedBody,
    ...(msg.photoPlateRead !== undefined
      ? {
          photoPlateRead: msg.photoPlateRead === null
            ? null
            : {
                registrations: [...msg.photoPlateRead.registrations],
                ...(msg.photoPlateRead.unreadable !== undefined ? { unreadable: msg.photoPlateRead.unreadable } : {}),
                ...(msg.photoPlateRead.imageIntakeState !== undefined ? { imageIntakeState: msg.photoPlateRead.imageIntakeState } : {}),
                ...(msg.photoPlateRead.imageIntakeMergedCaseRef !== undefined ? { imageIntakeMergedCaseRef: msg.photoPlateRead.imageIntakeMergedCaseRef } : {}),
                ...(msg.photoPlateRead.imageIntakeMergedCaseId !== undefined ? { imageIntakeMergedCaseId: msg.photoPlateRead.imageIntakeMergedCaseId } : {}),
              },
        }
      : {}),
    ...(msg.pdfText !== undefined ? { pdfText: msg.pdfText } : {}),
    isTarget: msg.isTarget,
  };
}

function cloneCase(item: WhatsAppCandidateCase): WhatsAppCandidateCase {
  return {
    caseId: item.caseId,
    caseReference: item.caseReference,
    registration: item.registration,
    claimant: item.claimant,
    claimNumber: item.claimNumber,
    principalCode: item.principalCode,
    caseType: item.caseType,
    state: item.state,
    archived: item.archived,
    isTriage: item.isTriage,
    ...(item.receivedAtUtc !== undefined ? { receivedAtUtc: item.receivedAtUtc } : {}),
  };
}
