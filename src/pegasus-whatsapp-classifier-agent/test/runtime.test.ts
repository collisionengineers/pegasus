import assert from "node:assert/strict";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { describe, it } from "node:test";
import { AuthorizedHostedTestOrigin, type WhatsAppClassifierConfig } from "../src/config.js";
import type {
  RunRecord,
  RunRecorded,
  WhatsAppCandidateCase,
  WhatsAppClassifierPegasus,
  WhatsAppEligibleWindowPage,
  WhatsAppLinkCaseArgs,
  WhatsAppLinkCaseResult,
  WhatsAppMarkNoCaseArgs,
  WhatsAppMarkNoCaseResult,
  WhatsAppWindowDetail,
  WhatsAppWindowMessage,
  WhatsAppWindowSummary,
} from "../src/contract.js";
import { FixtureWhatsAppPegasus, parseReplayFixture, type ReplayFixture } from "../src/fixture.js";
import {
  EvidenceUnavailableError,
  PegasusUnavailableError,
} from "../src/pegasus-mcp.js";
import {
  FileReviewedStore,
  MemoryReviewedStore,
  messageFingerprint,
  reviewedAt,
} from "../src/reviewed.js";
import { collectWindowBatch, runWhatsAppClassifier } from "../src/run.js";
import { agentVersion, buildRunItems, exitCodeForOutcome, newOutcomes, NoVerdict } from "../src/runs.js";
import { createWhatsAppClassifierTools } from "../src/tools.js";

function loadSyntheticFixture(): ReplayFixture {
  const path = resolve(process.cwd(), "fixtures/synthetic-smoke.json");
  return parseReplayFixture(JSON.parse(readFileSync(path, "utf8")));
}

function testConfig(overrides: Partial<WhatsAppClassifierConfig> = {}): WhatsAppClassifierConfig {
  return {
    anthropicApiKey: "sk-ant-test",
    mcpUrl: `${AuthorizedHostedTestOrigin}/mcp`,
    tokenUrl: `${AuthorizedHostedTestOrigin}/connect/token`,
    clientId: "whatsapp-classifier-fixture",
    clientSecret: "secret",
    model: "claude-sonnet-5-5",
    dryRun: true,
    batch: 10,
    scanPages: 5,
    maxBudgetUsd: 2,
    ...overrides,
  };
}

interface SyntheticStreamRow {
  messageId: string;
  chatId: string;
  chatName: string;
  timestampUtc: string;
  body: string;
  version: number;
  decided?: boolean;
  /** Simulates a fresh/rule-held undecided neighbor excluded from server undecidedOnly list. */
  heldByServerQueue?: boolean;
  failHydration?: boolean;
}

/**
 * In-memory keyset-paginated WhatsApp stream matching the real server's
 * (timestampUtc DESC, messageId DESC) ordering and ±5 message window reads.
 */
class KeysetStreamPegasus implements WhatsAppClassifierPegasus {
  readonly runRecords: RunRecord[] = [];
  readonly writtenIds: string[] = [];
  listCalls = 0;
  getWindowCalls = 0;

  constructor(
    readonly rows: SyntheticStreamRow[],
    private readonly pageSize = 100,
  ) {}

  private sortedUndecided(): SyntheticStreamRow[] {
    return this.rows
      .filter((r) => !r.decided && !r.heldByServerQueue)
      .sort((a, b) => b.timestampUtc.localeCompare(a.timestampUtc) || b.messageId.localeCompare(a.messageId));
  }

  async listEligibleWindows(
    limit = 100,
    cursor?: { beforeUtc: string; beforeId: string } | null,
  ): Promise<WhatsAppEligibleWindowPage> {
    this.listCalls++;
    const all = this.sortedUndecided();
    const filtered = cursor
      ? all.filter(
          (r) =>
            r.timestampUtc < cursor.beforeUtc
            || (r.timestampUtc === cursor.beforeUtc && r.messageId < cursor.beforeId),
        )
      : all;

    const take = Math.min(this.pageSize, Math.max(1, limit));
    const pageRows = filtered.slice(0, take);
    const hasMore = filtered.length > pageRows.length;
    const lastRow = pageRows[pageRows.length - 1];

    const items: WhatsAppWindowSummary[] = pageRows.map((row) => ({
      windowId: `wa:${row.messageId}`,
      chatId: row.chatId,
      chatName: row.chatName,
      chatIsGroup: true,
      auditCategory: "Business",
      confirmedContacts: [],
      targetMessageIds: [row.messageId],
      messageCount: 1,
      latestTargetUtc: row.timestampUtc,
      anchorCursor: { beforeUtc: row.timestampUtc, beforeId: row.messageId },
      anchorFingerprint: messageFingerprint({
        messageId: row.messageId,
        version: row.version,
        triageDisposition: "Undecided",
        linkedCaseIds: [],
        endedCaseIds: [],
        revoked: false,
      }),
    }));

    return {
      items,
      awaitingDecisionCount: all.length,
      nextCursor: hasMore && lastRow ? { beforeUtc: lastRow.timestampUtc, beforeId: lastRow.messageId } : null,
    };
  }

  async getWindow(windowId: string): Promise<WhatsAppWindowDetail | null> {
    this.getWindowCalls++;
    const anchorId = windowId.startsWith("wa:") ? windowId.slice(3) : windowId;
    const anchor = this.rows.find((r) => r.messageId === anchorId);
    if (!anchor) {
      return null;
    }
    if (anchor.failHydration) {
      throw new EvidenceUnavailableError(`PDF text unavailable for message ${anchor.messageId}`);
    }

    // Oldest-first chat history, ±5 around anchor (matching server WindowAsync).
    const chatRows = this.rows
      .filter((r) => r.chatId === anchor.chatId)
      .sort((a, b) => a.timestampUtc.localeCompare(b.timestampUtc) || a.messageId.localeCompare(b.messageId));
    const idx = chatRows.findIndex((r) => r.messageId === anchorId);
    const slice = chatRows.slice(Math.max(0, idx - 5), Math.min(chatRows.length, idx + 6));

    const messages: WhatsAppWindowMessage[] = slice.map((r) => ({
      messageId: r.messageId,
      version: r.version,
      timestampUtc: r.timestampUtc,
      fromMe: false,
      isCollisionEngineersSender: false,
      senderName: "Workshop",
      senderPhone: "07700900101",
      messageType: "chat",
      body: r.body,
      caption: null,
      fileName: null,
      mimeType: null,
      revoked: false,
      triageDisposition: r.decided ? "NoCaseNeeded" : "Undecided",
      linkedCaseIds: [],
      endedCaseIds: [],
      registrations: [],
      quotedRegistrations: [],
      quotedStanzaId: null,
      quotedBody: null,
      isTarget: !r.decided,
    }));

    const targets = messages.filter((m) => m.isTarget).map((m) => m.messageId);
    return {
      summary: {
        windowId,
        chatId: anchor.chatId,
        chatName: anchor.chatName,
        chatIsGroup: true,
        auditCategory: "Business",
        confirmedContacts: [],
        targetMessageIds: targets,
        messageCount: messages.length,
        latestTargetUtc: messages.filter((m) => m.isTarget).at(-1)?.timestampUtc ?? null,
      },
      messages,
      candidateCases: [],
    };
  }

  async searchCases(): Promise<WhatsAppCandidateCase[]> {
    return [];
  }

  async getCase(): Promise<WhatsAppCandidateCase | null> {
    return null;
  }

  async linkCase(args: WhatsAppLinkCaseArgs): Promise<WhatsAppLinkCaseResult> {
    for (const id of args.messageIds) {
      const row = this.rows.find((r) => r.messageId === id);
      if (row) {
        row.decided = true;
      }
      this.writtenIds.push(id);
    }
    return {
      caseId: args.caseId,
      caseReference: args.caseId,
      linkedMessageIds: [...args.messageIds],
      alreadyLinkedMessageIds: [],
      refusedMessageIds: [],
      replayed: false,
      operationKey: args.operationKey,
    };
  }

  async markNoCase(args: WhatsAppMarkNoCaseArgs): Promise<WhatsAppMarkNoCaseResult> {
    for (const id of args.messageIds) {
      const row = this.rows.find((r) => r.messageId === id);
      if (row) {
        row.decided = true;
      }
      this.writtenIds.push(id);
    }
    return {
      items: args.messageIds.map((messageId) => ({ messageId, outcome: "Marked" })),
      markedCount: args.messageIds.length,
      replayed: false,
      operationKey: args.operationKey,
    };
  }

  async recordRun(record: RunRecord): Promise<RunRecorded> {
    this.runRecords.push(structuredClone(record));
    return {
      runId: record.runId,
      stage: record.stage,
      isReplay: false,
      startedAtUtc: "2026-12-08T04:00:00Z",
      finishedAtUtc: record.stage === "close" ? "2026-12-08T04:00:01Z" : null,
      correlationId: "corr-1",
    };
  }
}

