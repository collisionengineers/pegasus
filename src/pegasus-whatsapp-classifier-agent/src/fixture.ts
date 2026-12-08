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
  WhatsAppLinkMessageOutcome,
  WhatsAppMarkNoCaseArgs,
  WhatsAppMarkNoCaseResult,
  WhatsAppMarkedItem,
  WhatsAppTriageDecision,
  WhatsAppWindowDetail,
  WhatsAppWindowMessage,
  WhatsAppWindowSummary,
} from "./contract.js";
import {
  checkLinkCaseDestination,
  checkMarkDecision,
  checkMarkNoCasePolicy,
  checkMessageEligibility,
  detectCancellationWording,
  isExcludedAuditCategory,
  isIneligibleMessageType,
  MaximumWriteBatchMessages,
  normalizeUniqueMessageIds,
} from "./guardrails.js";

export type AbstainReasonKind =
  | "ambiguous"
  | "ambiguous_multiple_cases"
  | "cancellation_wording"
  | "insufficient_evidence"
  | "no_case_post_cutover"
  | "out_of_scope"
  | "signal_conflict"
  | (string & {});

export type ExpectedOutcome =
  | { action: "link_case"; caseId: string; caseReference: string }
  | { action: "mark_no_case"; decision: WhatsAppTriageDecision }
  | { action: "abstain"; reasonKind: AbstainReasonKind };

export type ExclusionReason =
  | "album_container"
  | "already_linked"
  | "ce_internal"
  | "ineligible_system_type"
  | "private_chat"
  | "revoked"
  | "staff_marked"
  | "staff_unlinked"
  | (string & {});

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

/**
 * Frozen blinded replay input (zero adjudication/expected/note fields on disk),
 * paired with a separately loaded ReplayKeyFile for post-run scoring.
 */
export interface BlindedReplayInput {
  schemaVersion: 1;
  source: FixtureSource;
  cases: WhatsAppCandidateCase[];
  windows: WhatsAppWindowDetail[];
}

export interface ReplayKeyWindow {
  windowId: string;
  targetMessageIds: string[];
  adjudication: {
    status: "staff_adjudicated" | "proposed" | "adjudicated" | "unadjudicated" | "excluded";
    staffAdjudicated?: boolean;
    adjudicatedBy?: string;
    adjudicatedAtUtc?: string;
    adjudicationSource?: string;
    proposedBy?: string;
    exclusionReason?: ExclusionReason;
    note?: string;
    expected?: Record<
      string,
      | { action: "link_case"; caseId?: string; caseReference?: string; caseIds?: string[]; caseReferences?: string[] }
      | { action: "mark_no_case"; decision: WhatsAppTriageDecision }
      | { action: "abstain"; reasonKind: AbstainReasonKind }
    >;
  };
}

