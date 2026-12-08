import assert from "node:assert/strict";
import { describe, it } from "node:test";
import {
  PegasusWhatsAppClient,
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

describe("PegasusWhatsAppClient (PR 04 wire contract)", () => {
  it("lists undecided windows with undecidedOnly=true, filters ineligible types/chats, and hydrates plateReads, PDF text, and candidateCases", async () => {
    const chatBusiness = "20000000-0000-4000-8000-000000000001";
    const chatPrivate = "20000000-0000-4000-8000-000000000009";
    const msgImg = "40000000-0000-4000-8000-000000000010";
    const msgPdf = "40000000-0000-4000-8000-000000000011";
    const msgAlbum = "40000000-0000-4000-8000-000000000012";
    const msgNotice = "40000000-0000-4000-8000-000000000013";
    const msgPriv = "40000000-0000-4000-8000-000000000014";

    const invoker = new FakeMcpInvoker((name, args) => {
      if (name === "pegasus_whatsapp_message_list") {
        assert.equal(args.undecidedOnly, true);
        return {
          structuredContent: {
            messages: [
              { messageId: msgImg, chatId: chatBusiness, timestampUtc: "2026-12-05T10:00:00Z", messageType: "image", decision: "Undecided", version: 2, registrations: [] },
              { messageId: msgPdf, chatId: chatBusiness, timestampUtc: "2026-12-05T10:01:00Z", messageType: "document", mimeType: "application/pdf", fileName: "est.pdf", fileKept: true, decision: "Undecided", version: 3, registrations: [] },
              { messageId: msgAlbum, chatId: chatBusiness, timestampUtc: "2026-12-05T10:00:00Z", messageType: "album", decision: "Undecided", version: 1 },
              { messageId: msgNotice, chatId: chatBusiness, timestampUtc: "2026-12-05T10:02:00Z", messageType: "message_history_notice", decision: "Undecided", version: 1 },
              { messageId: msgPriv, chatId: chatPrivate, timestampUtc: "2026-12-05T10:03:00Z", messageType: "chat", decision: "Undecided", version: 1 },
            ],
            next: { beforeUtc: "2026-12-05T09:59:00Z", beforeId: msgImg },
          },
        };
      }
      if (name === "pegasus_whatsapp_chat_get") {
        const cid = String(args.chatId);
        return {
          structuredContent: {
            header: {
              chat: {
                chatId: cid,
                name: cid === chatBusiness ? "Northside Bodyshop" : "Private Chat",
                isGroup: cid === chatBusiness,
                contacts: cid === chatBusiness
                  ? [{ organizationId: "30000000-0000-4000-8000-000000000001", contactName: "Northside Ltd", contactRole: "repairer", state: "Confirmed" }]
                  : [],
              },
              auditSeedCategory: cid === chatBusiness ? "Business" : "Private",
            },
          },
        };
      }
      if (name === "pegasus_whatsapp_message_window") {
        return {
          structuredContent: {
            chatId: chatBusiness,
            messages: [
              { messageId: msgImg, chatId: chatBusiness, timestampUtc: "2026-12-05T10:00:00Z", messageType: "image", decision: "Undecided", version: 2, registrations: [] },
              { messageId: msgPdf, chatId: chatBusiness, timestampUtc: "2026-12-05T10:01:00Z", messageType: "document", mimeType: "application/pdf", fileName: "est.pdf", fileKept: true, decision: "Undecided", version: 3, registrations: [] },
            ],
            plateReads: {
              [msgImg]: [{ registration: "AB12CDE", confidence: 0.94, outcome: "Suggested", disposition: "Pending" }],
            },
          },
        };
      }
      if (name === "pegasus_whatsapp_media_download") {
        return { structuredContent: { text: "AUDATEX ESTIMATE AB12CDE" } };
      }
      if (name === "pegasus_case_search") {
        return {
          structuredContent: {
            items: [
              { caseId: "10000000-0000-4000-8000-000000000001", reference: "SYN26001", registration: "AB12CDE", state: "NotReady" },
            ],
          },
        };
      }
      throw new Error(`Unexpected tool ${name}`);
    });

    const client = new PegasusWhatsAppClient(invoker);
    const page = await client.listEligibleWindows(10);
    assert.equal(page.items.length, 1);
    assert.equal(page.items[0]?.windowId, `wa:${msgPdf}`);
    assert.deepEqual(page.items[0]?.targetMessageIds, [msgImg, msgPdf]);
    assert.ok(page.nextCursor !== null);

    const detail = await client.getWindow(`wa:${msgPdf}`);
    assert.ok(detail !== null);
    assert.equal(detail.summary.confirmedContacts[0]?.role, "repairer");
    assert.deepEqual(detail.messages[0]?.photoPlateRead?.registrations, ["AB12CDE"]);
    assert.equal(detail.messages[0]?.version, 2);
    assert.equal(detail.messages[1]?.pdfText, "AUDATEX ESTIMATE AB12CDE");
    assert.equal(detail.candidateCases[0]?.caseReference, "SYN26001");
  });

  it("sends eligibleOnly, expectedVersions, no follow-ons, and facts.source=whatsapp on writes and run records", async () => {
    const invoker = new FakeMcpInvoker((name, args) => {
      if (name === "pegasus_whatsapp_link_case") {
        assert.equal(args.eligibleOnly, true);
        assert.equal("fileAs" in args, false);
        assert.equal("recordChase" in args, false);
        assert.equal("openQuery" in args, false);
        assert.deepEqual(args.expectedVersions, [{ messageId: "m-1", version: 2 }]);
        return {
          structuredContent: {
            caseId: "c-1",
            caseReference: "SYN26001",
            replayed: false,
            operationKey: args.operationKey,
            messages: [{ messageId: "m-1", outcome: "linked" }],
          },
        };
      }
      if (name === "pegasus_whatsapp_mark_no_case") {
        assert.equal(args.eligibleOnly, true);
        assert.deepEqual(args.expectedVersions, [{ messageId: "m-2", version: 4 }]);
        return {
          structuredContent: {
            items: [{ messageId: "m-2", outcome: "rule_points_elsewhere" }],
            marked: 0,
            replayed: false,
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
            startedAtUtc: "2026-12-08T04:00:00Z",
            finishedAtUtc: null,
            correlationId: "corr-1",
          },
        };
      }
      throw new Error(`Unexpected tool ${name}`);
    });

    const client = new PegasusWhatsAppClient(invoker);
    const linked = await client.linkCase({
      caseId: "c-1",
      messageIds: ["m-1"],
      reason: "Matched",
      operationKey: "mcp:wa-link:abc",
      eligibleOnly: true,
      expectedVersions: [{ messageId: "m-1", version: 2 }],
    });
    assert.deepEqual(linked.linkedMessageIds, ["m-1"]);

    const marked = await client.markNoCase({
      messageIds: ["m-2"],
      decision: "NoCaseNeeded",
      reason: "Chatter",
      operationKey: "mcp:wa-mark:def",
      eligibleOnly: true,
      expectedVersions: [{ messageId: "m-2", version: 4 }],
    });
    assert.equal(marked.markedCount, 0);
    assert.equal(marked.items[0]?.outcome, "RulePointsElsewhere");

    const recorded = await client.recordRun({
      runId: "r-1",
      stage: "open",
      operationKey: "mcp:wa-run-open:r1",
      facts: { dryRun: true, model: "claude-sonnet-5-5", batch: 10, scanPages: 5, maxBudgetUsd: 2, agentVersion: "1.0.0" },
    });
    assert.equal(recorded.stage, "open");
  });
});
