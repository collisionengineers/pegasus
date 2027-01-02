import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, it } from "node:test";
import { MaxRateLimitWaits, retryAfterMs } from "@pegasus/classifier-common";
import { AuthorizedHostedTestOrigin } from "../src/config.js";
import {
  EvidenceUnavailableError,
  PegasusRefusalError,
  PegasusWhatsAppClient,
  StreamableHttpMcpInvoker,
  type HttpFetch,
  type McpToolCallResponse,
  type McpToolInvoker,
} from "../src/pegasus-mcp.js";
import { MemoryReviewedStore } from "../src/reviewed.js";
import { runWhatsAppClassifier } from "../src/run.js";

const SharedWireFixtureDir = resolve(
  process.cwd(),
  "../../tests/Pegasus.IntegrationTests/Fixtures/Automation/whatsapp-classifier",
);

function loadSharedWireFixture<T>(fileName: string, replacements: Readonly<Record<string, string>> = {}): T {
  const raw = readFileSync(resolve(SharedWireFixtureDir, fileName), "utf8");
  return JSON.parse(raw, (_key, value: unknown) =>
    typeof value === "string" && Object.hasOwn(replacements, value) ? replacements[value] : value,
  ) as T;
}

class FakeMcpInvoker implements McpToolInvoker {
  readonly calls: { name: string; args: Record<string, unknown> }[] = [];

  constructor(
    private readonly handler: (name: string, args: Record<string, unknown>) => McpToolCallResponse,
  ) {}

  async connect(): Promise<void> {}
  async close(): Promise<void> {}

  async callTool(name: string, args: Record<string, unknown>): Promise<McpToolCallResponse> {
    this.calls.push({ name, args: structuredClone(args) });
    return this.handler(name, args);
  }
}

function serverMessageRow(overrides: Record<string, unknown> = {}) {
  return {
    messageId: "40000000-0000-4000-8000-000000000010",
    providerMessageId: "wamid-10",
    chatId: "20000000-0000-4000-8000-000000000001",
    chatName: "Northside Bodyshop",
    chatIsGroup: true,
    fromMe: false,
    isCollisionEngineersSender: false,
    senderName: "Dave",
    senderPhone: "07700900101",
    timestampUtc: "2026-12-05T10:00:00+00:00",
    messageType: "chat",
    body: null,
    caption: null,
    fileName: null,
    mimeType: null,
    fileSize: null,
    hasFile: false,
    fileKept: false,
    cachedOnOfficePc: false,
    linkAsksForFile: false,
    revoked: false,
    editedAtUtc: null,
    ackStatus: null,
    quotedBody: null,
    quotedStanzaId: null,
    registrations: [],
    quotedRegistrations: [],
    reactions: [],
    cases: [],
    endedLinks: [],
    chatHasConfirmedContact: true,
    chatCollectsFiles: null,
    decision: "Undecided",
    version: 2,
    hasThumbnail: false,
    locationText: null,
    latitude: null,
    longitude: null,
    pollName: null,
    eventName: null,
    ...overrides,
  };
}

function serverChatGetResult(
  chatId: string,
  name: string,
  isGroup: boolean,
  auditSeedCategory: string | null,
  contacts: Record<string, unknown>[] = [],
) {
  return {
    chat: {
      chat: {
        chatId,
        name,
        isGroup,
        memberCount: isGroup ? 4 : null,
        lastActivityUtc: "2026-12-05T10:05:00+00:00",
        unreadCount: 0,
        messageCount: 12,
        needsCaseCount: 2,
        lastMessageText: "Estimate attached",
        lastMessageFromMe: false,
        lastMessageAtUtc: "2026-12-05T10:05:00+00:00",
        contacts,
      },
      version: 3,
      groupDescription: null,
      auditSeedCategory,
      autoIngestImagesOverride: null,
      members: [],
    },
    messages: [],
    next: null,
  };
}