export interface ReplayKeyFile {
  schemaVersion: 1;
  inputSha256?: string;
  labelProvenance?: string;
  windows: ReplayKeyWindow[];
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

const ForbiddenBlindedInputKeys: readonly string[] = [
  "adjudication",
  "expected",
  "expectedDecision",
  "exclusionReason",
  "adjudicatedBy",
  "proposedBy",
  "labelProvenance",
];

/**
 * Parses a frozen blinded replay input file and verifies that no adjudication
 * or label fields exist on any window.
 */
export function parseBlindedReplayInput(raw: unknown): BlindedReplayInput {
  if (typeof raw !== "object" || raw === null) {
    throw new Error("Blinded replay input must be a JSON object.");
  }
  const obj = raw as Record<string, unknown>;
  if (obj.schemaVersion !== 1) {
    throw new Error(`Unsupported blinded input schemaVersion: ${String(obj.schemaVersion)} (expected 1).`);
  }
  if (typeof obj.source !== "object" || obj.source === null) {
    throw new Error("Blinded replay input is missing 'source'.");
  }
  if (!Array.isArray(obj.cases) || !Array.isArray(obj.windows)) {
    throw new Error("Blinded replay input must include 'cases' and 'windows' arrays.");
  }

  const seenIds = new Set<string>();
  for (const item of obj.windows) {
    if (typeof item !== "object" || item === null) {
      throw new Error("Every blinded input window must be an object.");
    }
    const win = item as Record<string, unknown>;
    for (const forbidden of ForbiddenBlindedInputKeys) {
      if (forbidden in win) {
        throw new Error(`Blinded replay input must not contain '${forbidden}'.`);
      }
    }
    if (typeof win.summary !== "object" || win.summary === null) {
      throw new Error("Blinded replay input window is missing 'summary'.");
    }
    const summary = win.summary as Record<string, unknown>;
    if (typeof summary.windowId !== "string" || summary.windowId.trim().length === 0) {
      throw new Error("Blinded replay input window summary must have a non-empty windowId.");
    }
    if (seenIds.has(summary.windowId)) {
      throw new Error(`Duplicate windowId in blinded input: ${summary.windowId}.`);
    }
    seenIds.add(summary.windowId);
    if (!Array.isArray(win.messages) || !Array.isArray(win.candidateCases)) {
      throw new Error(`Blinded window ${summary.windowId} must include messages and candidateCases.`);
    }
  }

  return raw as BlindedReplayInput;
}

/**
 * Parses a separately loaded scoring key and merges it with a blinded input
 * ONLY for post-run scoring (never passed to the agent or FixtureWhatsAppPegasus).
 */
export function combineBlindedInputAndKey(
  input: BlindedReplayInput,
  rawKey: unknown,
  actualInputSha256?: string,
): ReplayFixture {
  if (typeof rawKey !== "object" || rawKey === null) {
    throw new Error("Replay key must be a JSON object.");
  }
  const key = rawKey as ReplayKeyFile;
  if (key.schemaVersion !== 1 || !Array.isArray(key.windows)) {
    throw new Error("Replay key must have schemaVersion 1 and a windows array.");
  }
  if (key.inputSha256 && actualInputSha256 && key.inputSha256.toLowerCase() !== actualInputSha256.toLowerCase()) {
    throw new Error(
      `Replay key inputSha256 (${key.inputSha256}) does not match input file SHA-256 (${actualInputSha256}).`,
    );
  }

  const keyByWindowId = new Map<string, ReplayKeyWindow>();
  for (const kw of key.windows) {
    if (keyByWindowId.has(kw.windowId)) {
      throw new Error(`Duplicate windowId in replay key: ${kw.windowId}.`);
    }
    keyByWindowId.set(kw.windowId, kw);
  }

  const windows: FixtureWindow[] = input.windows.map((detail) => {
    const wid = detail.summary.windowId;
    const kw = keyByWindowId.get(wid);
    const adjudication: FixtureAdjudication = kw
      ? normalizeKeyAdjudication(wid, kw, key.labelProvenance)
      : { status: "unadjudicated", note: "No entry in replay key." };
    return {
      windowId: wid,
      chatId: detail.summary.chatId,
      chatName: detail.summary.chatName,
      chatIsGroup: detail.summary.chatIsGroup,
      auditCategory: detail.summary.auditCategory,
      confirmedContacts: detail.summary.confirmedContacts,
      targetMessageIds: detail.summary.targetMessageIds,
      messages: detail.messages,
      candidateCases: detail.candidateCases,
      adjudication,
    };
  });

  return {
    schemaVersion: 1,
    source: input.source,
    cases: input.cases,
    windows,
  };
}

function normalizeKeyAdjudication(
  windowId: string,
  kw: ReplayKeyWindow,
  defaultProvenance?: string,
): FixtureAdjudication {
  const adj = kw.adjudication;
  if (adj.status === "excluded") {
    return {
      status: "excluded",
      exclusionReason: adj.exclusionReason ?? "ineligible_system_type",
      ...(adj.note !== undefined ? { note: adj.note } : {}),
    };
  }
  if (adj.status === "unadjudicated") {
    return {
      status: "unadjudicated",
      ...(adj.note !== undefined ? { note: adj.note } : {}),
    };
  }

  const normalizedExpected: Record<string, ExpectedOutcome> = {};
  for (const [messageId, rawExp] of Object.entries(adj.expected ?? {})) {
    if (rawExp.action === "link_case") {
      const caseIds = rawExp.caseIds ?? (rawExp.caseId ? [rawExp.caseId] : []);
      const caseRefs = rawExp.caseReferences ?? (rawExp.caseReference ? [rawExp.caseReference] : []);
      if (caseIds.length !== 1 || caseIds[0] === undefined) {
        throw new Error(
          `Key window ${windowId} message ${messageId} has link_case with ${caseIds.length} caseId(s); multi-Case messages must be marked 'unadjudicated'.`,
        );
      }
      normalizedExpected[messageId] = {
        action: "link_case",
        caseId: caseIds[0],
        caseReference: caseRefs[0] ?? caseIds[0],
      };
    } else if (rawExp.action === "mark_no_case") {
      normalizedExpected[messageId] = { action: "mark_no_case", decision: rawExp.decision };
    } else {
      normalizedExpected[messageId] = { action: "abstain", reasonKind: rawExp.reasonKind };
    }
  }

  // Only explicit staffAdjudicated === true (or status === "staff_adjudicated")
  // enters staffAdjudicated truth denominators; analyst proposals go to "proposed".
  const isStaffTruth = adj.status === "staff_adjudicated"
    || (adj.status === "adjudicated" && adj.staffAdjudicated === true);

  if (isStaffTruth) {
    return {
      status: "staff_adjudicated",
      adjudicatedBy: adj.adjudicatedBy ?? adj.adjudicationSource ?? "staff",
      ...(adj.adjudicatedAtUtc !== undefined ? { adjudicatedAtUtc: adj.adjudicatedAtUtc } : {}),
      ...(adj.note !== undefined ? { note: adj.note } : {}),
      expected: normalizedExpected,
    };
  }

  return {
    status: "proposed",
    proposedBy: adj.proposedBy ?? adj.adjudicationSource ?? defaultProvenance ?? "analyst-proposal",
    ...(adj.note !== undefined ? { note: adj.note } : {}),
    expected: normalizedExpected,
  };
}

interface StoredWindow {
  windowId: string;
  chatId: string;
  chatName: string;
  chatIsGroup: boolean;
  auditCategory: string | null;
  confirmedContacts: WhatsAppConfirmedContact[];
  targetMessageIds: string[];
  messageIds: string[];
  candidateCases: WhatsAppCandidateCase[];
}

export class FixtureWhatsAppPegasus implements WhatsAppClassifierPegasus {
  readonly writes: FixtureWrite[] = [];
  readonly refusals: FixtureRefusal[] = [];
  readonly runRecords: RunRecord[] = [];

