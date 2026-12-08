import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { AuthorizedHostedTestOrigin } from "../src/config.js";
import {
  EvidenceUnavailableError,
  PegasusWhatsAppClient,
  StreamableHttpMcpInvoker,
  type HttpFetch,
  type McpToolCallResponse,
  type McpToolInvoker,
} from "../src/pegasus-mcp.js";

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
        const notice = "Only 1 of 2 pages fit the inline limit of 102400 characters; raise maxInlineBytes or fetch contentUrl.";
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
            { type: "text", text: "est.pdf (application/pdf, 14200 bytes, SHA-256 0123456789abcdef). 2 page(s); text follows per page. The PDF itself is at contentUrl." },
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
                archived: false,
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
                archived: true,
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

    // Case archive state preserved from server.
    assert.equal(detail.candidateCases.length, 2);
    assert.equal(detail.candidateCases[0]?.archived, false);
    assert.equal(detail.candidateCases[1]?.archived, true);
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

  it("fails closed on unavailable chat header, withheld PDF evidence, flat window rows, and checks terminal archive history", async () => {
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
              notice: "The PDF could not be read for text; fetch contentUrl with this bearer token.",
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

    // Unreadable or over-count context PDF reports pdfStatus="unreadable" with pdfText=null without aborting the window (PDF1).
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
    const ctxWindow = await contextPdfClient.getWindow(`wa:${targetMsgId}`);
    assert.ok(ctxWindow !== null);
    assert.deepEqual(ctxWindow.summary.targetMessageIds, [targetMsgId]);
    const ctxMsg = ctxWindow.messages.find((m) => m.messageId === ctxPdfId);
    assert.ok(ctxMsg);
    assert.equal(ctxMsg.pdfStatus, "unreadable");
    assert.equal(ctxMsg.pdfText, null);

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
                  archived: false,
                  isTriage: false,
                },
                {
                  caseId: "10000000-0000-4000-8000-000000000088",
                  reference: "TRG26001",
                  caseType: "Triage",
                  principal: "SYN",
                  state: "Open",
                  registration: "TR26AGE",
                  archived: false,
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
    assert.equal(stateHits[0]?.archived, false);
    assert.equal(stateHits[1]?.isTriage, true);
    assert.equal(stateHits[1]?.archived, false);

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
        clientId: "pegasus-automation",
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
        mcpUrl: `${AuthorizedHostedTestOrigin}/mcp`,
        tokenUrl: `${AuthorizedHostedTestOrigin}/connect/token`,
        clientId: "pegasus-automation",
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
        mcpUrl: `${AuthorizedHostedTestOrigin}/mcp`,
        tokenUrl: `${AuthorizedHostedTestOrigin}/connect/token`,
        clientId: "pegasus-automation",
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
      () => wrappedFetch(`${AuthorizedHostedTestOrigin}/mcp`, { method: "POST" }),
      /Refused HTTP 307 redirect/i,
    );
    assert.equal(tokenCalls, 1);
  });
});