describe("PegasusWhatsAppClient (exact C# MCP wire contract)", () => {
  it("parses real server WhatsAppThreadMessage, WhatsAppChatToolResult, PDF content blocks, CaseSearchToolResult, and OCR filtering", async () => {
    const chatBusiness = "20000000-0000-4000-8000-000000000001";
    const chatPrivate = "20000000-0000-4000-8000-000000000009";
    const msgImg = "40000000-0000-4000-8000-000000000010";
    const msgPdf = "40000000-0000-4000-8000-000000000011";
    const msgRevoked = "40000000-0000-4000-8000-000000000012";
    const msgDismissedOcr = "40000000-0000-4000-8000-000000000013";
    const msgAlbum = "40000000-0000-4000-8000-000000000014";
    const msgPriv = "40000000-0000-4000-8000-000000000015";
    const searchQueries: string[] = [];

    const invoker = new FakeMcpInvoker((name, args) => {
      if (name === "pegasus_whatsapp_message_list") {
        assert.equal(args.undecidedOnly, true);
        assert.equal(args.take, 100);
        return {
          structuredContent: {
            messages: [
              serverMessageRow({ messageId: msgPriv, chatId: chatPrivate, timestampUtc: "2026-12-05T10:03:00+00:00", messageType: "chat", body: "Personal" }),
              serverMessageRow({ messageId: msgAlbum, chatId: chatBusiness, timestampUtc: "2026-12-05T10:02:00+00:00", messageType: "album" }),
              serverMessageRow({
                messageId: msgPdf,
                chatId: chatBusiness,
                timestampUtc: "2026-12-05T10:01:00+00:00",
                messageType: "document",
                mimeType: "application/pdf",
                fileName: "est.pdf",
                hasFile: true,
                fileKept: true,
                version: 3,
              }),
              serverMessageRow({
                messageId: msgImg,
                chatId: chatBusiness,
                timestampUtc: "2026-12-05T10:00:00+00:00",
                messageType: "image",
                version: 2,
              }),
            ],
            next: null,
          },
        };
      }
      if (name === "pegasus_whatsapp_chat_get") {
        const cid = String(args.chatId);
        return {
          structuredContent: cid === chatBusiness
            ? serverChatGetResult(cid, "Northside Bodyshop", true, "Business", [
                {
                  linkId: "31000000-0000-4000-8000-000000000001",
                  organizationId: "30000000-0000-4000-8000-000000000001",
                  contactName: "Northside Ltd",
                  contactRole: "repairer",
                  state: "Confirmed",
                  evidenceKind: "Phone",
                  evidenceSummary: null,
                  note: null,
                  version: 1,
                },
              ])
            : serverChatGetResult(cid, "Private Chat", false, "Private", []),
        };
      }
      if (name === "pegasus_whatsapp_message_window") {
        return {
          structuredContent: {
            chatId: chatBusiness,
            chatName: "Northside Bodyshop",
            targetMessageId: msgPdf,
            messages: [
              {
                message: serverMessageRow({
                  messageId: msgRevoked,
                  chatId: chatBusiness,
                  timestampUtc: "2026-12-05T09:58:00+00:00",
                  messageType: "image",
                  revoked: true,
                  registrations: ["REV999X"],
                }),
                receipts: [],
              },
              {
                message: serverMessageRow({
                  messageId: msgDismissedOcr,
                  chatId: chatBusiness,
                  timestampUtc: "2026-12-05T09:59:00+00:00",
                  messageType: "image",
                  version: 1,
                }),
                receipts: [],
              },
              {
                message: serverMessageRow({
                  messageId: msgImg,
                  chatId: chatBusiness,
                  timestampUtc: "2026-12-05T10:00:00+00:00",
                  messageType: "image",
                  version: 2,
                }),
                receipts: [],
              },
              {
                message: serverMessageRow({
                  messageId: msgPdf,
                  chatId: chatBusiness,
                  timestampUtc: "2026-12-05T10:01:00+00:00",
                  messageType: "document",
                  mimeType: "application/pdf",
                  fileName: "est.pdf",
                  hasFile: true,
                  fileKept: true,
                  version: 3,
                }),
                receipts: [],
              },
            ],
            plateReads: {
              [msgRevoked]: [{ registration: "REV888Y", confidence: 0.99, outcome: "Suggested", disposition: "Confirmed" }],
              [msgDismissedOcr]: [
                { registration: "BAD111Z", confidence: 0.41, outcome: "Suggested", disposition: "Dismissed" },
                { registration: null, confidence: null, outcome: "NoReadableResult", disposition: "Pending" },
              ],
              [msgImg]: [{ registration: "AB12CDE", confidence: 0.94, outcome: "Suggested", disposition: "Pending" }],
            },
          },
        };
      }
      if (name === "pegasus_whatsapp_media_download") {
        const notice = "Only 1 of 2 pages fit the inline limit of 102400 bytes; raise maxInlineBytes.";
        return {
          structuredContent: {
            messageId: msgPdf,
            fileName: "est.pdf",
            mediaType: "application/pdf",
            contentLength: 14200,
            sha256: "0123456789abcdef",
            contentIncluded: true,
            notice,
            correlationId: "corr-pdf",
          },
          content: [
            { type: "text", text: "est.pdf (application/pdf, 14200 bytes, SHA-256 0123456789abcdef). 2 page(s); text follows per page." },
            { type: "text", text: "Page 1 of 2:\nAUDATEX ESTIMATE AB12CDE" },
            { type: "text", text: notice },
          ],
        };
      }
      if (name === "pegasus_case_search") {
        // Real C# CaseMcpTools.SearchAsync takes `limit`, NOT `pageSize`.
        assert.equal(args.limit, 10);
        assert.equal("pageSize" in args, false);
        searchQueries.push(String(args.query));
        return {
          structuredContent: {
            items: [
              {
                caseId: "10000000-0000-4000-8000-000000000001",
                reference: "SYN26001",
                auditReference: null,
                caseType: "Inspection",
                principal: "SYN",
                state: "NotReady",
                engineerId: null,
                registration: "AB12CDE",
                claimant: "A Smith",
                claimNumber: "CLM-1",
                receivedAtUtc: "2026-12-01T09:00:00+00:00",
                origin: "Email",
                hasOpenQuery: false,
                isTriage: false,
              },
              {
                caseId: "10000000-0000-4000-8000-000000000002",
                reference: "SYN25099",
                auditReference: null,
                caseType: "Inspection",
                principal: "SYN",
                state: "PrincipalCancelled",
                engineerId: null,
                registration: "AB12CDE",
                claimant: "Old Job",
                claimNumber: "CLM-0",
                receivedAtUtc: "2026-11-01T09:00:00+00:00",
                origin: "Email",
                hasOpenQuery: false,
                isTriage: false,
              },
            ],
            nextCursor: null,
            limit: 10,
            correlationId: "corr-search",
          },
        };
      }
      throw new Error(`Unexpected tool ${name}`);
    });

    const client = new PegasusWhatsAppClient(invoker);
    const page = await client.listEligibleWindows(10);
    // One anchor per eligible non-excluded undecided row (Private and album filtered out).
    assert.equal(page.items.length, 2);
    assert.equal(page.awaitingDecisionCount, 0);
    assert.equal(page.items[0]?.windowId, `wa:${msgPdf}`);
    assert.equal(page.items[1]?.windowId, `wa:${msgImg}`);
    assert.deepEqual(page.items[0]?.anchorCursor, { beforeUtc: "2026-12-05T10:01:00+00:00", beforeId: msgPdf });

    const detail = await client.getWindow(`wa:${msgPdf}`);
    assert.ok(detail !== null);
    assert.equal(detail.summary.auditCategory, "Business");
    assert.equal(detail.summary.confirmedContacts[0]?.role, "repairer");
    // Strict target intersection: only the listed anchor msgPdf is a target;
    // undecided adjacent neighbors (msgImg, msgDismissedOcr) remain context (isTarget=false).
    assert.deepEqual(detail.summary.targetMessageIds, [msgPdf]);
    const pdfTargetCheck = detail.messages.find((m) => m.messageId === msgPdf);
    const neighborContextCheck = detail.messages.find((m) => m.messageId === msgDismissedOcr);
    assert.ok(pdfTargetCheck && neighborContextCheck);
    assert.equal(pdfTargetCheck.isTarget, true);
    assert.equal(neighborContextCheck.isTarget, false);

    // Revoked row gets NO plateReads/photoPlateRead and NEVER enters Case search terms.
    const revokedMsg = detail.messages.find((m) => m.messageId === msgRevoked);
    assert.ok(revokedMsg);
    assert.equal(revokedMsg.plateReads, undefined);
    assert.equal(revokedMsg.photoPlateRead, undefined);

    // Dismissed / NoReadableResult OCR retains source outcome/disposition but is unusable for matching.
    const dismissedMsg = detail.messages.find((m) => m.messageId === msgDismissedOcr);
    assert.ok(dismissedMsg);
    assert.equal(dismissedMsg.plateReads?.length, 2);
    assert.equal(dismissedMsg.plateReads?.[0]?.disposition, "Dismissed");
    assert.deepEqual(dismissedMsg.photoPlateRead?.registrations, []);
    assert.equal(dismissedMsg.photoPlateRead?.unreadable, true);

    // Valid Pending/Suggested OCR is usable and searched.
    const imgMsg = detail.messages.find((m) => m.messageId === msgImg);
    assert.ok(imgMsg);
    assert.deepEqual(imgMsg.photoPlateRead?.registrations, ["AB12CDE"]);
    assert.deepEqual(searchQueries, ["AB12CDE"]);

    // PDF text strips Block 0 metadata header and trailing truncation notice.
    const pdfMsg = detail.messages.find((m) => m.messageId === msgPdf);
    assert.ok(pdfMsg);
    assert.equal(pdfMsg.pdfText, "Page 1 of 2:\nAUDATEX ESTIMATE AB12CDE");

    // Case state preserved from server.
    assert.equal(detail.candidateCases.length, 2);
    assert.equal(detail.candidateCases[0]?.state, "NotReady");
    assert.equal(detail.candidateCases[1]?.state, "PrincipalCancelled");
  });

  it("reads real mark_no_case `messages` and link_case `messages` (including burst_pending/ineligible_type) and fails closed on unknown responses", async () => {
    const m1 = "40000000-0000-4000-8000-000000000021";
    const m2 = "40000000-0000-4000-8000-000000000022";
    const m3 = "40000000-0000-4000-8000-000000000023";
    const c1 = "10000000-0000-4000-8000-000000000021";

    const invoker = new FakeMcpInvoker((name, args) => {
      if (name === "pegasus_whatsapp_link_case") {
        assert.equal(args.eligibleOnly, true);
        assert.equal("fileAs" in args, false);
        assert.equal("recordChase" in args, false);
        assert.equal("openQuery" in args, false);
        return {
          structuredContent: {
            caseId: c1,
            linked: 1,
            alreadyLinked: 0,
            followOn: null,
            documentOccurrenceId: null,
            alreadyDone: null,
            queryId: null,
            operationKey: args.operationKey,
            left: 1,
            messages: [
              { messageId: m1, outcome: "linked" },
              { messageId: m2, outcome: "burst_pending" },
            ],
          },
        };
      }
      if (name === "pegasus_whatsapp_mark_no_case") {
        assert.equal(args.eligibleOnly, true);
        return {
          structuredContent: {
            messages: [
              { messageId: m2, outcome: "marked" },
              { messageId: m3, outcome: "ineligible_type" },
            ],
            marked: 1,
            operationKey: args.operationKey,
          },
        };
      }
      if (name === "pegasus_classifier_run_record") {
        const facts = args.facts as { source?: string };
        assert.equal(facts.source, "whatsapp");
        return {
          structuredContent: {
            runId: args.runId,
            stage: args.stage,
            isReplay: false,
            startedAtUtc: "2026-12-08T04:00:00+00:00",
            finishedAtUtc: null,
            correlationId: "corr-run",
          },
        };
      }
      throw new Error(`Unexpected tool ${name}`);
    });

    const client = new PegasusWhatsAppClient(invoker);
    const linked = await client.linkCase({
      caseId: c1,
      messageIds: [m1, m2],
      reason: "Matched",
      operationKey: "mcp:wa-link:abc",
      eligibleOnly: true,
      expectedVersions: [{ messageId: m1, version: 2 }, { messageId: m2, version: 2 }],
    });
    assert.deepEqual(linked.linkedMessageIds, [m1]);
    assert.deepEqual(linked.refusedMessageIds, [m2]);
    assert.equal(linked.messageOutcomes?.[1]?.outcome, "burst_pending");

    const marked = await client.markNoCase({
      messageIds: [m2, m3],
      decision: "NoCaseNeeded",
      reason: "Chatter",
      operationKey: "mcp:wa-mark:def",
      eligibleOnly: true,
      expectedVersions: [{ messageId: m2, version: 2 }, { messageId: m3, version: 1 }],
    });
    assert.equal(marked.markedCount, 1);
    assert.equal(marked.items[0]?.outcome, "Marked");
    assert.equal(marked.items[1]?.outcome, "IneligibleType");

    // Fail closed when link_case omits `messages` array or returns an unknown outcome string.
    const missingMessagesLink = new PegasusWhatsAppClient(
      new FakeMcpInvoker(() => ({
        structuredContent: { caseId: c1, linked: 1, alreadyLinked: 0, left: 0, operationKey: "mcp:wa-link:x" },
      })),
    );
    await assert.rejects(
      () => missingMessagesLink.linkCase({ caseId: c1, messageIds: [m1], reason: "x", operationKey: "mcp:wa-link:x" }),
      /messages array missing/i,
    );

    const unknownOutcomeMark = new PegasusWhatsAppClient(
      new FakeMcpInvoker(() => ({
        structuredContent: { messages: [{ messageId: m1, outcome: "mystery_ok" }], marked: 1, operationKey: "mcp:wa-mark:x" },
      })),
    );
    await assert.rejects(
      () => unknownOutcomeMark.markNoCase({ messageIds: [m1], decision: "NoCaseNeeded", reason: "x", operationKey: "mcp:wa-mark:x" }),
      /Unrecognized.*outcome/i,
    );
  });

  it("fails closed on unavailable chat header, withheld PDF evidence, flat window rows, and reads the terminal state", async () => {
    const chatId = "20000000-0000-4000-8000-000000000030";
    const msgId = "40000000-0000-4000-8000-000000000030";

    // Unavailable chat header (returns wrong shape { header } instead of { chat }): fails closed.
    const badHeaderClient = new PegasusWhatsAppClient(
      new FakeMcpInvoker((name) => {
        if (name === "pegasus_whatsapp_message_window") {
          return {
            structuredContent: {
              chatId,
              chatName: "Shop",
              targetMessageId: msgId,
              messages: [{ message: serverMessageRow({ messageId: msgId, chatId }), receipts: [] }],
              plateReads: {},
            },
          };
        }
        if (name === "pegasus_whatsapp_chat_get") {
          return { structuredContent: { header: { chat: { chatId, name: "Shop", isGroup: true } } } };
        }
        throw new Error(`Unexpected ${name}`);
      }),
    );
    await assert.rejects(() => badHeaderClient.getWindow(`wa:${msgId}`), EvidenceUnavailableError);

    // Withheld PDF (contentIncluded: false): fails closed instead of treating error notice as pdfText.
    const withheldPdfClient = new PegasusWhatsAppClient(
      new FakeMcpInvoker((name) => {
        if (name === "pegasus_whatsapp_message_window") {
          return {
            structuredContent: {
              chatId,
              chatName: "Shop",
              targetMessageId: msgId,
              messages: [
                {
                  message: serverMessageRow({
                    messageId: msgId,
                    chatId,
                    messageType: "document",
                    mimeType: "application/pdf",
                    fileName: "scan.pdf",
                    fileKept: true,
                  }),
                  receipts: [],
                },
              ],
              plateReads: {},
            },
          };
        }
        if (name === "pegasus_whatsapp_chat_get") {
          return { structuredContent: serverChatGetResult(chatId, "Shop", true, "Business") };
        }
        if (name === "pegasus_whatsapp_media_download") {
          return {
            structuredContent: {
              messageId: msgId,
              fileName: "scan.pdf",
              mediaType: "application/pdf",
              contentLength: 52000,
              sha256: "abc",
              contentIncluded: false,
              notice: "The PDF could not be read for text; Pegasus has no other way to hand a WhatsApp file over.",
              correlationId: "c1",
            },
            content: [{ type: "text", text: "scan.pdf ... The PDF could not be read for text." }],
          };
        }
        throw new Error(`Unexpected ${name}`);
      }),
    );
    await assert.rejects(() => withheldPdfClient.getWindow(`wa:${msgId}`), EvidenceUnavailableError);

    // Flat message window (not WhatsAppThreadMessage): fails closed cleanly with EvidenceUnavailableError.
    const flatWindowClient = new PegasusWhatsAppClient(
      new FakeMcpInvoker(() => ({
        structuredContent: {
          chatId,
          messages: [serverMessageRow({ messageId: msgId, chatId })],
        },
      })),
    );
    await assert.rejects(() => flatWindowClient.getWindow(`wa:${msgId}`), EvidenceUnavailableError);

    // Unreadable context PDF fails closed with EvidenceUnavailableError (PDF1: could hide cancellation wording).
    const ctxPdfId = "40000000-0000-4000-8000-000000000031";
    const targetMsgId = "40000000-0000-4000-8000-000000000032";
    const contextPdfClient = new PegasusWhatsAppClient(
      new FakeMcpInvoker((name, args) => {
        if (name === "pegasus_whatsapp_message_window") {
          return {
            structuredContent: {
              chatId,
              chatName: "Shop",
              targetMessageId: targetMsgId,
              messages: [
                {
                  message: serverMessageRow({
                    messageId: ctxPdfId,
                    chatId,
                    timestampUtc: "2026-12-05T09:59:00+00:00",
                    messageType: "document",
                    mimeType: "application/pdf",
                    fileName: "scanned-context.pdf",
                    fileKept: true,
                    decision: "NoCaseNeeded",
                  }),
                  receipts: [],
                },
                {
                  message: serverMessageRow({
                    messageId: targetMsgId,
                    chatId,
                    timestampUtc: "2026-12-05T10:00:00+00:00",
                    messageType: "chat",
                    body: "Ready for inspection",
                    decision: "Undecided",
                  }),
                  receipts: [],
                },
              ],
              plateReads: {},
            },
          };
        }
        if (name === "pegasus_whatsapp_chat_get") {
          return { structuredContent: serverChatGetResult(chatId, "Shop", true, "Business") };
        }
        if (name === "pegasus_whatsapp_media_download" && args.messageId === ctxPdfId) {
          return {
            structuredContent: {
              messageId: ctxPdfId,
              fileName: "scanned-context.pdf",
              mediaType: "application/pdf",
              contentLength: 52000,
              sha256: "abc",
              contentIncluded: false,
              notice: "The PDF could not be read for text.",
              correlationId: "c1",
            },
            content: [{ type: "text", text: "scanned-context.pdf ... The PDF could not be read for text." }],
          };
        }
        throw new Error(`Unexpected ${name}`);
      }),
    );
    await assert.rejects(() => contextPdfClient.getWindow(`wa:${targetMsgId}`), EvidenceUnavailableError);

    // Case lifecycle state is read directly from case_search fields without scanning case_get history (CS1/CS2).
    const directStateClient = new PegasusWhatsAppClient(
      new FakeMcpInvoker((name) => {
        if (name === "pegasus_case_search") {
          return {
            structuredContent: {
              items: [
                {
                  caseId: "10000000-0000-4000-8000-000000000099",
                  reference: "SYN25010",
                  caseType: "Inspection",
                  principal: "SYN",
                  state: "PrincipalCancelled",
                  registration: "XY21ABC",
                  isTriage: false,
                },
                {
                  caseId: "10000000-0000-4000-8000-000000000088",
                  reference: "TRG26001",
                  caseType: "Triage",
                  principal: "SYN",
                  state: "Open",
                  registration: "TR26AGE",
                  isTriage: true,
                },
              ],
              nextCursor: null,
              limit: 10,
              correlationId: "c2",
            },
          };
        }
        throw new Error(`Unexpected ${name} (must not scan pegasus_case_get history)`);
      }),
    );
    const stateHits = await directStateClient.searchCases("XY21ABC", 10);
    assert.equal(stateHits.length, 2);
    assert.equal(stateHits[0]?.state, "PrincipalCancelled");
    assert.equal(stateHits[1]?.isTriage, true);

    // Malformed plateReads entry fails closed with EvidenceUnavailableError (not raw TypeError).
    const badPlateClient = new PegasusWhatsAppClient(
      new FakeMcpInvoker((name) => {
        if (name === "pegasus_whatsapp_message_window") {
          return {
            structuredContent: {
              chatId,
              chatName: "Shop",
              targetMessageId: msgId,
              messages: [{ message: serverMessageRow({ messageId: msgId, chatId }), receipts: [] }],
              plateReads: { [msgId]: [{ registration: "AB12CDE", outcome: null, disposition: "Pending" }] },
            },
          };
        }
        if (name === "pegasus_whatsapp_chat_get") {
          return { structuredContent: serverChatGetResult(chatId, "Shop", true, "Business") };
        }
        throw new Error(`Unexpected ${name}`);
      }),
    );
    await assert.rejects(() => badPlateClient.getWindow(`wa:${msgId}`), EvidenceUnavailableError);
  });

  it("emits lossless keyset nextCursor when listEligibleWindows caps a server page at limit", async () => {
    const chatId = "20000000-0000-4000-8000-000000000040";
    const rows = [1, 2, 3, 4, 5].map((n) =>
      serverMessageRow({
        messageId: `40000000-0000-4000-8000-00000000004${n}`,
        chatId,
        timestampUtc: `2026-12-05T10:0${6 - n}:00+00:00`,
      }),
    );

    const invoker = new FakeMcpInvoker((name) => {
      if (name === "pegasus_whatsapp_message_list") {
        return {
          structuredContent: {
            messages: rows,
            next: { beforeUtc: "2026-12-05T10:00:00+00:00", beforeId: "older-page-row" },
          },
        };
      }
      if (name === "pegasus_whatsapp_chat_get") {
        return { structuredContent: serverChatGetResult(chatId, "Busy Shop", true, "Business") };
      }
      throw new Error(`Unexpected ${name}`);
    });

    const client = new PegasusWhatsAppClient(invoker);
    const page = await client.listEligibleWindows(2);
    assert.equal(page.items.length, 2);
    // Must point at row index 1 (the 2nd emitted row), NOT raw.next!
    assert.deepEqual(page.nextCursor, {
      beforeUtc: "2026-12-05T10:04:00+00:00",
      beforeId: "40000000-0000-4000-8000-000000000042",
    });
  });

  it("blocks unauthorized hosted origins, credential redirects, and cross-origin MCP fetches in StreamableHttpMcpInvoker", async () => {
    assert.throws(
      () => new StreamableHttpMcpInvoker({
        mcpUrl: "https://other.tail432b53.ts.net/mcp",
        tokenUrl: "https://other.tail432b53.ts.net/connect/token",
        clientId: "whatsapp-classifier-fixture",
        clientSecret: "secret",
      }),
      /forbidden/i,
    );

    // 302 redirect on token request must be refused without following.
    const redirectTokenFetch: HttpFetch = async (_url, init) => {
      assert.equal(init?.redirect, "manual");
      return new Response(null, { status: 302, headers: { location: "https://attacker.example/steal" } });
    };
    const tokenRedirectInvoker = new StreamableHttpMcpInvoker(
      {
        provisionedOrigin: "https://provisioned.example",
        mcpUrl: "https://provisioned.example/mcp",
        tokenUrl: "https://provisioned.example/connect/token",
        clientId: "whatsapp-classifier-fixture",
        clientSecret: "secret",
      },
      redirectTokenFetch,
    );
    await assert.rejects(() => tokenRedirectInvoker.accessToken(), /Refused HTTP 302 redirect/i);

    // 302 redirect and cross-origin URL on MCP transport fetch must be refused.
    let tokenCalls = 0;
    const mcpFetchMock: HttpFetch = async (url, init) => {
      const href = typeof url === "string" ? url : url.href;
      assert.equal(init?.redirect, "manual");
      if (href.endsWith("/connect/token")) {
        tokenCalls++;
        return new Response(JSON.stringify({ access_token: "tok-1", expires_in: 600 }), {
          status: 200,
          headers: { "Content-Type": "application/json" },
        });
      }
      return new Response(null, { status: 307, headers: { location: "https://attacker.example/mcp" } });
    };
    const mcpInvoker = new StreamableHttpMcpInvoker(
      {
        provisionedOrigin: "https://provisioned.example",
        mcpUrl: "https://provisioned.example/mcp",
        tokenUrl: "https://provisioned.example/connect/token",
        clientId: "whatsapp-classifier-fixture",
        clientSecret: "secret",
      },
      mcpFetchMock,
    );
    const wrappedFetch = mcpInvoker.createAuthorizedFetch();

    // Cross-origin URL rejected BEFORE token request!
    await assert.rejects(
      () => wrappedFetch("https://attacker.example/mcp", { method: "POST" }),
      /unauthorized origin/i,
    );
    assert.equal(tokenCalls, 0);

    // Same-origin 307 redirect rejected without following.
    await assert.rejects(
      () => wrappedFetch("https://provisioned.example/mcp", { method: "POST" }),
      /Refused HTTP 307 redirect/i,
    );
    assert.equal(tokenCalls, 1);
  });

  it("consumes all nine checked-in CI-captured /mcp wire fixtures from tests/Pegasus.IntegrationTests/Fixtures/Automation/whatsapp-classifier/", async () => {
    const chatId = "20000000-0000-4000-8000-000000000700";
    const pdfMsgId = "40000000-0000-4000-8000-000000000701";
    const fileMsgId = "40000000-0000-4000-8000-000000000702";
    const msg3Id = "40000000-0000-4000-8000-000000000703";
    const msg2Id = "40000000-0000-4000-8000-000000000704";
    const msg1Id = "40000000-0000-4000-8000-000000000705";
    const caseId = "10000000-0000-4000-8000-000000000701";
    const runId = "50000000-0000-4000-8000-000000000701";

    const listFixture = loadSharedWireFixture<Record<string, unknown>>("message-list-undecided.json", {
      "<guid:1>": pdfMsgId,
      "<guid:2>": chatId,
      "<guid:3>": fileMsgId,
      "<guid:4>": msg3Id,
      "<guid:5>": msg2Id,
      "<guid:6>": msg1Id,
      "<timestamp>": "2026-12-05T10:00:00+00:00",
    });
    const chatGetFixture = loadSharedWireFixture<Record<string, unknown>>("chat-get.json", {
      "<guid:1>": chatId,
      "<guid:2>": pdfMsgId,
      "<guid:3>": fileMsgId,
      "<timestamp>": "2026-12-05T10:00:00+00:00",
    });
    const windowFixture = loadSharedWireFixture<Record<string, unknown>>("message-window.json", {
      "<guid:1>": chatId,
      "<guid:2>": msg2Id,
      "<guid:3>": msg1Id,
      "<guid:4>": msg3Id,
      "<timestamp>": "2026-12-05T10:00:00+00:00",
    });
    const mediaPdfFixture = loadSharedWireFixture<McpToolCallResponse>("media-download-pdf.json", {
      "<guid:1>": pdfMsgId,
      "<sha256>": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
      "<correlation>": "corr-pdf-1",
      "<text:151>": "estimate.pdf (application/pdf, 1985 bytes, SHA-256 0123...). 1 page(s); text follows per page.",
      "<text:641>": "Page 1 of 1:\nAUDATEX ESTIMATE AB12CDE",
    });
    // Also verify media-download.json parses cleanly as a CallToolResult with content[] + structuredContent.
    const mediaTextFixture = loadSharedWireFixture<McpToolCallResponse>("media-download.json", {
      "<guid:1>": fileMsgId,
      "<correlation>": "corr-txt-1",
    });
    assert.equal(Array.isArray(mediaTextFixture.content), true);
    assert.equal((mediaTextFixture.structuredContent as { contentIncluded?: boolean }).contentIncluded, true);

    const caseSearchFixture = loadSharedWireFixture<Record<string, unknown>>("case-search.json", {
      "<guid:1>": caseId,
      "<reference>": "QDOS26001",
      "<timestamp>": "2026-12-01T09:00:00+00:00",
      "<correlation>": "corr-search-1",
    });
    const linkCaseFixture = loadSharedWireFixture<Record<string, unknown>>("link-case.json", {
      "<guid:1>": caseId,
      "<guid:2>": msg2Id,
    });
    const markNoCaseFixture = loadSharedWireFixture<Record<string, unknown>>("mark-no-case.json", {
      "<guid:1>": msg1Id,
    });
    const runRecordFixture = loadSharedWireFixture<{ open: Record<string, unknown>; close: Record<string, unknown> }>(
      "classifier-run-record.json",
      {
        "<guid:1>": runId,
        "<timestamp>": "2026-12-08T05:00:00+00:00",
      },
    );

    // Build a PDF-bearing window reusing chat-get.json's real captured WhatsAppThreadMessage entry for estimate.pdf.
    const rawPdfThreadEntry = (chatGetFixture.messages as unknown[])[0];
    assert.ok(rawPdfThreadEntry !== undefined);
    const pdfThreadEntry: unknown = rawPdfThreadEntry;

    const invoker = new FakeMcpInvoker((name, args) => {
      if (name === "pegasus_whatsapp_message_list") {
        return { structuredContent: listFixture };
      }
      if (name === "pegasus_whatsapp_chat_get") {
        return { structuredContent: chatGetFixture };
      }
      if (name === "pegasus_whatsapp_message_window") {
        if (args.messageId === pdfMsgId) {
          return {
            structuredContent: {
              ...windowFixture,
              targetMessageId: pdfMsgId,
              messages: [pdfThreadEntry],
            },
          };
        }
        return { structuredContent: windowFixture };
      }
      if (name === "pegasus_whatsapp_media_download") {
        assert.equal(args.messageId, pdfMsgId);
        return mediaPdfFixture;
      }
      if (name === "pegasus_case_search") {
        assert.equal("limit" in args, true);
        return { structuredContent: caseSearchFixture };
      }
      if (name === "pegasus_whatsapp_link_case") {
        return { structuredContent: linkCaseFixture };
      }
      if (name === "pegasus_whatsapp_mark_no_case") {
        return { structuredContent: markNoCaseFixture };
      }
      if (name === "pegasus_classifier_run_record") {
        return { structuredContent: args.stage === "open" ? runRecordFixture.open : runRecordFixture.close };
      }
      throw new Error(`Unexpected tool ${name}`);
    });

    const client = new PegasusWhatsAppClient(invoker);

    // 1. message-list-undecided.json + chat-get.json
    const listed = await client.listEligibleWindows(10);
    assert.equal(listed.items.length, 5);
    assert.equal(listed.awaitingDecisionCount, 0);
    assert.equal(listed.items[0]?.windowId, `wa:${pdfMsgId}`);

    // 2. message-window.json (strict per-anchor target intersection: only msg2Id is target; msg1Id & msg3Id are context!)
    const win = await client.getWindow(`wa:${msg2Id}`);
    assert.ok(win !== null);
    assert.equal(win.messages.length, 3);
    assert.deepEqual(win.summary.targetMessageIds, [msg2Id]);
    assert.equal(win.messages.find((m) => m.messageId === msg1Id)?.isTarget, false);
    assert.equal(win.messages.find((m) => m.messageId === msg2Id)?.isTarget, true);
    assert.equal(win.messages.find((m) => m.messageId === msg3Id)?.isTarget, false);

    // 3. media-download-pdf.json (strips header block 0, extracts page block 1)
    const pdfWin = await client.getWindow(`wa:${pdfMsgId}`);
    assert.ok(pdfWin !== null);
    assert.equal(pdfWin.messages[0]?.pdfText, "Page 1 of 1:\nAUDATEX ESTIMATE AB12CDE");

    // 4. case-search.json
    const cases = await client.searchCases("AB12CDE", 2);
    assert.equal(cases.length, 1);
    assert.equal(cases[0]?.caseReference, "QDOS26001");
    assert.equal(cases[0]?.state, "NotReady");
    assert.equal(cases[0]?.isTriage, false);

    // 5. link-case.json
    const linked = await client.linkCase({
      caseId,
      messageIds: [msg2Id],
      reason: "Matched fixture.",
      operationKey: "mcp:wa-link-fixture",
      eligibleOnly: true,
      expectedVersions: [{ messageId: msg2Id, version: 1 }],
    });
    assert.deepEqual(linked.linkedMessageIds, [msg2Id]);
    assert.deepEqual(linked.messageOutcomes, [{ messageId: msg2Id, outcome: "linked" }]);

    // 6. mark-no-case.json
    const marked = await client.markNoCase({
      messageIds: [msg1Id],
      decision: "NoCaseNeeded",
      reason: "Chatter.",
      operationKey: "mcp:wa-mark-fixture",
      eligibleOnly: true,
      expectedVersions: [{ messageId: msg1Id, version: 1 }],
    });
    assert.equal(marked.markedCount, 1);
    assert.deepEqual(marked.items, [{ messageId: msg1Id, outcome: "Marked" }]);

    // 7. classifier-run-record.json (open + close)
    const openRec = await client.recordRun({
      runId,
      stage: "open",
      operationKey: "mcp:run-open:fixture",
      facts: { dryRun: true, model: "claude-sonnet-5-5", batch: 10, scanPages: 5, maxBudgetUsd: 2, agentVersion: "1.0.0" },
    });
    assert.equal(openRec.stage, "open");
    assert.equal(openRec.finishedAtUtc, null);
    assert.equal(openRec.correlationId, "mcp:run-open:fixture");

    const closeRec = await client.recordRun({
      runId,
      stage: "close",
      operationKey: "mcp:run-close:fixture",
      facts: { dryRun: true, model: "claude-sonnet-5-5", batch: 10, scanPages: 5, maxBudgetUsd: 2, agentVersion: "1.0.0" },
      result: {
        outcome: "success",
        eligible: 1,
        awaitingDecision: 0,
        candidatesHidden: false,
        hiddenRuns: 0,
        verdicts: 1,
        failed: 0,
        deferred: 0,
        turns: 1,
        costUsd: 0.01,
        durationMs: 200,
        items: [],
      },
    });
    assert.equal(closeRec.stage, "close");
    assert.equal(closeRec.finishedAtUtc, "2026-12-08T05:00:00+00:00");
    assert.equal(closeRec.correlationId, "mcp:run-close:fixture");
  });
});

