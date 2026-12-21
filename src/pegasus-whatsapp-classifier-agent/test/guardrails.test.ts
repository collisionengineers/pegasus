import assert from "node:assert/strict";
import { describe, it } from "node:test";
import type { WhatsAppCandidateCase, WhatsAppWindowDetail, WhatsAppWindowMessage } from "../src/contract.js";
import {
  buildOperationKey,
  checkLinkCaseDestination,
  checkMarkNoCasePolicy,
  checkMessageEligibility,
  checkWindowWriteMessages,
  detectCancellationWording,
  isExcludedAuditCategory,
  isIneligibleMessageType,
  isPictureMessage,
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

  it("excludes non-content WhatsApp system message types and album containers (Lead Q3)", () => {
    for (const type of ["album", "call_log", "ciphertext", "e2e_notification", "gp2", "groups_v4_invite", "interactive", "message_history_notice", "notification", "notification_template", "pinned_message", "protocol", "revoked", "system", "unknown"]) {
      assert.equal(isIneligibleMessageType(type), true, `Expected ${type} to be ineligible`);
      assert.equal(isIneligibleMessageType(`  ${type.toUpperCase()}  `), true);
      const res = checkMessageEligibility("Business", makeMessage({ messageType: type }));
      assert.equal(res.ok, false);
      if (!res.ok) {
        assert.equal(res.code, "ineligible_message_type");
      }
    }
    for (const allowed of ["chat", "image", "document", "video", "ptt"]) {
      assert.equal(isIneligibleMessageType(allowed), false, `Expected ${allowed} to be eligible`);
    }
  });

  it("detects cancellation wording in body, caption, quotedBody, pdfText, fileName, and US single-L spellings", () => {
    const direct = detectCancellationWording([makeMessage({ body: "Client wants to cancel the job." })]);
    assert.equal(direct.matched, true);
    assert.equal(direct.matchedPhrase?.toLowerCase(), "cancel");

    const singleLCanceled = detectCancellationWording([makeMessage({ body: "Instruction was canceled yesterday." })]);
    assert.equal(singleLCanceled.matched, true);
    assert.equal(singleLCanceled.matchedPhrase?.toLowerCase(), "canceled");

    const singleLCanceling = detectCancellationWording([makeMessage({ body: "We are canceling this booking." })]);
    assert.equal(singleLCanceling.matched, true);
    assert.equal(singleLCanceling.matchedPhrase?.toLowerCase(), "canceling");

    const pdfCancel = detectCancellationWording([
      makeMessage({
        body: null,
        caption: "Attached document",
        fileName: "letter.pdf",
        pdfText: "Notice: please cancel this instruction immediately.",
      }),
    ]);
    assert.equal(pdfCancel.matched, true);

    const fileNameCancel = detectCancellationWording([
      makeMessage({ body: null, caption: "See attached", fileName: "Cancellation_Letter.pdf" }),
    ]);
    assert.equal(fileNameCancel.matched, true);

    const snakePhraseCancel = detectCancellationWording([
      makeMessage({ body: null, caption: null, fileName: "do_not_proceed_v2.pdf" }),
    ]);
    assert.equal(snakePhraseCancel.matched, true);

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

  it("enforces post-cutover vehicle-bearing mark_no_case policy (Lead Q1)", () => {
    const postCutoverVrm = makeMessage({
      timestampUtc: "2026-12-05T10:00:00Z",
      registrations: ["AB12CDE"],
    });
    const noCase = checkMarkNoCasePolicy([postCutoverVrm], "NoCaseNeeded");
    assert.equal(noCase.ok, false);
    if (!noCase.ok) {
      assert.equal(noCase.code, "vehicle_bearing_no_case");
    }
    const prePeg = checkMarkNoCasePolicy([postCutoverVrm], "PrePegasusCase");
    assert.equal(prePeg.ok, false);
    if (!prePeg.ok) {
      assert.equal(prePeg.code, "vehicle_bearing_post_cutover");
    }

    const pdfVrm = makeMessage({
      timestampUtc: "2026-12-05T10:00:00Z",
      registrations: [],
      pdfText: "ESTIMATE FOR AB12 CDE",
    });
    assert.equal(checkMarkNoCasePolicy([pdfVrm], "NoCaseNeeded").ok, false);
    assert.equal(checkMarkNoCasePolicy([pdfVrm], "PrePegasusCase").ok, false);

    // Pre-cutover vehicle-bearing message may still be marked PrePegasusCase, never NoCaseNeeded.
    const preCutoverVrm = makeMessage({
      timestampUtc: "2026-10-15T10:00:00Z",
      registrations: ["AB12CDE"],
    });
    assert.equal(checkMarkNoCasePolicy([preCutoverVrm], "PrePegasusCase").ok, true);
    assert.equal(checkMarkNoCasePolicy([preCutoverVrm], "NoCaseNeeded").ok, false);

    // Non-vehicle chatter allows NoCaseNeeded — including when an OCR reading was Dismissed or non-Suggested.
    const chatter = makeMessage({ timestampUtc: "2026-12-05T10:00:00Z", body: "Morning!", registrations: [] });
    assert.equal(checkMarkNoCasePolicy([chatter], "NoCaseNeeded").ok, true);

    const dismissedOcr = makeMessage({
      timestampUtc: "2026-12-05T10:00:00Z",
      body: null,
      registrations: [],
      plateReads: [
        { registration: "AB12CDE", confidence: 0.4, outcome: "Suggested", disposition: "Dismissed" },
        { registration: "XY99ZZZ", confidence: 0.2, outcome: "NoReadableResult", disposition: "Pending" },
      ],
    });
    assert.equal(checkMarkNoCasePolicy([dismissedOcr], "NoCaseNeeded").ok, true);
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

  it("refuses link_case on picture messages (image type or image/* mimeType, excluding stickers) while allowing mark_no_case", () => {
    const imageMsg = makeMessage({
      messageType: "image",
      body: null,
      fileName: "front.jpg",
      mimeType: "image/jpeg",
    });
    const imageMimeDoc = makeMessage({
      messageId: "40000000-0000-4000-8000-000000000012",
      messageType: "document",
      body: null,
      fileName: "scan.png",
      mimeType: "image/png",
    });
    const stickerMsg = makeMessage({
      messageId: "40000000-0000-4000-8000-000000000013",
      messageType: "sticker",
      body: null,
      mimeType: "image/webp",
    });
    const pdfMsg = makeMessage({
      messageId: "40000000-0000-4000-8000-000000000014",
      messageType: "document",
      body: null,
      fileName: "est.pdf",
      mimeType: "application/pdf",
    });

    assert.equal(isPictureMessage(imageMsg), true);
    assert.equal(isPictureMessage(imageMimeDoc), true);
    assert.equal(isPictureMessage(stickerMsg), false);
    assert.equal(isPictureMessage(pdfMsg), false);

    const imageWindow = makeWindow([imageMsg]);
    const refusedLink = checkWindowWriteMessages(imageWindow, [imageMsg.messageId], "link_case");
    assert.equal(refusedLink.ok, false);
    if (!refusedLink.ok) {
      assert.equal(refusedLink.code, "picture_left_to_grouping");
      assert.deepEqual(refusedLink.messageIds, [imageMsg.messageId]);
    }

    const imageMimeWindow = makeWindow([imageMimeDoc]);
    const refusedMimeLink = checkWindowWriteMessages(imageMimeWindow, [imageMimeDoc.messageId], "link_case");
    assert.equal(refusedMimeLink.ok, false);
    if (!refusedMimeLink.ok) {
      assert.equal(refusedMimeLink.code, "picture_left_to_grouping");
    }

    assert.equal(checkWindowWriteMessages(imageWindow, [imageMsg.messageId], "mark_no_case").ok, true);
    assert.equal(checkWindowWriteMessages(makeWindow([pdfMsg]), [pdfMsg.messageId], "link_case").ok, true);
  });

  it("allows only non-terminal, non-Triage, non-archived Case destinations (CS1/CS2)", () => {
    const makeCase = (overrides: Partial<WhatsAppCandidateCase>): WhatsAppCandidateCase => ({
      caseId: "case-open",
      caseReference: "SYN26001",
      registration: "AB12CDE",
      claimant: null,
      claimNumber: null,
      principalCode: "SYN",
      caseType: "Inspection",
      state: "NotReady",
      archived: false,
      isTriage: false,
      ...overrides,
    });

    const openCase = makeCase({ caseId: "case-open", state: "ReportPreparation" });
    const archivedCase = makeCase({ caseId: "case-archived", caseReference: "SYN26005", state: "ReportSent", archived: true });
    const triageCase = makeCase({ caseId: "case-triage", caseReference: "TRG26001", caseType: "Triage", state: "Open", isTriage: true });
    const terminalCase = makeCase({ caseId: "case-cancelled", caseReference: "SYN26006", state: "PrincipalCancelled", archived: false });
    const unknownStateCase = makeCase({ caseId: "case-unknown", caseReference: "SYN26007", state: "Unknown", archived: false });
    const allowed = new Map([
      [openCase.caseId, openCase],
      [archivedCase.caseId, archivedCase],
      [triageCase.caseId, triageCase],
      [terminalCase.caseId, terminalCase],
      [unknownStateCase.caseId, unknownStateCase],
    ]);

    assert.equal(checkLinkCaseDestination("case-open", allowed).ok, true);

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

    for (const id of ["case-triage", "case-cancelled", "case-unknown"]) {
      const res = checkLinkCaseDestination(id, allowed);
      assert.equal(res.ok, false, `Expected ${id} to be refused`);
      if (!res.ok) {
        assert.equal(res.code, "ineligible_case_destination");
      }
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