  // One canonical mutable fact record per messageId so overlapping windows
  // share live state (links, marks, revocations) and never diverge.
  private readonly messagesById = new Map<string, WhatsAppWindowMessage>();
  // The owning window for a target message (populated ONLY from targetMessageIds,
  // never overwritten by later windows that merely include the message as context).
  private readonly targetOwnerByMessageId = new Map<string, StoredWindow>();
  // Fallback chat audit category for context-only messages not targeted by any window.
  private readonly fallbackWindowByMessageId = new Map<string, StoredWindow>();
  private readonly windowsById = new Map<string, StoredWindow>();
  private readonly windowOrder: string[] = [];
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
      const candidateCases = rawWindow.candidateCases.map(cloneCase);
      for (const c of candidateCases) {
        if (!this.casesById.has(c.caseId.toLowerCase())) {
          this.casesById.set(c.caseId.toLowerCase(), cloneCase(c));
        }
      }
      const messageIds: string[] = [];
      for (const rawMsg of rawWindow.messages) {
        const lower = rawMsg.messageId.toLowerCase();
        messageIds.push(rawMsg.messageId);
        const existing = this.messagesById.get(lower);
        if (!existing) {
          this.messagesById.set(lower, cloneMessage({ ...rawMsg, isTarget: false }));
        } else {
          mergeCanonicalMessage(existing, rawMsg);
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
        messageIds,
        candidateCases,
      };
      this.windowsById.set(stored.windowId, stored);
      this.windowOrder.push(stored.windowId);

      for (const targetId of stored.targetMessageIds) {
        const lower = targetId.toLowerCase();
        if (!this.targetOwnerByMessageId.has(lower)) {
          this.targetOwnerByMessageId.set(lower, stored);
        }
      }
      for (const msgId of stored.messageIds) {
        const lower = msgId.toLowerCase();
        if (!this.fallbackWindowByMessageId.has(lower)) {
          this.fallbackWindowByMessageId.set(lower, stored);
        }
      }
    }
  }