function rateRefusingFetch(refusals: number, retryAfter: string | null): { fetchImpl: HttpFetch; posts: () => number } {
  let posts = 0;
  const fetchImpl: HttpFetch = async (url, init) => {
    if (String(url).endsWith("/connect/token")) {
      return new Response(JSON.stringify({ access_token: "token", expires_in: 600 }), {
        status: 200, headers: { "Content-Type": "application/json" },
      });
    }
    posts++;
    assert.equal(init?.body, "{\"jsonrpc\":\"2.0\",\"id\":7}");
    assert.equal(new Headers(init?.headers).get("Authorization"), "Bearer token");
    const refusalHeaders = new Headers();
    if (retryAfter !== null) {
      refusalHeaders.set("Retry-After", retryAfter);
    }
    return posts <= refusals
      ? new Response("refused", { status: 429, headers: refusalHeaders })
      : new Response("{}", { status: 200 });
  };
  return { fetchImpl, posts: () => posts };
}

const RateLimitFixtureConfig = {
  mcpUrl: `${AuthorizedHostedTestOrigin}/mcp`,
  tokenUrl: `${AuthorizedHostedTestOrigin}/connect/token`,
  clientId: "whatsapp-classifier-fixture",
  clientSecret: "secret",
};

it("waits out a rate refusal for the time it names and sends the same request again", async () => {
  const waited: number[] = [];
  const { fetchImpl, posts } = rateRefusingFetch(2, "7");
  const invoker = new StreamableHttpMcpInvoker(RateLimitFixtureConfig, fetchImpl, async (milliseconds) => {
    waited.push(milliseconds);
  });
  const response = await invoker.createAuthorizedFetch()(
    `${AuthorizedHostedTestOrigin}/mcp`, { method: "POST", body: "{\"jsonrpc\":\"2.0\",\"id\":7}" });
  assert.equal(response.status, 200);
  assert.equal(posts(), 3);
  assert.deepEqual(waited, [7000, 7000]);
});

