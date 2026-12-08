import assert from "node:assert/strict";
import { describe, it } from "node:test";
import type { WhatsAppCandidateCase, WhatsAppWindowDetail, WhatsAppWindowMessage } from "../src/contract.js";
import {
  buildOperationKey,
  checkLinkCaseDestination,
  checkMessageEligibility,
  checkWindowWriteMessages,
  detectCancellationWording,
  isExcludedAuditCategory,
  MaximumOperationKeyLength,
} from "../src/guardrails.js";

function makeMessage(overrides: Partial<WhatsAppWindowMessage> = {}): WhatsAppWindowMessage {
  return {
    messageId: "40000000-0000-4000-8000-000000000001",
    timestampUtc: "2026-12-05T09:00:00Z",
    fromMe: false,
    isCollisionEngineersSender: false,
    senderName: "Workshop",
    senderPhone: "07700900101",
    messageType: "chat",
    body: "Vehicle ready for inspection.",
    caption: null,
    fileName: null,
    mimeType: null,
    revoked: false,
    triageDisposition: "Undecided",
    linkedCaseIds: [],
    endedCaseIds: [],
    registrations: [],
    quotedRegistrations: [],
    quotedStanzaId: null,
    quotedBody: null,
    isTarget: true,
    ...overrides,
  };
}

function makeWindow(
  messages: WhatsAppWindowMessage[],
  overrides: Partial<WhatsAppWindowDetail["summary"]> = {},
): WhatsAppWindowDetail {
  return {
    summary: {
      windowId: "W-1",
      chatId: "20000000-0000-4000-8000-000000000001",
      chatName: "Bodyshop",
      chatIsGroup: true,
      auditCategory: "Business",
      confirmedContacts: [],
      targetMessageIds: messages.filter((m) => m.isTarget).map((m) => m.messageId),
      messageCount: messages.length,
      latestTargetUtc: messages[0]?.timestampUtc ?? null,
      ...overrides,
    },
    messages,
    candidateCases: [],
  };
}

describe("guardrails", () => {
  it("excludes Private and CE internal chat categories case-insensitively", () => {
    assert.equal(isExcludedAuditCategory("Private"), true);
    assert.equal(isExcludedAuditCategory("CE internal"), true);
    assert.equal(isExcludedAuditCategory("  ce internal "), true);
    assert.equal(isExcludedAuditCategory("Business"), false);
    assert.equal(isExcludedAuditCategory(null), false);
  });

  it("refuses revoked, already-linked, staff-unlinked, and already-marked messages", () => {
    assert.equal(checkMessageEligibility("Business", makeMessage({ revoked: true })).ok, false);
    assert.equal(
      checkMessageEligibility("Business", makeMessage({ linkedCaseIds: ["case-1"] })),
      checkMessageEligibility("Business", makeMessage({ linkedCaseIds: ["case-1"] })),
    );

    const linked = checkMessageEligibility("Business", makeMessage({ linkedCaseIds: ["case-1"] }));
    assert.equal(linked.ok, false);
    if (!linked.ok) {
      assert.equal(linked.code, "already_linked");
    }

    const unlinked = checkMessageEligibility("Business", makeMessage({ endedCaseIds: ["case-1"] }));
    assert.equal(unlinked.ok, false);
    if (!unlinked.ok) {
      assert.equal(unlinked.code, "staff_unlinked");
    }

    const marked = checkMessageEligibility("Business", makeMessage({ triageDisposition: "NoCaseNeeded" }));
    assert.equal(marked.ok, false);
    if (!marked.ok) {
      assert.equal(marked.code, "already_marked");
    }
  });

  it("detects cancellation wording in target body, caption, quotedBody, or adjacent window context", () => {
    const direct = detectCancellationWording([makeMessage({ body: "Client wants to cancel the job." })]);
    assert.equal(direct.matched, true);
    assert.equal(direct.matchedPhrase?.toLowerCase(), "cancel");

    const quoted = detectCancellationWording([
      makeMessage({ body: "Ok noted.", quotedBody: "Please stand down the engineer." }),
    ]);
    assert.equal(quoted.matched, true);

    const adjacent = detectCancellationWording([
      makeMessage({ messageId: "m-1", body: "Photos attached", isTarget: true }),
      makeMessage({ messageId: "m-2", body: "Actually do not proceed with this one.", isTarget: false }),
    ]);
    assert.equal(adjacent.matched, true);

    const revokedCancel = detectCancellationWording([
      makeMessage({ body: "Please cancel", revoked: true }),
    ]);
    assert.equal(revokedCancel.matched, false);
  });

  it("refuses writes on windows containing cancellation wording or out-of-batch targets", () => {
    const cancelWindow = makeWindow([makeMessage({ body: "Insurer cancelled instruction." })]);
    const res = checkWindowWriteMessages(cancelWindow, ["40000000-0000-4000-8000-000000000001"]);
    assert.equal(res.ok, false);
    if (!res.ok) {
      assert.equal(res.code, "cancellation_wording");
    }

    const normalWindow = makeWindow([makeMessage()]);
    const outside = checkWindowWriteMessages(normalWindow, ["99999999-0000-4000-8000-000000000000"]);
    assert.equal(outside.ok, false);
    if (!outside.ok) {
      assert.equal(outside.code, "outside_batch");
    }
  });

  it("refuses unknown and archived Case destinations", () => {
    const archivedCase: WhatsAppCandidateCase = {
      caseId: "case-archived",
      caseReference: "SYN26005",
      registration: "GH78JKL",
      claimant: null,
      claimNumber: null,
      principalCode: "SYN",
      caseType: "Inspection",
      state: "Closed",
      archived: true,
      isTriage: false,
    };
    const allowed = new Map([[archivedCase.caseId, archivedCase]]);

    const unknown = checkLinkCaseDestination("case-missing", allowed);
    assert.equal(unknown.ok, false);
    if (!unknown.ok) {
      assert.equal(unknown.code, "unknown_case");
    }

    const archived = checkLinkCaseDestination("case-archived", allowed);
    assert.equal(archived.ok, false);
    if (!archived.ok) {
      assert.equal(archived.code, "archived_case");
    }
  });

  it("builds deterministic mcp: operation keys within the 60-character Pegasus limit", () => {
    const a = buildOperationKey("link", "run-1", "W-1", ["m2", "m1"], "case-1");
    const b = buildOperationKey("link", "run-1", "W-1", ["m1", "m2", "m1"], "CASE-1");
    assert.equal(a, b);
    assert.ok(a.startsWith("mcp:wa-link:"));
    assert.ok(a.length <= MaximumOperationKeyLength);
  });
});