  private windowMessages(window: StoredWindow): WhatsAppWindowMessage[] {
    const targetSet = new Set(window.targetMessageIds.map((id) => id.toLowerCase()));
    const result: WhatsAppWindowMessage[] = [];
    for (const id of window.messageIds) {
      const canonical = this.messagesById.get(id.toLowerCase());
      if (canonical) {
        result.push(cloneMessage({ ...canonical, isTarget: targetSet.has(id.toLowerCase()) }));
      }
    }
    return result;
  }

  private eligibleTargetsOf(window: StoredWindow): string[] {
    const targetSet = new Set(window.targetMessageIds.map((id) => id.toLowerCase()));
    const eligible: string[] = [];
    for (const id of window.messageIds) {
      const lower = id.toLowerCase();
      if (!targetSet.has(lower)) {
        continue;
      }
      const canonical = this.messagesById.get(lower);
      if (canonical && checkMessageEligibility(window.auditCategory, canonical).ok) {
        eligible.push(canonical.messageId);
      }
    }
    return eligible;
  }

  private ownerWindowOf(messageId: string): StoredWindow | undefined {
    const lower = messageId.toLowerCase();
    return this.targetOwnerByMessageId.get(lower) ?? this.fallbackWindowByMessageId.get(lower);
  }

  async listEligibleWindows(
    limit?: number,
    cursor?: { beforeUtc: string; beforeId: string } | null,
  ): Promise<WhatsAppEligibleWindowPage> {
    let awaitingDecisionCount = 0;
    let startIndex = 0;
    if (cursor) {
      const cursorIdx = this.windowOrder.indexOf(cursor.beforeId);
      startIndex = cursorIdx >= 0 ? cursorIdx + 1 : this.windowOrder.length;
    }

    const remaining: WhatsAppWindowSummary[] = [];
    for (let i = 0; i < this.windowOrder.length; i++) {
      const id = this.windowOrder[i];
      if (id === undefined) {
        continue;
      }
      const window = this.windowsById.get(id);
      if (!window) {
        continue;
      }
      if (isExcludedAuditCategory(window.auditCategory)) {
        continue;
      }
      const eligibleTargetIds = this.eligibleTargetsOf(window);
      if (eligibleTargetIds.length === 0) {
        continue;
      }
      awaitingDecisionCount += eligibleTargetIds.length;
      if (i >= startIndex) {
        remaining.push(projectSummary(window, this.messagesById, eligibleTargetIds));
      }
    }

    const capped = limit !== undefined && limit > 0 ? remaining.slice(0, limit) : remaining;
    const hasMore = limit !== undefined && limit > 0 && remaining.length > limit;
    const lastItem = capped[capped.length - 1];
    const nextCursor = hasMore && lastItem
      ? (lastItem.anchorCursor ?? { beforeUtc: lastItem.latestTargetUtc ?? "", beforeId: lastItem.windowId })
      : null;

    return {
      items: capped,
      awaitingDecisionCount,
      nextCursor,
    };
  }