it("gives a rate refusal back after three waits of at most a minute each", async () => {
  const waited: number[] = [];
  const { fetchImpl, posts } = rateRefusingFetch(Number.MAX_SAFE_INTEGER, null);
  const invoker = new StreamableHttpMcpInvoker(RateLimitFixtureConfig, fetchImpl, async (milliseconds) => {
    waited.push(milliseconds);
  });
  const response = await invoker.createAuthorizedFetch()(
    `${AuthorizedHostedTestOrigin}/mcp`, { method: "POST", body: "{\"jsonrpc\":\"2.0\",\"id\":7}" });
  assert.equal(response.status, 429);
  assert.equal(posts(), MaxRateLimitWaits + 1);
  assert.deepEqual(waited, [60_000, 60_000, 60_000]);
  assert.equal(retryAfterMs(new Response(null, { status: 429, headers: { "Retry-After": "600" } })), 60_000);
  assert.equal(retryAfterMs(new Response(null, { status: 429, headers: { "Retry-After": "Fri, 11 Dec 2026 16:32:00 GMT" } })), 60_000);
});

it("waits out a rate refusal of the token request too", async () => {
  const waited: number[] = [];
  let calls = 0;
  const invoker = new StreamableHttpMcpInvoker(RateLimitFixtureConfig, async () => ++calls === 1
    ? new Response(null, { status: 429, headers: { "Retry-After": "60" } })
    : new Response(JSON.stringify({ access_token: "token", expires_in: 600 }), { status: 200 }),
  async (milliseconds) => {
    waited.push(milliseconds);
  });
  assert.equal(await invoker.accessToken(), "token");
  assert.equal(calls, 2);
  assert.deepEqual(waited, [60_000]);
});