describe("WhatsApp classifier runtime (PR 06)", () => {
  it("continues when recording fails and attempts both stages at both destinations", async () => {
    const pegasus = new KeysetStreamPegasus([]);
    const records: RunRecord[] = [];
    pegasus.recordRun = async record => { records.push(record); throw new Error("offline"); };
    const mirror: RunRecord[] = [];
    const warnings: string[] = [];
    const summary = await runWhatsAppClassifier({
      config: testConfig(),
      pegasus,
      mirror: async record => { mirror.push(record); throw new Error("storage unavailable"); },
      log: (message, props) => {
        if (message === "run record failed") warnings.push(`${props?.target}:${props?.stage}`);
      },
    });
    assert.equal(pegasus.listCalls, 1);
    assert.equal(summary.outcome, "nothing eligible");
    assert.deepEqual(warnings, ["pegasus:open", "storage:open", "pegasus:close", "storage:close"]);
    assert.deepEqual(records, mirror);
    assert.equal(records[1]?.facts.source, "whatsapp");
    assert.equal(records[1]?.runId, summary.runId);
  });

  it("bounds a run item's reason while keeping a longer valid refusal", () => {
    const outcomes = newOutcomes();
    const reason = "r".repeat(700);
    const refusal = "f".repeat(700);
    outcomes.verdicts.add("message");
    outcomes.acts.set("message", { action: "marked", reason, refusal });

    const [item] = buildRunItems(["message"], outcomes, true);
    assert.equal(item?.reason, reason.slice(0, 500));
    assert.equal(item?.refusal, refusal);
  });
  it("runs a paper-only dry run with aligned ClassifierRunPolicy outcome 'success' and prevents dry-run state from suppressing later writes", async () => {
    const fixture = loadSyntheticFixture();
    const pegasus = new FixtureWhatsAppPegasus(fixture);
    const dir = mkdtempSync(join(tmpdir(), "wa-runtime-dry-"));
    try {
      const reviewedPath = join(dir, "reviewed.json");
      const fileReviewed = new FileReviewedStore(reviewedPath);
      const drySummary = await runWhatsAppClassifier({
        config: testConfig({ dryRun: true, runLogDir: dir, reviewedFile: reviewedPath }),
        pegasus,
        reviewed: fileReviewed,
        runAgentFn: async ({ server }, ctx) => {
          assert.equal(server.name, "whatsapp-classifier");
          for (const win of ctx.windows) {
            const leave = await ctx.callTool("leave_messages", {
              windowId: win.windowId,
              messageIds: win.targetMessageIds,
              reason: "Dry run explicit leave.",
            });
            assert.equal(leave.isError, false);
          }
          return {
            outcome: "success",
            completed: true,
            costUsd: 0.015,
            turns: 4,
            summary: "Dry run complete.",
          };
        },
      });

      assert.equal(drySummary.dryRun, true);
      // Aligned with ClassifierRunPolicy.OutcomeOf("success") -> Completed.
      assert.equal(drySummary.outcome, "success");
      assert.equal(drySummary.eligibleWindows, 8);
      assert.equal(pegasus.writes.length, 0);
      assert.equal(pegasus.runRecords.length, 2);
      assert.equal(pegasus.runRecords[0]?.facts.source, "whatsapp");
      assert.equal(pegasus.runRecords[0]?.facts.dryRun, true);
      assert.equal(pegasus.runRecords[1]?.result?.outcome, "success");
      assert.equal(pegasus.runRecords[1]?.result?.awaitingDecision, 0);
      assert.ok(drySummary.runLogPath);

      // Even if a dry_run record is present on disk, live mode MUST ignore it and never suppress writes.
      const w01 = await pegasus.getWindow("W-SYN-01");
      const firstMsg = w01?.messages[0];
      assert.ok(firstMsg);
      await fileReviewed.set(firstMsg.messageId, {
        fingerprint: messageFingerprint(firstMsg),
        outcome: "reviewed",
        attempts: 0,
        mode: "dry_run",
      });

      const liveSeenWindows: string[] = [];
      const liveSummary = await runWhatsAppClassifier({
        config: testConfig({ dryRun: false, runLogDir: dir, reviewedFile: reviewedPath }),
        pegasus,
        reviewed: fileReviewed,
        runAgentFn: async ({ windowCount }, ctx) => {
          liveSeenWindows.push(String(windowCount));
          for (const win of ctx.windows) {
            const leave = await ctx.callTool("leave_messages", {
              windowId: win.windowId,
              messageIds: win.targetMessageIds,
              reason: "Live explicit leave.",
            });
            assert.equal(leave.isError, false);
          }
          return { outcome: "success", completed: true, costUsd: 0.01, turns: 2, summary: "Live done." };
        },
      });
      assert.equal(liveSummary.dryRun, false);
      assert.equal(liveSummary.eligibleWindows, 8);
      assert.deepEqual(liveSeenWindows, ["8"]);
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  it("handles lossless resumable pagination across >page budget, one busy chat (>11 messages), many chats (>batch), and repeat sweeps", async () => {
    // 1. One busy chat with 18 undecided messages (exceeds single ±5 window span) and batch=4 across lossless sweeps.
    const busyRows: SyntheticStreamRow[] = [];
    for (let i = 1; i <= 18; i++) {
      const padded = String(i).padStart(2, "0");
      busyRows.push({
        messageId: `40000000-0000-4000-8000-0000000001${padded}`,
        chatId: "20000000-0000-4000-8000-000000000100",
        chatName: "Busy Repairer",
        timestampUtc: `2026-12-05T10:${padded}:00Z`,
        body: `Message ${i}`,
        version: 1,
      });
    }
    const busyPegasus = new KeysetStreamPegasus(busyRows, 100);
    const busyReviewed = new MemoryReviewedStore();
    const seenBusyTargets = new Set<string>();

    let busySweeps = 0;
    do {
      busySweeps++;
      const col = await collectWindowBatch(
        { batch: 4, scanPages: 5 },
        busyPegasus,
        busyReviewed,
        await busyReviewed.getCursor(),
      );
      for (const w of col.batch.values()) {
        // Strict per-anchor intersection: every window targets only its server-listed anchor.
        assert.equal(w.targetMessageIds.length, 1);
        for (const id of w.targetMessageIds) {
          assert.equal(seenBusyTargets.has(id), false, `Duplicate target ${id} on sweep ${busySweeps}`);
          seenBusyTargets.add(id);
          await busyReviewed.set(id, reviewedAt(col.fingerprints.get(id)!));
        }
      }
      await busyReviewed.setCursor(col.nextCursor);
    } while ((await busyReviewed.getCursor()) !== null && busySweeps < 10);

    assert.equal(busySweeps, 5);
    assert.equal(seenBusyTargets.size, 18);
    assert.equal(await busyReviewed.getCursor(), null);

    // 2. Many chats (>batch) on a single 100-row page: 12 distinct chats with batch=4 across 3 sweeps.
    const manyChatRows: SyntheticStreamRow[] = [];
    for (let c = 1; c <= 12; c++) {
      const pad = String(c).padStart(2, "0");
      manyChatRows.push({
        messageId: `40000000-0000-4000-8000-0000000002${pad}`,
        chatId: `20000000-0000-4000-8000-0000000002${pad}`,
        chatName: `Chat ${c}`,
        timestampUtc: `2026-12-05T11:${pad}:00Z`,
        body: `Hello from chat ${c}`,
        version: 1,
      });
    }
    const manyPegasus = new KeysetStreamPegasus(manyChatRows, 100);
    const manyReviewed = new MemoryReviewedStore();
    const seenManyChats = new Set<string>();

    for (let s = 0; s < 3; s++) {
      const col = await collectWindowBatch(
        { batch: 4, scanPages: 5 },
        manyPegasus,
        manyReviewed,
        await manyReviewed.getCursor(),
      );
      assert.equal(col.batch.size, 4);
      for (const w of col.batch.values()) {
        seenManyChats.add(w.chatId);
        for (const id of w.targetMessageIds) {
          await manyReviewed.set(id, reviewedAt(col.fingerprints.get(id)!));
        }
      }
      await manyReviewed.setCursor(col.nextCursor);
    }
    assert.equal(seenManyChats.size, 12);
    assert.equal(await manyReviewed.getCursor(), null);

    // 3. >page budget (3 server pages of 3 rows each, scanPages=2) + repeat sweep picks up page 3 and new arrival.
    const pagedRows: SyntheticStreamRow[] = [];
    for (let i = 1; i <= 9; i++) {
      const pad = String(i).padStart(2, "0");
      pagedRows.push({
        messageId: `40000000-0000-4000-8000-0000000003${pad}`,
        chatId: `20000000-0000-4000-8000-0000000003${pad}`,
        chatName: `Paged Chat ${i}`,
        timestampUtc: `2026-12-05T12:${pad}:00Z`,
        body: `Paged ${i}`,
        version: 1,
      });
    }
    const pagedPegasus = new KeysetStreamPegasus(pagedRows, 3);
    const pagedReviewed = new MemoryReviewedStore();
    // Mark first 6 rows already closed so scanPages=2 scans pages 1 & 2 with 0 eligible, then saves cursor to page 3!
    for (let i = 4; i <= 9; i++) {
      const row = pagedRows[i - 1]!;
      const fp = messageFingerprint({
        messageId: row.messageId,
        version: row.version,
        triageDisposition: "Undecided",
        linkedCaseIds: [],
        endedCaseIds: [],
        revoked: false,
      });
      await pagedReviewed.set(row.messageId, reviewedAt(fp));
    }

    const budgetSweep1 = await collectWindowBatch({ batch: 10, scanPages: 2 }, pagedPegasus, pagedReviewed, null);
    assert.equal(budgetSweep1.pagesScanned, 2);
    assert.equal(budgetSweep1.batch.size, 0);
    assert.ok(budgetSweep1.nextCursor !== null);
    await pagedReviewed.setCursor(budgetSweep1.nextCursor);

    // New message arrives at head while we resume at page 3.
    pagedRows.push({
      messageId: "40000000-0000-4000-8000-000000000399",
      chatId: "20000000-0000-4000-8000-000000000399",
      chatName: "Brand New Arrival",
      timestampUtc: "2026-12-05T12:59:00Z",
      body: "New message",
      version: 1,
    });

    // Sweep 2 takes the new arrival at head first and then finishes the backlog on page 3, clearing cursor.
    const budgetSweep2 = await collectWindowBatch(
      { batch: 10, scanPages: 2 },
      pagedPegasus,
      pagedReviewed,
      await pagedReviewed.getCursor(),
    );
    assert.equal(budgetSweep2.batch.size, 4);
    assert.equal([...budgetSweep2.batch.keys()][0], "wa:40000000-0000-4000-8000-000000000399");
    assert.equal(budgetSweep2.nextCursor, null);
    for (const w of budgetSweep2.batch.values()) {
      for (const id of w.targetMessageIds) {
        await pagedReviewed.set(id, reviewedAt(budgetSweep2.fingerprints.get(id)!));
      }
    }
    await pagedReviewed.setCursor(budgetSweep2.nextCursor);

    // Sweep 3 finds nothing eligible left.
    const budgetSweep3 = await collectWindowBatch(
      { batch: 10, scanPages: 2 },
      pagedPegasus,
      pagedReviewed,
      await pagedReviewed.getCursor(),
    );
    assert.equal(budgetSweep3.batch.size, 0);
  });

  it("keeps an unlisted undecided recent context neighbor as context-only in both dryRun and write paths", async () => {
    const oldAnchorId = "40000000-0000-4000-8000-000000000501";
    const recentNeighborId = "40000000-0000-4000-8000-000000000502";
    const chatId = "20000000-0000-4000-8000-000000000500";

    for (const dryRun of [true, false]) {
      const dir = mkdtempSync(join(tmpdir(), `wa-neighbor-${dryRun ? "dry" : "live"}-`));
      try {
        const stream = new KeysetStreamPegasus([
          {
            messageId: oldAnchorId,
            chatId,
            chatName: "Repairer Group",
            timestampUtc: "2026-12-05T08:00:00Z",
            body: "Morning all",
            version: 1,
          },
          {
            messageId: recentNeighborId,
            chatId,
            chatName: "Repairer Group",
            timestampUtc: "2026-12-05T11:59:00Z",
            body: "Just arrived — held by server FileWait/rule queue",
            version: 1,
            heldByServerQueue: true,
          },
        ]);

        const collected = await collectWindowBatch(
          { batch: 10, scanPages: 5 },
          stream,
          new MemoryReviewedStore(),
          null,
        );
        assert.equal(collected.batch.size, 1);
        const detail = collected.details.get(`wa:${oldAnchorId}`);
        assert.ok(detail);
        assert.deepEqual(detail.summary.targetMessageIds, [oldAnchorId]);
        const neighborRow = detail.messages.find((m) => m.messageId === recentNeighborId);
        assert.ok(neighborRow);
        assert.equal(neighborRow.isTarget, false);

        // Tools MUST refuse any write targeting the unlisted recent neighbor while allowing the listed anchor.
        const outcomes = newOutcomes();
        const tools = createWhatsAppClassifierTools({
          runId: `neighbor-run-${dryRun ? "dry" : "live"}`,
          pegasus: stream,
          batch: collected.batch,
          outcomes,
          dryRun,
          log: () => {},
        });
        const call = async (name: string, args: Record<string, unknown>) => {
          const found = tools.find((t) => t.name === name);
          assert.ok(found);
          const res = await (
            found.handler as unknown as (a: unknown, e: unknown) => Promise<{ content: { type: string; text?: string }[]; isError?: boolean }>
          )(args, {});
          return { text: res.content.map((b) => b.text ?? "").join(""), isError: res.isError === true };
        };

        const readRes = await call("read_window", { windowId: `wa:${oldAnchorId}` });
        assert.equal(readRes.isError, false);
        const parsedRead = JSON.parse(readRes.text) as WhatsAppWindowDetail;
        assert.deepEqual(parsedRead.summary.targetMessageIds, [oldAnchorId]);
        const readNeighbor = parsedRead.messages.find((m) => m.messageId === recentNeighborId);
        assert.ok(readNeighbor);
        assert.equal(readNeighbor.isTarget, false);

        const markNeighbor = await call("mark_no_case", {
          windowId: `wa:${oldAnchorId}`,
          messageIds: [recentNeighborId],
          decision: "NoCaseNeeded",
          reason: "Attempt write on unlisted recent context neighbor.",
        });
        assert.equal(markNeighbor.isError, true);
        assert.match(markNeighbor.text, /not an eligible target/i);
        assert.equal(stream.writtenIds.includes(recentNeighborId), false);

        const markAnchor = await call("mark_no_case", {
          windowId: `wa:${oldAnchorId}`,
          messageIds: [oldAnchorId],
          decision: "NoCaseNeeded",
          reason: "Greeting only.",
        });
        assert.equal(markAnchor.isError, false);
        assert.equal(stream.writtenIds.includes(recentNeighborId), false);
        assert.equal(stream.writtenIds.includes(oldAnchorId), !dryRun);

        // Full sweep runner records ONLY the listed anchor (never the recent neighbor).
        const sweepStream = new KeysetStreamPegasus([
          {
            messageId: oldAnchorId,
            chatId,
            chatName: "Repairer Group",
            timestampUtc: "2026-12-05T08:00:00Z",
            body: "Morning all",
            version: 1,
          },
          {
            messageId: recentNeighborId,
            chatId,
            chatName: "Repairer Group",
            timestampUtc: "2026-12-05T11:59:00Z",
            body: "Fresh rule-held neighbor",
            version: 1,
            heldByServerQueue: true,
          },
        ]);
        const summary = await runWhatsAppClassifier({
          config: testConfig({
            dryRun,
            runLogDir: dir,
            reviewedFile: join(dir, "reviewed.json"),
          }),
          pegasus: sweepStream,
          runAgentFn: async (_opts, ctx) => {
            for (const win of ctx.windows) {
              await ctx.callTool("leave_messages", {
                windowId: win.windowId,
                messageIds: win.targetMessageIds,
                reason: "Explicit leave for listed anchor.",
              });
            }
            return { outcome: "success", completed: true, costUsd: 0.01, turns: 1, summary: "Done" };
          },
        });
        assert.equal(summary.eligibleTargets, 1);
        const recordedIds = (sweepStream.runRecords[1]?.result?.items ?? []).map((i) => i.messageId);
        assert.deepEqual(recordedIds, [oldAnchorId]);
      } finally {
        rmSync(dir, { recursive: true, force: true });
      }
    }
  });

  it("fails safely on stale versions, retries once on lost response (including real already_linked with replayed=false), and preserves caseReference", async () => {
    const fixture = loadSyntheticFixture();
    let linkAttempts = 0;

    class FlakyRealShapeLinkPegasus extends FixtureWhatsAppPegasus {
      override async linkCase(args: WhatsAppLinkCaseArgs): Promise<WhatsAppLinkCaseResult> {
        linkAttempts++;
        const res = await super.linkCase(args);
        if (linkAttempts === 1) {
          throw new Error("MCP error -32001: Request timed out");
        }
        // Real C# WhatsAppLinkToolResult returns already_linked and NO caseReference / replayed flag.
        return {
          caseId: res.caseId,
          caseReference: res.caseId,
          linkedMessageIds: [],
          alreadyLinkedMessageIds: [...args.messageIds],
          refusedMessageIds: [],
          replayed: false,
          operationKey: args.operationKey,
        };
      }
    }

    const pegasus = new FlakyRealShapeLinkPegasus(fixture);
    const page = await pegasus.listEligibleWindows();
    const batch = new Map(page.items.map((w) => [w.windowId, w]));
    const outcomes = newOutcomes();
    const tools = createWhatsAppClassifierTools({
      runId: "retry-run-1",
      pegasus,
      batch,
      outcomes,
      dryRun: false,
      log: () => {},
    });

    const call = async (name: string, args: Record<string, unknown>) => {
      const found = tools.find((t) => t.name === name);
      assert.ok(found);
      const res = await (
        found.handler as unknown as (a: unknown, e: unknown) => Promise<{ content: { type: string; text?: string }[]; isError?: boolean }>
      )(args, {});
      return { text: res.content.map((b) => b.text ?? "").join(""), isError: res.isError === true };
    };

    await call("read_window", { windowId: "W-SYN-01" });
    const linkRes = await call("link_case", {
      windowId: "W-SYN-01",
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: ["40000000-0000-4000-8000-000000000001"],
      reason: "Matched AB12CDE.",
    });
    assert.equal(linkRes.isError, false);
    assert.equal(linkAttempts, 2);
    // Preserves human-readable Case reference SYN26001 (NOT overwritten with GUID).
    assert.equal(outcomes.acts.get("40000000-0000-4000-8000-000000000001")?.caseReference, "SYN26001");

    // Non-retry concurrent already_linked is NOT reported as a new classifier link.
    class ConcurrentAlreadyLinkedPegasus extends FixtureWhatsAppPegasus {
      override async linkCase(args: WhatsAppLinkCaseArgs): Promise<WhatsAppLinkCaseResult> {
        return {
          caseId: args.caseId,
          caseReference: args.caseId,
          linkedMessageIds: [],
          alreadyLinkedMessageIds: [...args.messageIds],
          refusedMessageIds: [],
          replayed: false,
          operationKey: args.operationKey,
        };
      }
    }
    const concurrentPegasus = new ConcurrentAlreadyLinkedPegasus(fixture);
    const cPage = await concurrentPegasus.listEligibleWindows();
    const cOutcomes = newOutcomes();
    const cTools = createWhatsAppClassifierTools({
      runId: "concurrent-1",
      pegasus: concurrentPegasus,
      batch: new Map(cPage.items.map((w) => [w.windowId, w])),
      outcomes: cOutcomes,
      dryRun: false,
      log: () => {},
    });
    const cCall = async (name: string, args: Record<string, unknown>) => {
      const found = cTools.find((t) => t.name === name);
      assert.ok(found);
      const res = await (
        found.handler as unknown as (a: unknown, e: unknown) => Promise<{ content: { type: string; text?: string }[]; isError?: boolean }>
      )(args, {});
      return { text: res.content.map((b) => b.text ?? "").join(""), isError: res.isError === true };
    };
    await cCall("read_window", { windowId: "W-SYN-01" });
    const concurrentRes = await cCall("link_case", {
      windowId: "W-SYN-01",
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: ["40000000-0000-4000-8000-000000000001"],
      reason: "Concurrent link.",
    });
    assert.equal(concurrentRes.isError, true);
    assert.equal(cOutcomes.verdicts.size, 0);
    assert.equal(cOutcomes.failed.size, 1);

    // Stale version refusal: version moves from 1 to 2 between read_window and link_case.
    let bumped = false;
    class VersionBumpPegasus extends FixtureWhatsAppPegasus {
      override async getWindow(windowId: string) {
        const detail = await super.getWindow(windowId);
        if (detail && windowId === "W-SYN-01" && detail.messages[0]) {
          detail.messages[0].version = bumped ? 2 : 1;
        }
        return detail;
      }
    }
    const stalePegasus = new VersionBumpPegasus(fixture);
    const stalePage = await stalePegasus.listEligibleWindows();
    const staleOutcomes = newOutcomes();
    const staleTools = createWhatsAppClassifierTools({
      runId: "stale-run-1",
      pegasus: stalePegasus,
      batch: new Map(stalePage.items.map((w) => [w.windowId, w])),
      outcomes: staleOutcomes,
      dryRun: false,
      log: () => {},
    });
    const staleCall = async (name: string, args: Record<string, unknown>) => {
      const found = staleTools.find((t) => t.name === name);
      assert.ok(found);
      const res = await (
        found.handler as unknown as (a: unknown, e: unknown) => Promise<{ content: { type: string; text?: string }[]; isError?: boolean }>
      )(args, {});
      return { text: res.content.map((b) => b.text ?? "").join(""), isError: res.isError === true };
    };
    await staleCall("read_window", { windowId: "W-SYN-01" });
    bumped = true;
    const staleLink = await staleCall("link_case", {
      windowId: "W-SYN-01",
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: ["40000000-0000-4000-8000-000000000001"],
      reason: "Attempt write after concurrent edit.",
    });
    assert.equal(staleLink.isError, true);
    assert.match(staleLink.text, /changed since read_window/i);
    assert.equal(stalePegasus.writes.length, 0);
  });

  it("records aligned outcomes ('nothing eligible', 'error_max_budget_usd', 'failed: ...') and preserves recoverable run evidence on unavailable/hydration failures", async () => {
    const fixture = loadSyntheticFixture();
    const dir = mkdtempSync(join(tmpdir(), "wa-evidence-"));
    try {
      // 1. Empty batch -> "nothing eligible" (matches ClassifierRunPolicy.OutcomeOf).
      const emptyFixture: ReplayFixture = {
        ...fixture,
        windows: fixture.windows.filter((w) => w.windowId === "W-SYN-09"),
      };
      const emptyPegasus = new FixtureWhatsAppPegasus(emptyFixture);
      const emptyRes = await runWhatsAppClassifier({
        config: testConfig({ dryRun: true, runLogDir: dir }),
        pegasus: emptyPegasus,
        runAgentFn: async () => {
          throw new Error("Should not call model on empty batch");
        },
      });
      assert.equal(emptyRes.outcome, "nothing eligible");
      assert.equal(emptyPegasus.runRecords[1]?.result?.outcome, "nothing eligible");
      assert.equal(emptyPegasus.runRecords[1]?.result?.awaitingDecision, 0);

      // 2. Budget limit -> "error_max_budget_usd".
      const budgetPegasus = new FixtureWhatsAppPegasus(fixture);
      const budgetRes = await runWhatsAppClassifier({
        config: testConfig({ dryRun: true, runLogDir: dir }),
        pegasus: budgetPegasus,
        runAgentFn: async () => ({
          outcome: "error_max_budget_usd",
          completed: false,
          costUsd: 2.0,
          turns: 12,
          summary: undefined,
        }),
      });
      assert.equal(budgetRes.outcome, "error_max_budget_usd");
      assert.equal(budgetPegasus.runRecords[1]?.result?.outcome, "error_max_budget_usd");

      // 3. PegasusUnavailableError on connect still writes recoverable local run evidence!
      const unavailableRes = await runWhatsAppClassifier({
        config: testConfig({ dryRun: true, runLogDir: dir }),
        pegasus: {
          connect: async () => {
            throw new PegasusUnavailableError(503);
          },
          listEligibleWindows: async () => ({ items: [], awaitingDecisionCount: 0 }),
          getWindow: async () => null,
          searchCases: async () => [],
          getCase: async () => null,
          linkCase: async () => {
            throw new Error("unreachable");
          },
          markNoCase: async () => {
            throw new Error("unreachable");
          },
          recordRun: async () => {
            throw new Error("unreachable");
          },
        },
      });
      assert.equal(unavailableRes.outcome, "pegasus unavailable");
      assert.ok(unavailableRes.runLogPath);
      const unavailLog = JSON.parse(readFileSync(unavailableRes.runLogPath, "utf8")) as {
        result: { outcome: string; error?: string };
      };
      assert.equal(unavailLog.result.outcome, "pegasus unavailable");
      assert.match(unavailLog.result.error ?? "", /503/);

      // 4. Target PDF evidence failure (EvidenceUnavailableError) abstains cleanly as left_for_staff (PDF1).
      const hydrationStream = new KeysetStreamPegasus([
        {
          messageId: "40000000-0000-4000-8000-000000000401",
          chatId: "20000000-0000-4000-8000-000000000401",
          chatName: "Broken PDF Chat",
          timestampUtc: "2026-12-05T13:00:00Z",
          body: "Unreadable PDF",
          version: 1,
          failHydration: true,
        },
      ]);
      const hydrationRes = await runWhatsAppClassifier({
        config: testConfig({
          dryRun: false,
          runLogDir: dir,
          reviewedFile: join(dir, "hydration-reviewed.json"),
        }),
        pegasus: hydrationStream,
        runAgentFn: async () => {
          throw new Error("Should not call model when all windows abstained on target evidence unavailability");
        },
      });
      assert.equal(hydrationRes.outcome, "success");
      assert.equal(hydrationRes.verdicts, 1);
      assert.equal(hydrationRes.failed, 0);
      assert.equal(hydrationStream.runRecords[1]?.result?.awaitingDecision, 0);
      assert.equal(hydrationStream.runRecords[1]?.result?.items.length, 1);
      assert.equal(hydrationStream.runRecords[1]?.result?.items[0]?.action, "left_for_staff");
      assert.equal(hydrationStream.runRecords[1]?.result?.items[0]?.refusal, "evidence_unavailable");

      // 5. Live write mode without reviewedFile or injected ReviewedStore is refused so cursor is never lost.
      await assert.rejects(
        () => runWhatsAppClassifier({
          config: testConfig({ dryRun: false, reviewedFile: undefined, runLogDir: dir }),
          pegasus: new FixtureWhatsAppPegasus(fixture),
        }),
        /WA_CLASSIFIER_REVIEWED_FILE/i,
      );

      // 6. CLI exit code mapping: non-zero on failed/unavailable outcomes including "pegasus unavailable".
      for (const okOutcome of ["success", "nothing eligible", "nothing eligible: candidates hidden", "error_max_turns", "error_max_budget_usd"]) {
        assert.equal(exitCodeForOutcome(okOutcome), 0, `Expected exit 0 for ${okOutcome}`);
      }
      for (const failOutcome of ["pegasus unavailable", "failed: Model API 500", "failed: window evidence unavailable", "error", "no result"]) {
        assert.equal(exitCodeForOutcome(failOutcome), 1, `Expected exit 1 for ${failOutcome}`);
      }

      // 7. FileReviewedStore cursor & live record round-trip.
      const store = new FileReviewedStore(join(dir, "reviewed.json"));
      await store.set("M-1", reviewedAt("fp-1"));
      await store.setCursor({ beforeUtc: "2026-12-05T10:00:00Z", beforeId: "m-1" });
      assert.deepEqual(await store.get("m-1"), { fingerprint: "fp-1", outcome: "reviewed", attempts: 0, mode: "live" });
      assert.deepEqual(await store.getCursor(), { beforeUtc: "2026-12-05T10:00:00Z", beforeId: "m-1" });
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  it("enforces per-target completion on live sweeps while preserving confirmed decisions, refusal evidence, dry-run isolation, retries, and set_aside skips", async () => {
    const base = loadSyntheticFixture();
    const baseW01 = base.windows.find((w) => w.windowId === "W-SYN-01");
    const baseW03 = base.windows.find((w) => w.windowId === "W-SYN-03");
    assert.ok(baseW01 && baseW03);
    const m01 = baseW01.messages[0];
    const m03 = baseW03.messages[0];
    assert.ok(m01 && m03);

    const idLink = "80000000-0000-4000-8000-000000000001";
    const idRefused = "80000000-0000-4000-8000-000000000002";
    const idOmitted = "80000000-0000-4000-8000-000000000003";

    const partialFixtureTemplate: ReplayFixture = {
      schemaVersion: 1,
      source: base.source,
      cases: base.cases,
      windows: [
        {
          ...baseW01,
          windowId: "W023-LIVE",
          targetMessageIds: [idLink, idRefused, idOmitted],
          messages: [
            { ...m01, messageId: idLink, timestampUtc: "2026-12-05T09:15:00Z", isTarget: true },
            { ...m03, messageId: idRefused, timestampUtc: "2026-12-05T09:16:00Z", isTarget: true },
            { ...m03, messageId: idOmitted, timestampUtc: "2026-12-05T09:17:00Z", isTarget: true },
          ],
          adjudication: { status: "unadjudicated" },
        },
      ],
    };
    const makePartialFixture = (): ReplayFixture => structuredClone(partialFixtureTemplate);

    const dir = mkdtempSync(join(tmpdir(), "wa-live-coverage-"));
    try {
      // 1) Dry run: fails with CLI exit 1, preserves confirmed link + unknown_case refusal + NoVerdict,
      //    makes zero Pegasus writes and leaves FileReviewedStore untouched.
      const dryReviewedPath = join(dir, "dry-reviewed.json");
      const dryStore = new FileReviewedStore(dryReviewedPath);
      const dryPegasus = new FixtureWhatsAppPegasus(makePartialFixture());
      const dryRes = await runWhatsAppClassifier({
        config: testConfig({ dryRun: true, runLogDir: dir, reviewedFile: dryReviewedPath }),
        pegasus: dryPegasus,
        reviewed: dryStore,
        runAgentFn: async (_opts, ctx) => {
          await ctx.callTool("read_window", { windowId: "W023-LIVE" });
          await ctx.callTool("link_case", {
            windowId: "W023-LIVE",
            caseId: "10000000-0000-4000-8000-000000000001",
            messageIds: [idLink],
            reason: "Dry-run confirmed link.",
          });
          await ctx.callTool("link_case", {
            windowId: "W023-LIVE",
            caseId: "10000000-0000-4000-8000-000000000099",
            messageIds: [idRefused],
            reason: "Refused unknown case.",
          });
          // idOmitted left undecided.
          return { outcome: "success", completed: true, costUsd: 0.04, turns: 3, summary: "Partial dry run." };
        },
      });

      assert.match(
        dryRes.outcome,
        /^failed: Sweep completed without explicit decisions for 2 of 3 eligible target\(s\) in 1 window\(s\): W023-LIVE \(2\/3 missing\)/,
      );
      assert.equal(exitCodeForOutcome(dryRes.outcome), 1);
      assert.equal(dryRes.verdicts, 1);
      assert.equal(dryRes.failed, 2);
      assert.equal(dryPegasus.writes.length, 0);
      assert.equal(await dryStore.get(idLink), undefined);
      assert.equal(await dryStore.get(idOmitted), undefined);
      const dryItems = dryPegasus.runRecords[1]?.result?.items ?? [];
      assert.equal(dryItems.find((i) => i.messageId === idLink)?.action, "linked");
      assert.match(dryItems.find((i) => i.messageId === idRefused)?.refusal ?? "", /^unknown_case:/);
      assert.equal(dryItems.find((i) => i.messageId === idOmitted)?.refusal, NoVerdict);

      // 2) Live write mode: sweep 1 fails on missing targets while saving idLink as reviewed (skipped next sweep)
      //    and recording idRefused + idOmitted as retrying (attempts=1); sweep 2 retries ONLY [idRefused, idOmitted]
      //    and recovers cleanly when decided; sweep 3 reports "nothing eligible".
      const liveReviewedPath = join(dir, "live-reviewed.json");
      const liveStore = new FileReviewedStore(liveReviewedPath);
      const livePegasus = new FixtureWhatsAppPegasus(makePartialFixture());

      const sweep1 = await runWhatsAppClassifier({
        config: testConfig({ dryRun: false, runLogDir: dir, reviewedFile: liveReviewedPath }),
        pegasus: livePegasus,
        reviewed: liveStore,
        runAgentFn: async (_opts, ctx) => {
          await ctx.callTool("read_window", { windowId: "W023-LIVE" });
          await ctx.callTool("link_case", {
            windowId: "W023-LIVE",
            caseId: "10000000-0000-4000-8000-000000000001",
            messageIds: [idLink],
            reason: "Live confirmed link.",
          });
          await ctx.callTool("link_case", {
            windowId: "W023-LIVE",
            caseId: "10000000-0000-4000-8000-000000000099",
            messageIds: [idRefused],
            reason: "Refused unknown case.",
          });
          return { outcome: "success", completed: true, costUsd: 0.05, turns: 3, summary: "Partial live sweep 1." };
        },
      });
      assert.match(sweep1.outcome, /^failed: Sweep completed without explicit decisions for 2 of 3/);
      assert.equal(exitCodeForOutcome(sweep1.outcome), 1);
      assert.equal(sweep1.verdicts, 1);
      assert.equal(sweep1.failed, 2);
      assert.equal(livePegasus.writes.length, 1);
      assert.equal((await liveStore.get(idLink))?.outcome, "reviewed");
      assert.equal((await liveStore.get(idRefused))?.outcome, "retrying");
      assert.equal((await liveStore.get(idRefused))?.attempts, 1);
      assert.equal((await liveStore.get(idOmitted))?.outcome, "retrying");
      assert.equal((await liveStore.get(idOmitted))?.attempts, 1);

      const sweep2SeenTargets: string[] = [];
      const sweep2 = await runWhatsAppClassifier({
        config: testConfig({ dryRun: false, runLogDir: dir, reviewedFile: liveReviewedPath }),
        pegasus: livePegasus,
        reviewed: liveStore,
        runAgentFn: async (_opts, ctx) => {
          const win = ctx.windows[0];
          assert.ok(win);
          sweep2SeenTargets.push(...win.targetMessageIds);
          await ctx.callTool("read_window", { windowId: win.windowId });
          const markRes = await ctx.callTool("mark_no_case", {
            windowId: win.windowId,
            messageIds: [idRefused],
            decision: "NoCaseNeeded",
            reason: "Recovered chatter on retry.",
          });
          assert.equal(markRes.isError, false);
          const leaveRes = await ctx.callTool("leave_messages", {
            windowId: win.windowId,
            messageIds: [idOmitted],
            reason: "Explicitly left on retry.",
          });
          assert.equal(leaveRes.isError, false);
          return { outcome: "success", completed: true, costUsd: 0.03, turns: 3, summary: "Recovered on sweep 2." };
        },
      });
      assert.deepEqual(sweep2SeenTargets, [idRefused, idOmitted]);
      assert.equal(sweep2.outcome, "success");
      assert.equal(exitCodeForOutcome(sweep2.outcome), 0);
      assert.equal(sweep2.verdicts, 2);
      assert.equal(sweep2.failed, 0);

      const sweep3 = await runWhatsAppClassifier({
        config: testConfig({ dryRun: false, runLogDir: dir, reviewedFile: liveReviewedPath }),
        pegasus: livePegasus,
        reviewed: liveStore,
        runAgentFn: async () => {
          throw new Error("Should not call model once all targets are closed");
        },
      });
      assert.equal(sweep3.outcome, "nothing eligible");

      // 3) Repeatedly omitted target hits MaxFailedAttempts (3) -> set_aside and skipped on attempt 4.
      const retryReviewedPath = join(dir, "set-aside-reviewed.json");
      const retryStore = new FileReviewedStore(retryReviewedPath);
      const retryPegasus = new FixtureWhatsAppPegasus({
        schemaVersion: 1,
        source: base.source,
        cases: base.cases,
        windows: [
          {
            ...baseW03,
            windowId: "W-RETRY-01",
            targetMessageIds: [idOmitted],
            messages: [{ ...m03, messageId: idOmitted, timestampUtc: "2026-12-05T09:20:00Z", isTarget: true }],
            adjudication: { status: "unadjudicated" },
          },
        ],
      });
      for (let attempt = 1; attempt <= 3; attempt++) {
        const res = await runWhatsAppClassifier({
          config: testConfig({ dryRun: false, runLogDir: dir, reviewedFile: retryReviewedPath }),
          pegasus: retryPegasus,
          reviewed: retryStore,
          runAgentFn: async () => ({ outcome: "success", completed: true, costUsd: 0.01, turns: 1, summary: "Forgot target." }),
        });
        assert.match(res.outcome, /^failed:/);
        assert.equal(exitCodeForOutcome(res.outcome), 1);
      }
      const attempt3Close = retryPegasus.runRecords[retryPegasus.runRecords.length - 1];
      assert.equal(attempt3Close?.result?.items[0]?.action, "set_aside");
      assert.equal((await retryStore.get(idOmitted))?.outcome, "failed");

      const attempt4 = await runWhatsAppClassifier({
        config: testConfig({ dryRun: false, runLogDir: dir, reviewedFile: retryReviewedPath }),
        pegasus: retryPegasus,
        reviewed: retryStore,
        runAgentFn: async () => {
          throw new Error("Set-aside target must be skipped on subsequent sweeps");
        },
      });
      assert.equal(attempt4.outcome, "nothing eligible");
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });
});

it("keeps WhatsApp reviewed-file format and its caller package version", async () => {
  const dir = mkdtempSync(join(tmpdir(), "wa-reviewed-"));
  try {
    const path = join(dir, "nested", "reviewed.json");
    const store = new FileReviewedStore(path);
    assert.equal(await store.get("A"), undefined);
    await store.set("A", reviewedAt("v1"));
    const saved = readFileSync(path, "utf8");
    assert.ok(saved.endsWith("\n"));
    assert.ok(saved.includes("\n  "));
    assert.equal((await store.get("a"))?.fingerprint, "v1");
    writeFileSync(path, "{", "utf8");
    await assert.rejects(() => store.get("a"), SyntaxError);
    assert.equal(agentVersion(), "1.0.0");
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

/** Rows of one chat each, a minute apart; row 1 is the newest, so it is listed first. */
function clockRows(count: number): SyntheticStreamRow[] {
  return Array.from({ length: count }, (_, index) => {
    const pad = String(index + 1).padStart(2, "0");
    return {
      messageId: `40000000-0000-4000-8000-0000000009${pad}`,
      chatId: `20000000-0000-4000-8000-0000000009${pad}`,
      chatName: `Clock Chat ${pad}`,
      timestampUtc: `2026-12-05T14:${String(59 - index).padStart(2, "0")}:00Z`,
      body: "Hello",
      version: 1,
    };
  });
}

/** A stream whose list and window reads each move the sweep's clock on by a set time while collecting. */
class SlowStreamPegasus extends KeysetStreamPegasus {
  elapsedMs = 0;
  collecting = true;

  constructor(rows: SyntheticStreamRow[], private readonly cost: { listMs?: number; windowMs?: number }, pageSize = 100) {
    super(rows, pageSize);
  }

  readonly now = () => new Date(Date.UTC(2026, 11, 31, 9, 7) + this.elapsedMs);

  override async listEligibleWindows(limit?: number, cursor?: { beforeUtc: string; beforeId: string } | null) {
    this.elapsedMs += this.cost.listMs ?? 0;
    return super.listEligibleWindows(limit, cursor);
  }

  override async getWindow(windowId: string) {
    this.elapsedMs += this.collecting ? this.cost.windowMs ?? 0 : 0;
    return super.getWindow(windowId);
  }
}

it("takes no further window after six minutes, gives the model what is left and resumes at the first window not taken", async () => {
  const rows = clockRows(8);
  const reviewed = new MemoryReviewedStore();
  const taken: string[][] = [];
  const limits: (number | undefined)[] = [];
  for (let sweep = 0; sweep < 2; sweep++) {
    const pegasus = new SlowStreamPegasus(rows, { windowMs: 70_000 });
    const summary = await runWhatsAppClassifier({
      config: testConfig({ dryRun: false }),
      pegasus,
      reviewed,
      now: pegasus.now,
      runAgentFn: async ({ timeLimitMs }, context) => {
        pegasus.collecting = false;
        limits.push(timeLimitMs);
        taken.push(context.windows.flatMap((window) => window.targetMessageIds));
        for (const window of context.windows) {
          const left = await context.callTool("leave_messages", {
            windowId: window.windowId, messageIds: window.targetMessageIds, reason: "Left for staff.",
          });
          assert.equal(left.isError, false);
        }
        return { outcome: "success", completed: true, costUsd: 0.01, turns: 1, summary: "Done." };
      },
    });
    assert.equal(summary.outcome, "success");
  }
  const ids = rows.map((row) => row.messageId);
  // Six windows of 70 seconds pass the six minutes; the other two are the next sweep's.
  assert.deepEqual(taken, [ids.slice(0, 6), ids.slice(6)]);
  assert.deepEqual(limits, [720_000 - 6 * 70_000, 720_000 - 2 * 70_000]);
});

it("ends as failed without calling the model when under a minute is left, and keeps the cursor", async () => {
  const pegasus = new SlowStreamPegasus(clockRows(2), { windowMs: 11.5 * 60_000 });
  const reviewed = new MemoryReviewedStore();
  const cursor = { beforeUtc: "2026-12-05T15:00:00Z", beforeId: "40000000-0000-4000-8000-000000000999" };
  await reviewed.setCursor(cursor);
  const summary = await runWhatsAppClassifier({
    config: testConfig({ dryRun: false }),
    pegasus,
    reviewed,
    now: pegasus.now,
    runAgentFn: async () => {
      throw new Error("the model was called");
    },
  });
  assert.equal(summary.outcome, "failed: The sweep ran out of time before the model was called.");
  assert.equal(exitCodeForOutcome(summary.outcome), 1);
  assert.equal(pegasus.getWindowCalls, 1);
  assert.deepEqual(await reviewed.getCursor(), cursor);
  assert.deepEqual(pegasus.runRecords[1]?.result?.items.map((item) => item.action), ["not_reached"]);
});

it("ends as failed when the time runs out among reviewed messages, and keeps its progress through them", async () => {
  const rows = clockRows(6);
  const pegasus = new SlowStreamPegasus(rows, { listMs: 3.5 * 60_000 }, 3);
  const reviewed = new MemoryReviewedStore();
  const { items } = await new KeysetStreamPegasus(rows).listEligibleWindows();
  for (const item of items) {
    await reviewed.set(item.targetMessageIds[0]!, reviewedAt(item.anchorFingerprint!));
  }
  const summary = await runWhatsAppClassifier({
    config: testConfig({ dryRun: false }),
    pegasus,
    reviewed,
    now: pegasus.now,
  });
  assert.equal(summary.outcome, "failed: The sweep ran out of time before it reached an eligible window.");
  assert.equal(pegasus.listCalls, 2);
  assert.equal(pegasus.getWindowCalls, 0);
  assert.deepEqual(await reviewed.getCursor(), { beforeUtc: rows[2]!.timestampUtc, beforeId: rows[2]!.messageId });
});

it("takes newest waiting messages first and then carries on through the backlog from its saved place", async () => {
  const rows: SyntheticStreamRow[] = Array.from({ length: 12 }, (_, index) => {
    const pad = String(index + 1).padStart(2, "0");
    return {
      messageId: `40000000-0000-4000-8000-0000000010${pad}`,
      chatId: `20000000-0000-4000-8000-0000000010${pad}`,
      chatName: `Backlog ${pad}`,
      timestampUtc: `2026-12-05T10:${String(59 - index).padStart(2, "0")}:00Z`,
      body: `Backlog ${pad}`,
      version: 1,
    };
  });
  const pegasus = new KeysetStreamPegasus(rows, 100);
  const reviewed = new MemoryReviewedStore();
  const runSweep = async () => {
    const seen: string[] = [];
    await runWhatsAppClassifier({
      config: testConfig({ dryRun: false, batch: 4, scanPages: 5 }),
      pegasus,
      reviewed,
      runAgentFn: async (_opts, ctx) => {
        for (const win of ctx.windows) {
          seen.push(...win.targetMessageIds);
          await ctx.callTool("leave_messages", {
            windowId: win.windowId,
            messageIds: win.targetMessageIds,
            reason: "Reviewed.",
          });
        }
        return { outcome: "success", completed: true, costUsd: 0.01, turns: 1, summary: "Done." };
      },
    });
    return seen;
  };

  // Sweep 1 starts the backlog: rows 0..3, saving cursor at row 3.
  assert.deepEqual(await runSweep(), rows.slice(0, 4).map((r) => r.messageId));
  assert.equal((await reviewed.getCursor())?.beforeId, rows[3]!.messageId);

  // Two new messages arrive: sweep 2 takes them first, then fills remaining 2 slots from backlog (rows 4..5).
  const freshA: SyntheticStreamRow = {
    messageId: "40000000-0000-4000-8000-000000001901",
    chatId: "20000000-0000-4000-8000-000000001901",
    chatName: "Fresh A",
    timestampUtc: "2026-12-05T11:02:00Z",
    body: "Fresh A",
    version: 1,
  };
  const freshB: SyntheticStreamRow = {
    messageId: "40000000-0000-4000-8000-000000001902",
    chatId: "20000000-0000-4000-8000-000000001902",
    chatName: "Fresh B",
    timestampUtc: "2026-12-05T11:01:00Z",
    body: "Fresh B",
    version: 1,
  };
  rows.push(freshA, freshB);
  assert.deepEqual(await runSweep(), [freshA.messageId, freshB.messageId, rows[4]!.messageId, rows[5]!.messageId]);
  assert.equal((await reviewed.getCursor())?.beforeId, rows[5]!.messageId);

  // Six more new messages arrive (> batch=4): sweep 3 takes newest 4 and preserves backlog cursor at row 5.
  const burst: SyntheticStreamRow[] = Array.from({ length: 6 }, (_, index) => {
    const pad = String(index + 1).padStart(2, "0");
    return {
      messageId: `40000000-0000-4000-8000-0000000020${pad}`,
      chatId: `20000000-0000-4000-8000-0000000020${pad}`,
      chatName: `Burst ${pad}`,
      timestampUtc: `2026-12-05T12:${String(59 - index).padStart(2, "0")}:00Z`,
      body: `Burst ${pad}`,
      version: 1,
    };
  });
  rows.push(...burst);
  assert.deepEqual(await runSweep(), burst.slice(0, 4).map((r) => r.messageId));
  assert.equal((await reviewed.getCursor())?.beforeId, rows[5]!.messageId);

  // Sweep 4 finishes the remaining 2 new messages and immediately resumes backlog at rows 6..7.
  assert.deepEqual(await runSweep(), [burst[4]!.messageId, burst[5]!.messageId, rows[6]!.messageId, rows[7]!.messageId]);
  assert.equal((await reviewed.getCursor())?.beforeId, rows[7]!.messageId);
});

it("does not advance the saved cursor past windows left undecided when a run ends without throwing", async () => {
  for (const driverOutcome of ["error_max_turns", "error_max_budget_usd", "error"] as const) {
    const rows = clockRows(6);
    const pegasus = new KeysetStreamPegasus(rows, 100);
    const reviewed = new MemoryReviewedStore();

    const first = await runWhatsAppClassifier({
      config: testConfig({ dryRun: false, batch: 4, scanPages: 5 }),
      pegasus,
      reviewed,
      runAgentFn: async (_opts, ctx) => {
        // Decide only the first two windows before hitting the turn/budget/error stop.
        for (const win of ctx.windows.slice(0, 2)) {
          await ctx.callTool("leave_messages", {
            windowId: win.windowId,
            messageIds: win.targetMessageIds,
            reason: "Decided before cut short.",
          });
        }
        return { outcome: driverOutcome, completed: false, costUsd: 0.5, turns: 10, summary: undefined };
      },
    });
    assert.equal(first.outcome, driverOutcome);
    assert.equal(first.verdicts, 2);
    // At least one window was decided: nothing is counted against the undecided rest,
    // and the saved cursor stays before rows[2] (at rows[1]), never past rows[3].
    assert.equal(await reviewed.get(rows[2]!.messageId), undefined);
    assert.equal(await reviewed.get(rows[3]!.messageId), undefined);
    assert.equal((await reviewed.getCursor())?.beforeId, rows[1]!.messageId);

    // Next sweep immediately offers rows[2] and rows[3] (plus rows[4], rows[5]), without a whole walk.
    const nextSeen: string[] = [];
    const second = await runWhatsAppClassifier({
      config: testConfig({ dryRun: false, batch: 4, scanPages: 5 }),
      pegasus,
      reviewed,
      runAgentFn: async (_opts, ctx) => {
        for (const win of ctx.windows) {
          nextSeen.push(...win.targetMessageIds);
          await ctx.callTool("leave_messages", {
            windowId: win.windowId,
            messageIds: win.targetMessageIds,
            reason: "Decided on next sweep.",
          });
        }
        return { outcome: "success", completed: true, costUsd: 0.02, turns: 2, summary: "Done." };
      },
    });
    assert.equal(second.outcome, "success");
    assert.deepEqual(nextSeen, rows.slice(2, 6).map((r) => r.messageId));
    assert.equal(await reviewed.getCursor(), null);
  }
});

it("bounds failed window reads to the batch and never closes unread messages across repeated outages", async () => {
  const rows = clockRows(25);
  let outage = true;
  let transientFailures = new Set<string>();
  class FaultyReadPegasus extends KeysetStreamPegasus {
    override async getWindow(windowId: string): Promise<WhatsAppWindowDetail | null> {
      this.getWindowCalls++;
      if (outage || transientFailures.has(windowId)) {
        throw new Error("HTTP 500 from Pegasus");
      }
      this.getWindowCalls--;
      return await super.getWindow(windowId);
    }
  }
  const pegasus = new FaultyReadPegasus(rows, 10);
  const reviewed = new MemoryReviewedStore();

  // Four consecutive outage sweeps (exceeding MaxFailedAttempts=3) cap batch reads at 5
  // (+ 1 second-choice window probe read), record zero attempts in reviewed, and keep cursor at null.
  for (let sweep = 1; sweep <= 4; sweep++) {
    pegasus.getWindowCalls = 0;
    const summary = await runWhatsAppClassifier({
      config: testConfig({ dryRun: false, batch: 5, scanPages: 5 }),
      pegasus,
      reviewed,
      runAgentFn: async () => {
        throw new Error("Model must not be called when all window reads failed");
      },
    });
    assert.equal(summary.outcome, "failed: window evidence unavailable");
    assert.equal(summary.failed, 5);
    assert.equal(pegasus.getWindowCalls, 6);
    assert.equal(await reviewed.getCursor(), null);
    for (const row of rows) {
      assert.equal(await reviewed.get(row.messageId), undefined, `Unread message ${row.messageId} closed on sweep ${sweep}`);
    }
  }

  // Partial failure: rows[1] fails read while rows[0], rows[2..4] succeed.
  // Because other windows were read in the same sweep, rows[1] counts attempt 1
  // (retrying) and the cursor does not move past rows[1].
  outage = false;
  transientFailures = new Set([`wa:${rows[1]!.messageId}`]);
  const partialSeen: string[] = [];
  const partial = await runWhatsAppClassifier({
    config: testConfig({ dryRun: false, batch: 5, scanPages: 5 }),
    pegasus,
    reviewed,
    runAgentFn: async (_opts, ctx) => {
      for (const win of ctx.windows) {
        partialSeen.push(...win.targetMessageIds);
        await ctx.callTool("leave_messages", {
          windowId: win.windowId,
          messageIds: win.targetMessageIds,
          reason: "Decided healthy window.",
        });
      }
      return { outcome: "success", completed: true, costUsd: 0.01, turns: 2, summary: "Done." };
    },
  });
  assert.equal(partial.outcome, "success");
  assert.equal(partial.failed, 1);
  assert.deepEqual(partialSeen, [rows[0]!.messageId, rows[2]!.messageId, rows[3]!.messageId, rows[4]!.messageId]);
  assert.deepEqual(
    [(await reviewed.get(rows[1]!.messageId))?.outcome, (await reviewed.get(rows[1]!.messageId))?.attempts],
    ["retrying", 1],
  );
  assert.equal((await reviewed.getCursor())?.beforeId, rows[0]!.messageId);

  // Once the fault clears, the next sweep immediately reads and decides rows[1] (plus rows[5..8]).
  transientFailures = new Set();
  const recoveredSeen: string[] = [];
  const recovered = await runWhatsAppClassifier({
    config: testConfig({ dryRun: false, batch: 5, scanPages: 5 }),
    pegasus,
    reviewed,
    runAgentFn: async (_opts, ctx) => {
      for (const win of ctx.windows) {
        recoveredSeen.push(...win.targetMessageIds);
        await ctx.callTool("leave_messages", {
          windowId: win.windowId,
          messageIds: win.targetMessageIds,
          reason: "Recovered after outage.",
        });
      }
      return { outcome: "success", completed: true, costUsd: 0.01, turns: 2, summary: "Done." };
    },
  });
  assert.equal(recovered.outcome, "success");
  assert.deepEqual(recoveredSeen, [rows[1]!.messageId, rows[5]!.messageId, rows[6]!.messageId, rows[7]!.messageId, rows[8]!.messageId]);
});

it("closes and moves past a window whose read fails three sweeps running while other windows read", async () => {
  const rows = clockRows(12);
  const brokenWindowId = `wa:${rows[1]!.messageId}`;
  let brokenCalls = 0;
  class OneBrokenWindowPegasus extends KeysetStreamPegasus {
    override async getWindow(windowId: string): Promise<WhatsAppWindowDetail | null> {
      if (windowId === brokenWindowId) {
        brokenCalls++;
        throw new Error("HTTP 500 on broken window");
      }
      return await super.getWindow(windowId);
    }
  }
  const pegasus = new OneBrokenWindowPegasus(rows, 100);
  const reviewed = new MemoryReviewedStore();
  const decidedBySweep: string[][] = [];

  for (let sweep = 1; sweep <= 4; sweep++) {
    const seen: string[] = [];
    const summary = await runWhatsAppClassifier({
      config: testConfig({ dryRun: false, batch: 4, scanPages: 5 }),
      pegasus,
      reviewed,
      runAgentFn: async (_opts, ctx) => {
        for (const win of ctx.windows) {
          seen.push(...win.targetMessageIds);
          await ctx.callTool("leave_messages", {
            windowId: win.windowId,
            messageIds: win.targetMessageIds,
            reason: "Decided healthy window.",
          });
        }
        return { outcome: "success", completed: true, costUsd: 0.01, turns: 1, summary: "Done." };
      },
    });
    assert.equal(summary.outcome, "success");
    decidedBySweep.push(seen);
    if (sweep < 3) {
      assert.deepEqual(
        [(await reviewed.get(rows[1]!.messageId))?.outcome, (await reviewed.get(rows[1]!.messageId))?.attempts],
        ["retrying", sweep],
      );
      assert.equal((await reviewed.getCursor())?.beforeId, rows[0]!.messageId);
    } else if (sweep === 3) {
      assert.deepEqual(
        [(await reviewed.get(rows[1]!.messageId))?.outcome, (await reviewed.get(rows[1]!.messageId))?.attempts],
        ["failed", 3],
      );
      assert.equal((await reviewed.getCursor())?.beforeId, rows[9]!.messageId);
    }
  }

  assert.equal(brokenCalls, 3);
  assert.deepEqual(decidedBySweep, [
    [rows[0]!.messageId, rows[2]!.messageId, rows[3]!.messageId],
    [rows[4]!.messageId, rows[5]!.messageId, rows[6]!.messageId],
    [rows[7]!.messageId, rows[8]!.messageId, rows[9]!.messageId],
    [rows[10]!.messageId, rows[11]!.messageId],
  ]);
  assert.equal(await reviewed.getCursor(), null);
});

it("counts nothing for a mid-sweep outage tail across repeated sweeps when the re-read probe also fails", async () => {
  // 30 rows so 3 sweeps each read 3 healthy windows, then hit a 7-window outage tail,
  // and the first-choice re-read probe of a healthy window also hits the outage.
  const rows = clockRows(30);
  const failedIndices = new Set<number>();
  let sweepReadCount = 0;
  class MidSweepOutagePegasus extends KeysetStreamPegasus {
    override async getWindow(windowId: string): Promise<WhatsAppWindowDetail | null> {
      sweepReadCount++;
      if (sweepReadCount > 3) {
        const idx = rows.findIndex((r) => `wa:${r.messageId}` === windowId);
        if (idx >= 0) {
          failedIndices.add(idx);
        }
        throw new Error("HTTP 429 rate limited mid-sweep");
      }
      return await super.getWindow(windowId);
    }
  }
  const pegasus = new MidSweepOutagePegasus(rows, 100);
  const reviewed = new MemoryReviewedStore();

  for (let sweep = 1; sweep <= 3; sweep++) {
    sweepReadCount = 0;
    const seen: string[] = [];
    const summary = await runWhatsAppClassifier({
      config: testConfig({ dryRun: false, batch: 10, scanPages: 5 }),
      pegasus,
      reviewed,
      runAgentFn: async (_opts, ctx) => {
        for (const win of ctx.windows) {
          seen.push(...win.targetMessageIds);
          await ctx.callTool("leave_messages", {
            windowId: win.windowId,
            messageIds: win.targetMessageIds,
            reason: "Decided before mid-sweep outage.",
          });
        }
        return { outcome: "success", completed: true, costUsd: 0.01, turns: 1, summary: "Done." };
      },
    });
    assert.equal(summary.outcome, "success");
    assert.equal(seen.length, 3);
    assert.equal(summary.failed, 7);
    // 3 healthy + 7 failed + 1 failed first-choice re-read probe.
    assert.equal(sweepReadCount, 11);
    const tailStart = sweep * 3;
    // Cursor stays before the first failed tail window (at the last decided window).
    assert.equal((await reviewed.getCursor())?.beforeId, rows[tailStart - 1]!.messageId);
    // None of the 7 failed tail windows gained an attempt or was closed.
    for (let i = tailStart; i < tailStart + 7; i++) {
      assert.equal(await reviewed.get(rows[i]!.messageId), undefined);
    }
  }

  // Every message that ever hit the outage tail stays uncounted and open.
  assert.ok(failedIndices.size >= 7);
  for (let i = 9; i < 16; i++) {
    assert.equal(await reviewed.get(rows[i]!.messageId), undefined);
  }
});

it("counts a bad window that is last in its sweep when the re-read probe answers", async () => {
  const rows = clockRows(6);
  const brokenId = rows[3]!.messageId;
  const seenReads = new Set<string>();
  let reReadProbeCalls = 0;
  class TailBrokenPegasus extends KeysetStreamPegasus {
    override async getWindow(windowId: string): Promise<WhatsAppWindowDetail | null> {
      if (windowId === `wa:${brokenId}`) {
        throw new Error("HTTP 500 on last window");
      }
      if (seenReads.has(windowId)) {
        reReadProbeCalls++;
      } else {
        seenReads.add(windowId);
      }
      return await super.getWindow(windowId);
    }
  }
  const pegasus = new TailBrokenPegasus(rows, 100);
  const reviewed = new MemoryReviewedStore();

  // Sweep 1 (batch=4): rows[0..2] read, rows[3] fails last -> first-choice re-read probe succeeds -> counted in same sweep.
  const first = await runWhatsAppClassifier({
    config: testConfig({ dryRun: false, batch: 4, scanPages: 5 }),
    pegasus,
    reviewed,
    runAgentFn: async (_opts, ctx) => {
      for (const win of ctx.windows) {
        await ctx.callTool("leave_messages", {
          windowId: win.windowId,
          messageIds: win.targetMessageIds,
          reason: "Decided.",
        });
      }
      return { outcome: "success", completed: true, costUsd: 0.01, turns: 1, summary: "Done." };
    },
  });
  assert.equal(first.outcome, "success");
  assert.equal(reReadProbeCalls, 1);
  assert.deepEqual([(await reviewed.get(brokenId))?.outcome, (await reviewed.get(brokenId))?.attempts], ["retrying", 1]);
  assert.equal((await reviewed.getCursor())?.beforeId, rows[2]!.messageId);
});

it("probes by window read: second choice closes ten broken windows before an eleventh, first choice re-reads an earlier healthy window", async () => {
  // 1. Second choice (no healthy window in sweep): ten broken windows + eleventh healthy beyond batch=10.
  //    Probe reads eleventh -> succeeds -> each of the ten counts 1/2/3, closes on sweep 3, sweep 4 reads eleventh.
  const rows = clockRows(11);
  const brokenSet = new Set(rows.slice(0, 10).map((r) => `wa:${r.messageId}`));
  let eleventhFails = false;
  let eleventhReads = 0;
  class TenBrokenPegasus extends KeysetStreamPegasus {
    override async getWindow(windowId: string): Promise<WhatsAppWindowDetail | null> {
      if (brokenSet.has(windowId)) {
        throw new Error("Broken chat window");
      }
      if (windowId === `wa:${rows[10]!.messageId}`) {
        eleventhReads++;
        if (eleventhFails) {
          throw new Error("HTTP 503 outage on probe window");
        }
      }
      return await super.getWindow(windowId);
    }
  }

  const answeringPegasus = new TenBrokenPegasus(rows, 100);
  const answeringReviewed = new MemoryReviewedStore();
  for (let sweep = 1; sweep <= 3; sweep++) {
    const res = await runWhatsAppClassifier({
      config: testConfig({ dryRun: false, batch: 10, scanPages: 5 }),
      pegasus: answeringPegasus,
      reviewed: answeringReviewed,
      runAgentFn: async () => {
        throw new Error("Model should not be called when all 10 windows failed read");
      },
    });
    assert.equal(res.outcome, "failed: window evidence unavailable");
    assert.equal(res.failed, 10);
    for (const row of rows.slice(0, 10)) {
      assert.deepEqual(
        [(await answeringReviewed.get(row.messageId))?.outcome, (await answeringReviewed.get(row.messageId))?.attempts],
        [sweep < 3 ? "retrying" : "failed", sweep],
      );
    }
    // Probe window itself is never recorded or added to the batch.
    assert.equal(await answeringReviewed.get(rows[10]!.messageId), undefined);
    assert.equal(
      (await answeringReviewed.getCursor())?.beforeId ?? null,
      sweep < 3 ? null : rows[9]!.messageId,
    );
  }
  assert.equal(eleventhReads, 3);

  const fourthSeen: string[] = [];
  const fourth = await runWhatsAppClassifier({
    config: testConfig({ dryRun: false, batch: 10, scanPages: 5 }),
    pegasus: answeringPegasus,
    reviewed: answeringReviewed,
    runAgentFn: async (_opts, ctx) => {
      for (const win of ctx.windows) {
        fourthSeen.push(...win.targetMessageIds);
        await ctx.callTool("leave_messages", {
          windowId: win.windowId,
          messageIds: win.targetMessageIds,
          reason: "Decided eleventh window.",
        });
      }
      return { outcome: "success", completed: true, costUsd: 0.01, turns: 1, summary: "Done." };
    },
  });
  assert.equal(fourth.outcome, "success");
  assert.deepEqual(fourthSeen, [rows[10]!.messageId]);
  assert.equal(await answeringReviewed.getCursor(), null);

  // 2. Same ten broken windows with the eleventh probe window also failing: nothing counted over 3 sweeps.
  eleventhFails = true;
  eleventhReads = 0;
  const outagePegasus = new TenBrokenPegasus(rows, 100);
  const outageReviewed = new MemoryReviewedStore();
  for (let sweep = 1; sweep <= 3; sweep++) {
    const res = await runWhatsAppClassifier({
      config: testConfig({ dryRun: false, batch: 10, scanPages: 5 }),
      pegasus: outagePegasus,
      reviewed: outageReviewed,
      runAgentFn: async () => {
        throw new Error("Model should not be called when all 10 windows failed read");
      },
    });
    assert.equal(res.outcome, "failed: window evidence unavailable");
    assert.equal(await outageReviewed.getCursor(), null);
    for (const row of rows.slice(0, 10)) {
      assert.equal(await outageReviewed.get(row.messageId), undefined);
    }
  }
  assert.equal(eleventhReads, 3);

  // 3. First choice: healthy window first, then 9 broken after it.
  //    (a) Re-read of the healthy window succeeds -> all 9 broken count attempt 1.
  //    (b) Re-read of the healthy window fails (outage began mid-sweep) -> none of the 9 counts.
  const mixedRows = clockRows(10);
  const tailBroken = new Set(mixedRows.slice(1).map((r) => `wa:${r.messageId}`));
  for (const reReadFails of [false, true]) {
    let healthyReads = 0;
    class FirstChoiceProbePegasus extends KeysetStreamPegasus {
      override async getWindow(windowId: string): Promise<WhatsAppWindowDetail | null> {
        if (tailBroken.has(windowId)) {
          throw new Error("Failed tail read");
        }
        if (windowId === `wa:${mixedRows[0]!.messageId}`) {
          healthyReads++;
          if (reReadFails && healthyReads >= 2) {
            throw new Error("HTTP 503 outage on re-read probe");
          }
        }
        return await super.getWindow(windowId);
      }
    }
    const pegasus = new FirstChoiceProbePegasus(mixedRows, 100);
    const reviewed = new MemoryReviewedStore();
    const res = await runWhatsAppClassifier({
      config: testConfig({ dryRun: false, batch: 10, scanPages: 5 }),
      pegasus,
      reviewed,
      runAgentFn: async (_opts, ctx) => {
        assert.equal(ctx.windows.length, 1);
        await ctx.callTool("leave_messages", {
          windowId: ctx.windows[0]!.windowId,
          messageIds: ctx.windows[0]!.targetMessageIds,
          reason: "Decided healthy window.",
        });
        return { outcome: "success", completed: true, costUsd: 0.01, turns: 1, summary: "Done." };
      },
    });
    assert.equal(res.outcome, "success");
    assert.equal(healthyReads, 2);
    assert.equal((await reviewed.get(mixedRows[0]!.messageId))?.outcome, "reviewed");
    for (const row of mixedRows.slice(1)) {
      if (reReadFails) {
        assert.equal(await reviewed.get(row.messageId), undefined);
      } else {
        assert.deepEqual([(await reviewed.get(row.messageId))?.outcome, (await reviewed.get(row.messageId))?.attempts], ["retrying", 1]);
      }
    }
  }
});

it("counts a null window read when the probe window reads and counts nothing when the probe fails", async () => {
  const rows = clockRows(2);
  let probeThrows = false;
  class NullWindowPegasus extends KeysetStreamPegasus {
    override async getWindow(windowId: string): Promise<WhatsAppWindowDetail | null> {
      if (windowId === `wa:${rows[0]!.messageId}`) {
        return null;
      }
      if (probeThrows) {
        throw new Error("HTTP 503 outage on probe window");
      }
      return await super.getWindow(windowId);
    }
  }

  // 1. Second-choice probe reads rows[1] and succeeds (batch=1): null window counts 1/2/3 and closes on sweep 3.
  const pegasusA = new NullWindowPegasus(rows, 100);
  const reviewedA = new MemoryReviewedStore();
  for (let sweep = 1; sweep <= 3; sweep++) {
    const res = await runWhatsAppClassifier({
      config: testConfig({ dryRun: false, batch: 1, scanPages: 5 }),
      pegasus: pegasusA,
      reviewed: reviewedA,
      runAgentFn: async () => {
        throw new Error("Model must not be called when the only window returned null");
      },
    });
    assert.equal(res.outcome, "failed: window evidence unavailable");
    assert.deepEqual(
      [(await reviewedA.get(rows[0]!.messageId))?.outcome, (await reviewedA.get(rows[0]!.messageId))?.attempts],
      [sweep < 3 ? "retrying" : "failed", sweep],
    );
    assert.equal((await reviewedA.getCursor())?.beforeId ?? null, sweep < 3 ? null : rows[0]!.messageId);
  }

  // 2. Probe window throws: null window counts zero attempts over 3 sweeps and cursor stays unmoved.
  probeThrows = true;
  const pegasusB = new NullWindowPegasus(rows, 100);
  const reviewedB = new MemoryReviewedStore();
  for (let sweep = 1; sweep <= 3; sweep++) {
    const res = await runWhatsAppClassifier({
      config: testConfig({ dryRun: false, batch: 1, scanPages: 5 }),
      pegasus: pegasusB,
      reviewed: reviewedB,
      runAgentFn: async () => {
        throw new Error("Model must not be called when the only window returned null");
      },
    });
    assert.equal(res.outcome, "failed: window evidence unavailable");
    assert.equal(await reviewedB.get(rows[0]!.messageId), undefined);
    assert.equal(await reviewedB.getCursor(), null);
  }
});

it("does not let a cached read_window continuation page prove Pegasus answered after a failed re-read", async () => {
  // W0 has 8 large messages in its chat so read_window splits into >=2 pages (>20KB).
  // W1 is a second window in another chat.
  const chat0 = "20000000-0000-4000-8000-000000008800";
  const w0Target: SyntheticStreamRow = {
    messageId: "40000000-0000-4000-8000-000000008801",
    chatId: chat0,
    chatName: "Large Chat",
    timestampUtc: "2026-12-05T10:10:00Z",
    body: "A".repeat(3800),
    version: 1,
  };
  const w0Context: SyntheticStreamRow[] = Array.from({ length: 7 }, (_, i) => ({
    messageId: `40000000-0000-4000-8000-00000000881${i}`,
    chatId: chat0,
    chatName: "Large Chat",
    timestampUtc: `2026-12-05T10:0${i}:00Z`,
    body: "B".repeat(3800),
    version: 1,
    decided: true,
  }));
  const w1Target: SyntheticStreamRow = {
    messageId: "40000000-0000-4000-8000-000000008802",
    chatId: "20000000-0000-4000-8000-000000008802",
    chatName: "Second Chat",
    timestampUtc: "2026-12-05T10:09:00Z",
    body: "Second window",
    version: 1,
  };
  let outageStarted = false;
  class ContinuationOutagePegasus extends KeysetStreamPegasus {
    override async getWindow(windowId: string): Promise<WhatsAppWindowDetail | null> {
      if (outageStarted) {
        throw new Error("HTTP 503 outage after W0 read");
      }
      return await super.getWindow(windowId);
    }
  }
  const pegasus = new ContinuationOutagePegasus([w0Target, ...w0Context, w1Target], 100);
  const reviewed = new MemoryReviewedStore();

  const summary = await runWhatsAppClassifier({
    config: testConfig({ dryRun: false, batch: 2, scanPages: 5 }),
    pegasus,
    reviewed,
    runAgentFn: async (_opts, ctx) => {
      assert.equal(ctx.windows.length, 2);
      const w0Id = ctx.windows[0]!.windowId;
      const w1Id = ctx.windows[1]!.windowId;

      // 1. Fresh read_window(W0) calls Pegasus and returns page 0 with hasMore=true.
      const page0Res = await ctx.callTool("read_window", { windowId: w0Id });
      assert.equal(page0Res.isError, false);
      const page0 = JSON.parse(page0Res.text) as { page: { hasMore: boolean; nextCursor: string | null } };
      assert.equal(page0.page.hasMore, true);
      assert.equal(page0.page.nextCursor, "1");

      // 2. Outage starts: read_window(W1) throws.
      outageStarted = true;
      const w1Res = await ctx.callTool("read_window", { windowId: w1Id });
      assert.equal(w1Res.isError, true);

      // 3. Cached continuation page of W0 succeeds WITHOUT calling Pegasus; must NOT prove W1's failure.
      const callsBefore = pegasus.getWindowCalls;
      const page1Res = await ctx.callTool("read_window", { windowId: w0Id, cursor: "1" });
      assert.equal(page1Res.isError, false);
      assert.equal(pegasus.getWindowCalls, callsBefore);

      // 4. Decide W0 and stop early.
      await ctx.callTool("leave_messages", {
        windowId: w0Id,
        messageIds: ctx.windows[0]!.targetMessageIds,
        reason: "Decided W0.",
      });
      return { outcome: "error_max_turns", completed: false, costUsd: 0.01, turns: 3, summary: undefined };
    },
  });
  assert.equal(summary.outcome, "error_max_turns");
  assert.equal((await reviewed.get(w0Target.messageId))?.outcome, "reviewed");
  assert.equal(await reviewed.get(w1Target.messageId), undefined);
  assert.equal((await reviewed.getCursor())?.beforeId, w0Target.messageId);
});

it("counts a failed model re-read only when a later read_window in the same run returns content", async () => {
  // 1. Collection reads B, then the model's re-read of B throws with no later read_window succeeding:
  //    three sweeps record zero attempts, do not close B, and keep the cursor before B.
  const rowsA = clockRows(2);
  let collectingA = true;
  class PostCollectOutagePegasus extends KeysetStreamPegasus {
    override async getWindow(windowId: string): Promise<WhatsAppWindowDetail | null> {
      if (!collectingA) {
        throw new Error("HTTP 503 outage during model read_window");
      }
      return await super.getWindow(windowId);
    }
  }
  const pegasusA = new PostCollectOutagePegasus(rowsA, 100);
  const reviewedA = new MemoryReviewedStore();
  for (const [sweep, completed] of [[1, false], [2, true], [3, false]] as const) {
    collectingA = true;
    const summary = await runWhatsAppClassifier({
      config: testConfig({ dryRun: false, batch: 1, scanPages: 5 }),
      pegasus: pegasusA,
      reviewed: reviewedA,
      runAgentFn: async (_opts, ctx) => {
        collectingA = false;
        const reread = await ctx.callTool("read_window", { windowId: ctx.windows[0]!.windowId });
        assert.equal(reread.isError, true);
        return completed
          ? { outcome: "success", completed: true, costUsd: 0.01, turns: 1, summary: "Gave up on outage." }
          : { outcome: "error_max_turns", completed: false, costUsd: 0.01, turns: 1, summary: undefined };
      },
    });
    assert.equal(summary.failed, 1, `sweep ${sweep}`);
    assert.equal(await reviewedA.get(rowsA[0]!.messageId), undefined, `B must stay uncounted on sweep ${sweep}`);
    assert.equal(await reviewedA.getCursor(), null, `cursor must stay before B on sweep ${sweep}`);
  }

  // 2. Collection reads B and C; the model's re-read of B throws, then read_window(C) succeeds and decides C:
  //    a later read_window returned content, so B counts an attempt.
  const rowsB = clockRows(2);
  let collectingB = true;
  class OneBrokenRereadPegasus extends KeysetStreamPegasus {
    override async getWindow(windowId: string): Promise<WhatsAppWindowDetail | null> {
      if (!collectingB && windowId === `wa:${rowsB[0]!.messageId}`) {
        throw new Error("HTTP 500 on B re-read");
      }
      return await super.getWindow(windowId);
    }
  }
  const pegasusB = new OneBrokenRereadPegasus(rowsB, 100);
  const reviewedB = new MemoryReviewedStore();
  const resB = await runWhatsAppClassifier({
    config: testConfig({ dryRun: false, batch: 2, scanPages: 5 }),
    pegasus: pegasusB,
    reviewed: reviewedB,
    runAgentFn: async (_opts, ctx) => {
      collectingB = false;
      const rereadB = await ctx.callTool("read_window", { windowId: ctx.windows[0]!.windowId });
      assert.equal(rereadB.isError, true);
      const rereadC = await ctx.callTool("read_window", { windowId: ctx.windows[1]!.windowId });
      assert.equal(rereadC.isError, false);
      await ctx.callTool("leave_messages", {
        windowId: ctx.windows[1]!.windowId,
        messageIds: ctx.windows[1]!.targetMessageIds,
        reason: "Decided C.",
      });
      return { outcome: "error_max_turns", completed: false, costUsd: 0.01, turns: 2, summary: undefined };
    },
  });
  assert.equal(resB.outcome, "error_max_turns");
  assert.deepEqual(
    [(await reviewedB.get(rowsB[0]!.messageId))?.outcome, (await reviewedB.get(rowsB[0]!.messageId))?.attempts],
    ["retrying", 1],
  );
  assert.equal((await reviewedB.get(rowsB[1]!.messageId))?.outcome, "reviewed");
  assert.equal(await reviewedB.getCursor(), null);
});

it("counts nothing on model error with nothing opened, counts only opened undecided windows on cut-short runs, and leaves throws unchanged", async () => {
  // 1. Model outage (error with nothing opened) across 4 sweeps: zero attempts, nothing closed, cursor unmoved.
  const outageRows = clockRows(4);
  const outagePegasus = new KeysetStreamPegasus(outageRows, 100);
  const outageReviewed = new MemoryReviewedStore();
  for (let sweep = 1; sweep <= 4; sweep++) {
    const res = await runWhatsAppClassifier({
      config: testConfig({ dryRun: false, batch: 4, scanPages: 5 }),
      pegasus: outagePegasus,
      reviewed: outageReviewed,
      runAgentFn: async () => ({
        outcome: "error",
        completed: false,
        costUsd: 0,
        turns: 0,
        summary: undefined,
      }),
    });
    assert.equal(res.outcome, "error");
    assert.equal(res.verdicts, 0);
    assert.equal(await outageReviewed.getCursor(), null);
    for (const row of outageRows) {
      assert.equal(await outageReviewed.get(row.messageId), undefined);
    }
  }

  // 2. error_max_turns with 1 of 10 windows opened (and no verdict) across 3 sweeps:
  // only the opened window is set aside on sweep 3; the other 9 keep 0 attempts and are offered on sweep 4.
  const tenRows = clockRows(10);
  const tenPegasus = new KeysetStreamPegasus(tenRows, 100);
  const tenReviewed = new MemoryReviewedStore();
  for (let attempt = 1; attempt <= 3; attempt++) {
    const res = await runWhatsAppClassifier({
      config: testConfig({ dryRun: false, batch: 10, scanPages: 5 }),
      pegasus: tenPegasus,
      reviewed: tenReviewed,
      runAgentFn: async (_opts, ctx) => {
        const opened = await ctx.callTool("read_window", { windowId: ctx.windows[0]!.windowId });
        assert.equal(opened.isError, false);
        return {
          outcome: "error_max_turns",
          completed: false,
          costUsd: 2.0,
          turns: 10,
          summary: undefined,
        };
      },
    });
    assert.equal(res.outcome, "error_max_turns");
    assert.equal(res.verdicts, 0);
    assert.deepEqual(
      [(await tenReviewed.get(tenRows[0]!.messageId))?.outcome, (await tenReviewed.get(tenRows[0]!.messageId))?.attempts],
      [attempt < 3 ? "retrying" : "failed", attempt],
    );
    for (const row of tenRows.slice(1)) {
      assert.equal(await tenReviewed.get(row.messageId), undefined);
    }
    if (attempt < 3) {
      assert.equal(await tenReviewed.getCursor(), null);
    } else {
      assert.equal((await tenReviewed.getCursor())?.beforeId, tenRows[0]!.messageId);
      const closeItems = tenPegasus.runRecords[tenPegasus.runRecords.length - 1]?.result?.items ?? [];
      assert.equal(closeItems[0]?.action, "set_aside");
    }
  }

  const fourthSeen: string[] = [];
  const fourth = await runWhatsAppClassifier({
    config: testConfig({ dryRun: false, batch: 10, scanPages: 5 }),
    pegasus: tenPegasus,
    reviewed: tenReviewed,
    runAgentFn: async (_opts, ctx) => {
      for (const win of ctx.windows) {
        fourthSeen.push(...win.targetMessageIds);
        await ctx.callTool("leave_messages", {
          windowId: win.windowId,
          messageIds: win.targetMessageIds,
          reason: "Decided remaining nine.",
        });
      }
      return { outcome: "success", completed: true, costUsd: 0.01, turns: 1, summary: "Done." };
    },
  });
  assert.equal(fourth.outcome, "success");
  assert.deepEqual(fourthSeen, tenRows.slice(1).map((r) => r.messageId));

  // 3. error_max_turns where the model opened W3 without a verdict and decided W4:
  // W3 counts attempt 1, W4 is reviewed, unopened windows count nothing, cursor stays before W3.
  const mixedRows = clockRows(6);
  const mixedPegasus = new KeysetStreamPegasus(mixedRows, 100);
  const mixedReviewed = new MemoryReviewedStore();
  const mixed = await runWhatsAppClassifier({
    config: testConfig({ dryRun: false, batch: 6, scanPages: 5 }),
    pegasus: mixedPegasus,
    reviewed: mixedReviewed,
    runAgentFn: async (_opts, ctx) => {
      // Decide W0..W2, open W3 without deciding it, open & decide W4, never open W5.
      for (const win of ctx.windows.slice(0, 3)) {
        await ctx.callTool("leave_messages", {
          windowId: win.windowId,
          messageIds: win.targetMessageIds,
          reason: "Decided.",
        });
      }
      const openedW3 = await ctx.callTool("read_window", { windowId: ctx.windows[3]!.windowId });
      assert.equal(openedW3.isError, false);
      const openedW4 = await ctx.callTool("read_window", { windowId: ctx.windows[4]!.windowId });
      assert.equal(openedW4.isError, false);
      await ctx.callTool("leave_messages", {
        windowId: ctx.windows[4]!.windowId,
        messageIds: ctx.windows[4]!.targetMessageIds,
        reason: "Decided W4.",
      });
      return { outcome: "error_max_turns", completed: false, costUsd: 1.0, turns: 10, summary: undefined };
    },
  });
  assert.equal(mixed.outcome, "error_max_turns");
  assert.deepEqual(
    [(await mixedReviewed.get(mixedRows[3]!.messageId))?.outcome, (await mixedReviewed.get(mixedRows[3]!.messageId))?.attempts],
    ["retrying", 1],
  );
  assert.equal((await mixedReviewed.get(mixedRows[4]!.messageId))?.outcome, "reviewed");
  assert.equal(await mixedReviewed.get(mixedRows[5]!.messageId), undefined);
  assert.equal((await mixedReviewed.getCursor())?.beforeId, mixedRows[2]!.messageId);

  // 4. A throw from the model driver leaves attempts and cursor untouched as before.
  const throwRows = clockRows(4);
  const throwReviewed = new MemoryReviewedStore();
  const thrown = await runWhatsAppClassifier({
    config: testConfig({ dryRun: false, batch: 2, scanPages: 5 }),
    pegasus: new KeysetStreamPegasus(throwRows, 100),
    reviewed: throwReviewed,
    runAgentFn: async () => {
      throw new Error("Anthropic 503");
    },
  });
  assert.match(thrown.outcome, /^failed: Anthropic 503/);
  assert.equal(await throwReviewed.get(throwRows[0]!.messageId), undefined);
  assert.equal(await throwReviewed.get(throwRows[1]!.messageId), undefined);
  assert.equal(await throwReviewed.getCursor(), null);
});

it("keeps the saved place before an undecided same-instant row ordered by SQL Server uniqueidentifier order", async () => {
  const instant = "2026-12-05T10:00:00Z";
  // Saved place S has already left the list. Three remaining rows share S's
  // timestamp and are returned in explicit SQL Server uniqueidentifier DESC
  // order (last 6 bytes first: ...0002 > ...0001 > ...0000), NOT string order
  // (where Z "9000..." > S "5000...").
  const savedPlace = { beforeUtc: instant, beforeId: "50000000-0000-4000-8000-000000000002" };
  const orderedRows: SyntheticStreamRow[] = [
    {
      messageId: "90000000-0000-4000-8000-000000000001",
      chatId: "20000000-0000-4000-8000-000000009001",
      chatName: "Row Z",
      timestampUtc: instant,
      body: "Row Z",
      version: 1,
    },
    {
      messageId: "20000000-0000-4000-8000-000000000000",
      chatId: "20000000-0000-4000-8000-000000009002",
      chatName: "Row L1",
      timestampUtc: instant,
      body: "Row L1",
      version: 1,
    },
    {
      messageId: "10000000-0000-4000-8000-000000000000",
      chatId: "20000000-0000-4000-8000-000000009003",
      chatName: "Row L2",
      timestampUtc: instant,
      body: "Row L2",
      version: 1,
    },
  ];
  const rowIndex = (id: string) => orderedRows.findIndex((r) => r.messageId === id);
  class ExplicitOrderPegasus extends KeysetStreamPegasus {
    override async listEligibleWindows(
      _limit = 100,
      cursor?: { beforeUtc: string; beforeId: string } | null,
    ): Promise<WhatsAppEligibleWindowPage> {
      this.listCalls++;
      let start = 0;
      if (cursor) {
        if (cursor.beforeId === savedPlace.beforeId) {
          start = 0;
        } else {
          const idx = rowIndex(cursor.beforeId);
          start = idx >= 0 ? idx + 1 : orderedRows.length;
        }
      }
      const slice = orderedRows.slice(start);
      return {
        items: slice.map((r) => ({
          windowId: `wa:${r.messageId}`,
          chatId: r.chatId,
          chatName: r.chatName,
          chatIsGroup: true,
          auditCategory: "Business",
          confirmedContacts: [],
          targetMessageIds: [r.messageId],
          messageCount: 1,
          latestTargetUtc: r.timestampUtc,
          anchorCursor: { beforeUtc: r.timestampUtc, beforeId: r.messageId },
          anchorFingerprint: messageFingerprint({
            messageId: r.messageId,
            version: r.version,
            triageDisposition: "Undecided",
            linkedCaseIds: [],
            endedCaseIds: [],
            revoked: false,
          }),
        })),
        awaitingDecisionCount: slice.length,
        nextCursor: null,
      };
    }
  }

  const pegasus = new ExplicitOrderPegasus(orderedRows, 100);
  const reviewed = new MemoryReviewedStore();
  await reviewed.setCursor(savedPlace);

  // Sweep 1 ends early with Z undecided and the two later rows decided: saved place must not pass Z.
  const first = await runWhatsAppClassifier({
    config: testConfig({ dryRun: false, batch: 10, scanPages: 5 }),
    pegasus,
    reviewed,
    runAgentFn: async (_opts, ctx) => {
      for (const win of ctx.windows.slice(1)) {
        await ctx.callTool("leave_messages", {
          windowId: win.windowId,
          messageIds: win.targetMessageIds,
          reason: "Decided later row.",
        });
      }
      return { outcome: "error_max_turns", completed: false, costUsd: 0.5, turns: 10, summary: undefined };
    },
  });
  assert.equal(first.outcome, "error_max_turns");
  assert.deepEqual(await reviewed.getCursor(), savedPlace);

  // Sweep 2 immediately offers Z again and finishes at null once Z is decided.
  const secondSeen: string[] = [];
  const second = await runWhatsAppClassifier({
    config: testConfig({ dryRun: false, batch: 10, scanPages: 5 }),
    pegasus,
    reviewed,
    runAgentFn: async (_opts, ctx) => {
      for (const win of ctx.windows) {
        secondSeen.push(...win.targetMessageIds);
        await ctx.callTool("leave_messages", {
          windowId: win.windowId,
          messageIds: win.targetMessageIds,
          reason: "Decided Z.",
        });
      }
      return { outcome: "success", completed: true, costUsd: 0.01, turns: 1, summary: "Done." };
    },
  });
  assert.equal(second.outcome, "success");
  assert.deepEqual(secondSeen, [orderedRows[0]!.messageId]);
  assert.equal(await reviewed.getCursor(), null);
});

it("counts abstaining windows toward the batch cap of ten", async () => {
  const rows = clockRows(15).map((row) => ({ ...row, failHydration: true }));
  const pegasus = new KeysetStreamPegasus(rows, 100);
  const reviewed = new MemoryReviewedStore();

  const first = await runWhatsAppClassifier({
    config: testConfig({ dryRun: false, batch: 10, scanPages: 5 }),
    pegasus,
    reviewed,
    runAgentFn: async () => {
      throw new Error("Model must not be called when all windows abstained");
    },
  });
  assert.equal(first.outcome, "success");
  assert.equal(first.verdicts, 10);
  assert.equal(first.failed, 0);
  assert.equal(pegasus.getWindowCalls, 10);
  assert.equal((await reviewed.getCursor())?.beforeId, rows[9]!.messageId);
  assert.equal((await reviewed.get(rows[9]!.messageId))?.outcome, "reviewed");
  assert.equal(await reviewed.get(rows[10]!.messageId), undefined);

  pegasus.getWindowCalls = 0;
  const second = await runWhatsAppClassifier({
    config: testConfig({ dryRun: false, batch: 10, scanPages: 5 }),
    pegasus,
    reviewed,
    runAgentFn: async () => {
      throw new Error("Model must not be called when all windows abstained");
    },
  });
  assert.equal(second.outcome, "success");
  assert.equal(second.verdicts, 5);
  assert.equal(pegasus.getWindowCalls, 5);
  assert.equal(await reviewed.getCursor(), null);
});