  async getWindow(windowId: string): Promise<WhatsAppWindowDetail | null> {
    const window = this.windowsById.get(windowId);
    if (!window) {
      return null;
    }
    const eligibleTargetIds = isExcludedAuditCategory(window.auditCategory)
      ? []
      : this.eligibleTargetsOf(window);
    return {
      summary: projectSummary(window, this.messagesById, eligibleTargetIds),
      messages: this.windowMessages(window),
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

    const caseCheck = checkLinkCaseDestination(args.caseId, this.casesById);
    if (!caseCheck.ok) {
      this.recordRefusal("link_case", null, ids, caseCheck.code, caseCheck.message, args.operationKey);
      throw new Error(caseCheck.message);
    }
    const targetCase = this.casesById.get(args.caseId.trim().toLowerCase())!;

    const linkedMessageIds: string[] = [];
    const alreadyLinkedMessageIds: string[] = [];
    const refusedMessageIds: string[] = [];
    const messageOutcomes: { messageId: string; outcome: WhatsAppLinkMessageOutcome }[] = [];
    let ownerWindowId: string | null = null;

    const expectedVersions = new Map(
      (args.expectedVersions ?? []).map((ev) => [ev.messageId.toLowerCase(), ev.version]),
    );

    // Commit-time rechecks against canonical per-message state and target owner window.
    for (const id of ids) {
      const lower = id.toLowerCase();
      const message = this.messagesById.get(lower);
      const ownerWindow = this.ownerWindowOf(id);
      if (!message || !ownerWindow) {
        refusedMessageIds.push(id);
        messageOutcomes.push({ messageId: id, outcome: "not_found" });
        this.recordRefusal("link_case", null, [id], "outside_batch", `Message ${id} not found.`, args.operationKey);
        continue;
      }
      ownerWindowId ??= ownerWindow.windowId;

      if (expectedVersions.has(lower)) {
        const expected = expectedVersions.get(lower);
        const currentVersion = message.version ?? 1;
        if (expected !== currentVersion) {
          refusedMessageIds.push(message.messageId);
          messageOutcomes.push({ messageId: message.messageId, outcome: "changed" });
          this.recordRefusal(
            "link_case",
            ownerWindow.windowId,
            [message.messageId],
            "stale_version",
            `Message ${message.messageId} changed from version ${String(expected)} to ${currentVersion}.`,
            args.operationKey,
          );
          continue;
        }
      }

      if (message.linkedCaseIds.some((cid) => cid.toLowerCase() === targetCase.caseId.toLowerCase())) {
        alreadyLinkedMessageIds.push(message.messageId);
        messageOutcomes.push({ messageId: message.messageId, outcome: "already_linked" });
        continue;
      }

      if (message.burstPending === true) {
        refusedMessageIds.push(message.messageId);
        messageOutcomes.push({ messageId: message.messageId, outcome: "burst_pending" });
        this.recordRefusal(
          "link_case",
          ownerWindow.windowId,
          [message.messageId],
          "burst_pending",
          `Message ${message.messageId} photo burst is still pending intake completion.`,
          args.operationKey,
        );
        continue;
      }

      const eligibility = checkMessageEligibility(ownerWindow.auditCategory, message);
      if (!eligibility.ok) {
        refusedMessageIds.push(message.messageId);
        messageOutcomes.push({ messageId: message.messageId, outcome: linkOutcomeForGuardrail(eligibility.code) });
        this.recordRefusal("link_case", ownerWindow.windowId, [message.messageId], eligibility.code, eligibility.message, args.operationKey);
        continue;
      }

      const cancellation = detectCancellationWording(this.windowMessages(ownerWindow));
      if (cancellation.matched) {
        refusedMessageIds.push(message.messageId);
        messageOutcomes.push({ messageId: message.messageId, outcome: "decided" });
        this.recordRefusal(
          "link_case",
          ownerWindow.windowId,
          [message.messageId],
          "cancellation_wording",
          `Window ${ownerWindow.windowId} contains cancellation wording.`,
          args.operationKey,
        );
        continue;
      }

      if (!this.dryRun) {
        message.linkedCaseIds.push(targetCase.caseId);
        message.version = (message.version ?? 1) + 1;
      }
      linkedMessageIds.push(message.messageId);
      messageOutcomes.push({ messageId: message.messageId, outcome: "linked" });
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
      messageOutcomes,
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

    const expectedVersions = new Map(
      (args.expectedVersions ?? []).map((ev) => [ev.messageId.toLowerCase(), ev.version]),
    );

    for (const id of ids) {
      const lower = id.toLowerCase();
      const message = this.messagesById.get(lower);
      const ownerWindow = this.ownerWindowOf(id);
      if (!message || !ownerWindow) {
        items.push({ messageId: id, outcome: "NotFound" });
        this.recordRefusal("mark_no_case", null, [id], "outside_batch", `Message ${id} not found.`, args.operationKey);
        continue;
      }
      ownerWindowId ??= ownerWindow.windowId;

      if (expectedVersions.has(lower)) {
        const expected = expectedVersions.get(lower);
        const currentVersion = message.version ?? 1;
        if (expected !== currentVersion) {
          items.push({ messageId: message.messageId, outcome: "Changed" });
          this.recordRefusal(
            "mark_no_case",
            ownerWindow.windowId,
            [message.messageId],
            "stale_version",
            `Message ${message.messageId} changed from version ${String(expected)} to ${currentVersion}.`,
            args.operationKey,
          );
          continue;
        }
      }

      if (isExcludedAuditCategory(ownerWindow.auditCategory)) {
        items.push({ messageId: message.messageId, outcome: "HiddenChat" });
        this.recordRefusal(
          "mark_no_case",
          ownerWindow.windowId,
          [message.messageId],
          "excluded_chat_category",
          `Chat audit category '${ownerWindow.auditCategory ?? ""}' is excluded.`,
          args.operationKey,
        );
        continue;
      }
      if (message.revoked) {
        items.push({ messageId: message.messageId, outcome: "Revoked" });
        this.recordRefusal("mark_no_case", ownerWindow.windowId, [message.messageId], "revoked_message", "Message is revoked.", args.operationKey);
        continue;
      }
      if (isIneligibleMessageType(message.messageType)) {
        items.push({ messageId: message.messageId, outcome: "IneligibleType" });
        this.recordRefusal(
          "mark_no_case",
          ownerWindow.windowId,
          [message.messageId],
          "ineligible_message_type",
          `Message type '${message.messageType}' is excluded from classifier writes.`,
          args.operationKey,
        );
        continue;
      }
      if (message.burstPending === true) {
        items.push({ messageId: message.messageId, outcome: "BurstPending" });
        this.recordRefusal(
          "mark_no_case",
          ownerWindow.windowId,
          [message.messageId],
          "burst_pending",
          `Message ${message.messageId} photo burst is still pending intake completion.`,
          args.operationKey,
        );
        continue;
      }
      if (message.endedCaseIds.length > 0) {
        items.push({ messageId: message.messageId, outcome: "WasUnlinked" });
        this.recordRefusal("mark_no_case", ownerWindow.windowId, [message.messageId], "staff_unlinked", "Message was unlinked by staff.", args.operationKey);
        continue;
      }
      if (message.linkedCaseIds.length > 0) {
        items.push({ messageId: message.messageId, outcome: "StandsLinked" });
        this.recordRefusal("mark_no_case", ownerWindow.windowId, [message.messageId], "already_linked", "Message stands linked to a Case.", args.operationKey);
        continue;
      }
      if (message.triageDisposition !== "Undecided") {
        items.push({
          messageId: message.messageId,
          outcome: message.triageDisposition === args.decision ? "AlreadyMarked" : "AlreadyDecided",
        });
        this.recordRefusal("mark_no_case", ownerWindow.windowId, [message.messageId], "already_marked", "Message already carries a triage decision.", args.operationKey);
        continue;
      }

      const cancellation = detectCancellationWording(this.windowMessages(ownerWindow));
      if (cancellation.matched) {
        items.push({ messageId: message.messageId, outcome: "AlreadyMarked" });
        this.recordRefusal(
          "mark_no_case",
          ownerWindow.windowId,
          [message.messageId],
          "cancellation_wording",
          `Window ${ownerWindow.windowId} contains cancellation wording.`,
          args.operationKey,
        );
        continue;
      }

      const markPolicy = checkMarkNoCasePolicy([message], args.decision);
      if (!markPolicy.ok) {
        items.push({ messageId: message.messageId, outcome: "AlreadyMarked" });
        this.recordRefusal(
          "mark_no_case",
          ownerWindow.windowId,
          [message.messageId],
          markPolicy.code,
          markPolicy.message,
          args.operationKey,
        );
        continue;
      }

      if (!this.dryRun) {
        message.triageDisposition = args.decision;
        message.version = (message.version ?? 1) + 1;
      }
      newlyMarked.push(message.messageId);
      items.push({ messageId: message.messageId, outcome: "Marked" });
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

function linkOutcomeForGuardrail(code: string): WhatsAppLinkMessageOutcome {
  switch (code) {
    case "excluded_chat_category":
      return "hidden_chat";
    case "revoked_message":
      return "revoked";
    case "ineligible_message_type":
      return "ineligible_type";
    case "already_linked":
      return "stands_linked";
    case "staff_unlinked":
      return "was_unlinked";
    case "already_marked":
      return "decided";
    default:
      return "not_found";
  }
}

function mergeCanonicalMessage(target: WhatsAppWindowMessage, incoming: WhatsAppWindowMessage): void {
  if (incoming.revoked) {
    target.revoked = true;
  }
  if (target.triageDisposition === "Undecided" && incoming.triageDisposition !== "Undecided") {
    target.triageDisposition = incoming.triageDisposition;
  }
  for (const cid of incoming.linkedCaseIds) {
    if (!target.linkedCaseIds.some((existing) => existing.toLowerCase() === cid.toLowerCase())) {
      target.linkedCaseIds.push(cid);
    }
  }
  for (const cid of incoming.endedCaseIds) {
    if (!target.endedCaseIds.some((existing) => existing.toLowerCase() === cid.toLowerCase())) {
      target.endedCaseIds.push(cid);
    }
  }
  if (!target.pdfText && incoming.pdfText) {
    target.pdfText = incoming.pdfText;
  }
  if (!target.photoPlateRead && incoming.photoPlateRead) {
    target.photoPlateRead = cloneMessage(incoming).photoPlateRead;
  }
  if (incoming.burstPending) {
    target.burstPending = true;
  }
}

function projectSummary(
  window: StoredWindow,
  messagesById: ReadonlyMap<string, WhatsAppWindowMessage>,
  eligibleTargetIds: string[],
): WhatsAppWindowSummary {
  const targetSet = new Set(eligibleTargetIds.map((id) => id.toLowerCase()));
  let latestTargetUtc: string | null = null;
  for (const id of window.messageIds) {
    const lower = id.toLowerCase();
    if (!targetSet.has(lower)) {
      continue;
    }
    const msg = messagesById.get(lower);
    if (msg && (latestTargetUtc === null || msg.timestampUtc > latestTargetUtc)) {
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
    messageCount: window.messageIds.length,
    latestTargetUtc,
    anchorCursor: { beforeUtc: latestTargetUtc ?? "", beforeId: window.windowId },
  };
}

function cloneMessage(msg: WhatsAppWindowMessage): WhatsAppWindowMessage {
  return {
    messageId: msg.messageId,
    ...(msg.providerMessageId !== undefined ? { providerMessageId: msg.providerMessageId } : {}),
    ...(msg.version !== undefined ? { version: msg.version } : {}),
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
    ...(msg.plateReads !== undefined ? { plateReads: msg.plateReads.map((p) => ({ ...p })) } : {}),
    ...(msg.pdfText !== undefined ? { pdfText: msg.pdfText } : {}),
    ...(msg.burstPending !== undefined ? { burstPending: msg.burstPending } : {}),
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