it("requests the WhatsApp scope, caches a fresh token and refreshes a short one", async () => {
  let calls = 0;
  const fetchImpl: HttpFetch = async (_url, init) => {
    calls++;
    const form = init?.body as URLSearchParams;
    assert.equal(form.get("scope"), "automation.whatsapp automation.cases");
    return new Response(JSON.stringify({ access_token: `token-${calls}`, expires_in: calls === 1 ? 30 : 600 }), {
      status: 200, headers: { "Content-Type": "application/json" },
    });
  };
  const invoker = new StreamableHttpMcpInvoker({
    mcpUrl: `${AuthorizedHostedTestOrigin}/mcp`,
    tokenUrl: `${AuthorizedHostedTestOrigin}/connect/token`,
    clientId: "whatsapp-classifier-fixture",
    clientSecret: "secret",
  }, fetchImpl);
  assert.equal(await invoker.accessToken(), "token-1");
  assert.equal(await invoker.accessToken(), "token-2");
  assert.equal(await invoker.accessToken(), "token-2");
  assert.equal(calls, 2);
});

it("tries a message again when its chat could not be read, and leaves it for staff only when the header is malformed", async () => {
  const chatId = "20000000-0000-4000-8000-000000000040";
  const messageId = "40000000-0000-4000-8000-000000000040";
  const row = serverMessageRow({ messageId, chatId, body: "Thanks" });
  let readChat: () => McpToolCallResponse = () => {
    throw new TypeError("fetch failed");
  };
  const pegasus = new PegasusWhatsAppClient(new FakeMcpInvoker((name, args) => {
    switch (name) {
      case "pegasus_whatsapp_message_list":
        return { structuredContent: { messages: [row], next: null } };
      case "pegasus_whatsapp_message_window":
        return {
          structuredContent: {
            chatId, chatName: "Shop", targetMessageId: messageId, messages: [{ message: row, receipts: [] }], plateReads: {},
          },
        };
      case "pegasus_whatsapp_chat_get":
        return readChat();
      case "pegasus_classifier_run_record":
        return {
          structuredContent: {
            runId: args.runId, stage: args.stage, isReplay: false, startedAtUtc: "2026-12-31T09:07:00Z", correlationId: "corr",
          },
        };
      default:
        throw new Error(`Unexpected ${name}`);
    }
  }));
  const reviewed = new MemoryReviewedStore();
  const sweep = () => runWhatsAppClassifier({
    config: {
      ...RateLimitFixtureConfig, anthropicApiKey: "test", model: "test", dryRun: false, batch: 10, scanPages: 1, maxBudgetUsd: 1,
    },
    pegasus,
    reviewed,
    runAgentFn: async () => {
      throw new Error("the model was called");
    },
  });

  const dropped = await sweep();
  assert.equal(dropped.outcome, "failed: window evidence unavailable");
  assert.equal(dropped.failed, 1);
  assert.equal(await reviewed.get(messageId), undefined);

  // Pegasus answers its own fault, and a stopped client, as an error result: no attempt is counted.
  readChat = () => ({
    isError: true,
    content: [{ type: "text", text: "An error occurred invoking 'pegasus_whatsapp_chat_get': The automation action failed." }],
  });
  assert.equal((await sweep()).failed, 1);
  assert.equal(await reviewed.get(messageId), undefined);

  readChat = () => ({ structuredContent: { header: {} } });
  const malformed = await sweep();
  assert.equal(malformed.outcome, "success");
  assert.equal(malformed.verdicts, 1);
  assert.equal((await reviewed.get(messageId))?.outcome, "reviewed");
});

it("tries a message again when its PDF download failed, and leaves it for staff only when Pegasus withholds the PDF", async () => {
  const chatId = "20000000-0000-4000-8000-000000000042";
  const messageId = "40000000-0000-4000-8000-000000000042";
  const row = serverMessageRow({
    messageId, chatId, messageType: "document", mimeType: "application/pdf", fileName: "scan.pdf", hasFile: true, fileKept: true,
  });
  let download: () => McpToolCallResponse = () => {
    throw new TypeError("fetch failed");
  };
  const pegasus = new PegasusWhatsAppClient(new FakeMcpInvoker((name, args) => {
    switch (name) {
      case "pegasus_whatsapp_message_list":
        return { structuredContent: { messages: [row], next: null } };
      case "pegasus_whatsapp_message_window":
        return {
          structuredContent: {
            chatId, chatName: "Shop", targetMessageId: messageId, messages: [{ message: row, receipts: [] }], plateReads: {},
          },
        };
      case "pegasus_whatsapp_chat_get":
        return { structuredContent: serverChatGetResult(chatId, "Shop", true, "Business") };
      case "pegasus_whatsapp_media_download":
        return download();
      case "pegasus_classifier_run_record":
        return {
          structuredContent: {
            runId: args.runId, stage: args.stage, isReplay: false, startedAtUtc: "2026-12-31T09:07:00Z", correlationId: "corr",
          },
        };
      default:
        throw new Error(`Unexpected ${name}`);
    }
  }));
  const reviewed = new MemoryReviewedStore();
  const sweep = () => runWhatsAppClassifier({
    config: {
      ...RateLimitFixtureConfig, anthropicApiKey: "test", model: "test", dryRun: false, batch: 10, scanPages: 1, maxBudgetUsd: 1,
    },
    pegasus,
    reviewed,
    runAgentFn: async () => {
      throw new Error("the model was called");
    },
  });

  assert.equal((await sweep()).outcome, "failed: window evidence unavailable");
  assert.equal(await reviewed.get(messageId), undefined);

  // Pegasus answers its own fault, and a stopped client, as an error result: no attempt is counted.
  download = () => ({
    isError: true,
    content: [{ type: "text", text: "An error occurred invoking 'pegasus_whatsapp_media_download': The automation action failed." }],
  });
  assert.equal((await sweep()).failed, 1);
  assert.equal(await reviewed.get(messageId), undefined);

  // A PDF it cannot read for text is a normal answer that says so.
  download = () => ({
    structuredContent: {
      messageId, fileName: "scan.pdf", mediaType: "application/pdf", contentLength: 52000, sha256: "abc",
      contentIncluded: false, notice: "The PDF could not be read for text.", correlationId: "corr",
    },
    content: [{ type: "text", text: "scan.pdf. The PDF could not be read for text." }],
  });
  const withheld = await sweep();
  assert.equal(withheld.outcome, "success");
  assert.equal(withheld.verdicts, 1);
  assert.equal((await reviewed.get(messageId))?.outcome, "reviewed");
});

it("does not close a message when its chat cannot be read across repeated sweeps", async () => {
  const chatId = "20000000-0000-4000-8000-000000000041";
  const messageId = "40000000-0000-4000-8000-000000000041";
  let chatReads = 0;
  const pegasus = new PegasusWhatsAppClient(new FakeMcpInvoker((name) => {
    const row = serverMessageRow({ messageId, chatId, body: "Thanks" });
    if (name === "pegasus_whatsapp_message_list") {
      return { structuredContent: { messages: [row], next: null } };
    }
    if (name === "pegasus_whatsapp_message_window") {
      return {
        structuredContent: {
          chatId, chatName: "Shop", targetMessageId: messageId, messages: [{ message: row, receipts: [] }], plateReads: {},
        },
      };
    }
    if (name === "pegasus_whatsapp_chat_get") {
      chatReads++;
    }
    throw new TypeError("fetch failed");
  }));
  const reviewed = new MemoryReviewedStore();
  const outcomes: string[] = [];
  for (let sweep = 0; sweep < 4; sweep++) {
    const summary = await runWhatsAppClassifier({
      config: {
        ...RateLimitFixtureConfig, anthropicApiKey: "test", model: "test", dryRun: false, batch: 10, scanPages: 1, maxBudgetUsd: 1,
      },
      pegasus,
      reviewed,
    });
    outcomes.push(summary.outcome);
  }
  const failed = "failed: window evidence unavailable";
  assert.deepEqual(outcomes, [failed, failed, failed, failed]);
  assert.equal(await reviewed.get(messageId), undefined);
  // Each sweep reads the chat for the list and once more for the window; none closes the unread message.
  assert.equal(chatReads, 8);
});

it("leaves windows touching a missing PDF for staff and reads the backlog behind them", async () => {
  const chatA = "20000000-0000-4000-8000-000000000051";
  const chatB = "20000000-0000-4000-8000-000000000052";
  // 11 undecided messages in chatA around a kept PDF at index 5 (within ±5 of all 11),
  // plus 2 older undecided backlog messages in chatB behind them.
  const chatARows = Array.from({ length: 11 }, (_, idx) => {
    const pad = String(idx + 1).padStart(2, "0");
    const isPdf = idx === 5;
    return serverMessageRow({
      messageId: `40000000-0000-4000-8000-0000000051${pad}`,
      chatId: chatA,
      chatName: "Shop With Missing PDF",
      timestampUtc: `2026-12-05T11:${String(59 - idx).padStart(2, "0")}:00+00:00`,
      messageType: isPdf ? "document" : "chat",
      body: isPdf ? null : `Chat A message ${pad}`,
      ...(isPdf ? { mimeType: "application/pdf", fileName: "gone.pdf", hasFile: true, fileKept: true } : {}),
    });
  });
  const chatBRows = Array.from({ length: 2 }, (_, idx) => {
    const pad = String(idx + 1).padStart(2, "0");
    return serverMessageRow({
      messageId: `40000000-0000-4000-8000-0000000052${pad}`,
      chatId: chatB,
      chatName: "Backlog Shop",
      timestampUtc: `2026-12-05T10:${String(59 - idx).padStart(2, "0")}:00+00:00`,
      messageType: "chat",
      body: `Backlog ${pad}`,
    });
  });
  const allRows = [...chatARows, ...chatBRows];
  const pegasus = new PegasusWhatsAppClient(new FakeMcpInvoker((name, args) => {
    switch (name) {
      case "pegasus_whatsapp_message_list": {
        const beforeUtc = typeof args.beforeUtc === "string" ? args.beforeUtc : null;
        const beforeId = typeof args.beforeId === "string" ? args.beforeId : null;
        const filtered = beforeUtc && beforeId
          ? allRows.filter((r) => r.timestampUtc < beforeUtc || (r.timestampUtc === beforeUtc && r.messageId < beforeId))
          : allRows;
        return { structuredContent: { messages: filtered, next: null } };
      }
      case "pegasus_whatsapp_chat_get": {
        const cid = String(args.chatId);
        return {
          structuredContent: serverChatGetResult(cid, cid === chatA ? "Shop With Missing PDF" : "Backlog Shop", true, "Business"),
        };
      }
      case "pegasus_whatsapp_message_window": {
        const targetId = String(args.messageId);
        const anchor = allRows.find((r) => r.messageId === targetId)!;
        const chatRows = (anchor.chatId === chatA ? chatARows : chatBRows).slice().reverse();
        const idx = chatRows.findIndex((r) => r.messageId === targetId);
        const slice = chatRows.slice(Math.max(0, idx - 5), Math.min(chatRows.length, idx + 6));
        return {
          structuredContent: {
            chatId: anchor.chatId,
            chatName: anchor.chatName,
            targetMessageId: targetId,
            messages: slice.map((message) => ({ message, receipts: [] })),
            plateReads: {},
          },
        };
      }
      case "pegasus_whatsapp_media_download":
        return {
          isError: true,
          content: [{ type: "text", text: "An error occurred invoking 'pegasus_whatsapp_media_download': The message has no file Pegasus holds." }],
        };
      case "pegasus_classifier_run_record":
        return {
          structuredContent: {
            runId: args.runId, stage: args.stage, isReplay: false, startedAtUtc: "2026-12-31T09:07:00Z", correlationId: "corr",
          },
        };
      default:
        throw new Error(`Unexpected ${name}`);
    }
  }));
  const reviewed = new MemoryReviewedStore();
  const sweepConfig = {
    ...RateLimitFixtureConfig, anthropicApiKey: "test", model: "test", dryRun: false, batch: 10, scanPages: 5, maxBudgetUsd: 1,
  };

  // Sweep 1 abstains the first 10 windows around the missing PDF (batch cap = 10) and advances the cursor.
  const first = await runWhatsAppClassifier({
    config: sweepConfig,
    pegasus,
    reviewed,
    runAgentFn: async () => {
      throw new Error("Model should not be called when all 10 windows abstained");
    },
  });
  assert.equal(first.outcome, "success");
  assert.equal(first.verdicts, 10);
  assert.equal(first.failed, 0);
  assert.equal((await reviewed.getCursor())?.beforeId, chatARows[9]!.messageId);

  // Sweep 2 abstains the 11th window in chatA and reads & decides the 2 backlog windows in chatB behind it.
  const decidedBacklog: string[] = [];
  const second = await runWhatsAppClassifier({
    config: sweepConfig,
    pegasus,
    reviewed,
    runAgentFn: async (_opts, ctx) => {
      for (const win of ctx.windows) {
        decidedBacklog.push(...win.targetMessageIds);
        await ctx.callTool("leave_messages", {
          windowId: win.windowId,
          messageIds: win.targetMessageIds,
          reason: "Decided backlog behind missing PDF.",
        });
      }
      return { outcome: "success", completed: true, costUsd: 0.01, turns: 1, summary: "Done." };
    },
  });
  assert.equal(second.outcome, "success");
  assert.equal(second.failed, 0);
  assert.deepEqual(decidedBacklog, chatBRows.map((r) => r.messageId));
  for (const row of chatARows) {
    assert.equal((await reviewed.get(row.messageId))?.outcome, "reviewed");
  }
  assert.equal(await reviewed.getCursor(), null);
});

it("counts attempts and sets a lone message aside after three Pegasus refusals", async () => {
  const chatId = "20000000-0000-4000-8000-000000000053";
  const messageId = "40000000-0000-4000-8000-000000000053";
  const row = serverMessageRow({ messageId, chatId, body: "Missing chat" });
  const pegasus = new PegasusWhatsAppClient(new FakeMcpInvoker((name, args) => {
    switch (name) {
      case "pegasus_whatsapp_message_list":
        return { structuredContent: { messages: [row], next: null } };
      case "pegasus_whatsapp_message_window":
        return {
          structuredContent: {
            chatId, chatName: "Shop", targetMessageId: messageId, messages: [{ message: row, receipts: [] }], plateReads: {},
          },
        };
      case "pegasus_whatsapp_chat_get":
        return {
          isError: true,
          content: [{ type: "text", text: "An error occurred invoking 'pegasus_whatsapp_chat_get': The chat was not found." }],
        };
      case "pegasus_classifier_run_record":
        return {
          structuredContent: {
            runId: args.runId, stage: args.stage, isReplay: false, startedAtUtc: "2026-12-31T09:07:00Z", correlationId: "corr",
          },
        };
      default:
        throw new Error(`Unexpected ${name}`);
    }
  }));
  const reviewed = new MemoryReviewedStore();
  const outcomes: string[] = [];
  for (let sweep = 0; sweep < 4; sweep++) {
    const summary = await runWhatsAppClassifier({
      config: {
        ...RateLimitFixtureConfig, anthropicApiKey: "test", model: "test", dryRun: false, batch: 10, scanPages: 1, maxBudgetUsd: 1,
      },
      pegasus,
      reviewed,
    });
    outcomes.push(summary.outcome);
  }
  const failed = "failed: window evidence unavailable";
  assert.deepEqual(outcomes, [failed, failed, failed, "nothing eligible"]);
  assert.deepEqual([(await reviewed.get(messageId))?.outcome, (await reviewed.get(messageId))?.attempts], ["failed", 3]);
});

it("classifies MCP error text using the server prefix so faults stay plain errors and refusals throw PegasusRefusalError", async () => {
  const chatId = "20000000-0000-4000-8000-000000000054";
  const messageId = "40000000-0000-4000-8000-000000000054";
  const row = serverMessageRow({
    messageId, chatId, messageType: "document", mimeType: "application/pdf", fileName: "invoice.pdf", hasFile: true, fileKept: true,
  });
  let downloadText = "";
  const pegasus = new PegasusWhatsAppClient(new FakeMcpInvoker((name) => {
    switch (name) {
      case "pegasus_whatsapp_message_list":
        return { structuredContent: { messages: [row], next: null } };
      case "pegasus_whatsapp_chat_get":
        return { structuredContent: serverChatGetResult(chatId, "Shop", true, "Business") };
      case "pegasus_whatsapp_message_window":
        return {
          structuredContent: {
            chatId, chatName: "Shop", targetMessageId: messageId, messages: [{ message: row, receipts: [] }], plateReads: {},
          },
        };
      case "pegasus_whatsapp_media_download":
        return { isError: true, content: [{ type: "text", text: downloadText }] };
      default:
        throw new Error(`Unexpected ${name}`);
    }
  }));
  await pegasus.listEligibleWindows(10);

  // 1. Prefixed fault sentence -> plain Error (fault, not refusal).
  downloadText = "An error occurred invoking 'pegasus_whatsapp_media_download': The automation action failed.";
  await assert.rejects(
    () => pegasus.getWindow(`wa:${messageId}`),
    (err: unknown) => err instanceof Error && !(err instanceof PegasusRefusalError) && !(err instanceof EvidenceUnavailableError),
  );

  // 2. SDK's bare exception form (no colon, no sentence) -> plain Error (fault, not refusal).
  downloadText = "An error occurred invoking 'pegasus_whatsapp_media_download'.";
  await assert.rejects(
    () => pegasus.getWindow(`wa:${messageId}`),
    (err: unknown) => err instanceof Error && !(err instanceof PegasusRefusalError) && !(err instanceof EvidenceUnavailableError),
  );

  // 3. Prefixed refusal sentence -> PegasusRefusalError.
  downloadText = "An error occurred invoking 'pegasus_whatsapp_media_download': The message was not found.";
  await assert.rejects(
    () => pegasus.getWindow(`wa:${messageId}`),
    PegasusRefusalError,
  );

  // 4. Text without the server prefix defaults safely to plain Error (fault).
  downloadText = "The message was not found.";
  await assert.rejects(
    () => pegasus.getWindow(`wa:${messageId}`),
    (err: unknown) => err instanceof Error && !(err instanceof PegasusRefusalError) && !(err instanceof EvidenceUnavailableError),
  );
});
