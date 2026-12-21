import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, it } from "node:test";
import type { WhatsAppClassifierPegasus } from "../src/contract.js";
import { FixtureWhatsAppPegasus, parseReplayFixture, type ReplayFixture } from "../src/fixture.js";
import { newOutcomes } from "../src/runs.js";
import {
  BodyLimit,
  createWhatsAppClassifierTools,
  PdfTextLimit,
  ReadWindowMaxResponseChars,
  ToolNames,
  type WhatsAppWindowReadPage,
} from "../src/tools.js";

function loadSyntheticFixture(): ReplayFixture {
  const path = resolve(process.cwd(), "fixtures/synthetic-smoke.json");
  return parseReplayFixture(JSON.parse(readFileSync(path, "utf8")));
}

async function setupTools(options: { dryRun?: boolean; fixture?: ReplayFixture } = {}) {
  const fixture = options.fixture ?? loadSyntheticFixture();
  const pegasus = new FixtureWhatsAppPegasus(fixture, { dryRun: options.dryRun ?? false });
  const page = await pegasus.listEligibleWindows();
  const batch = new Map(page.items.map((w) => [w.windowId, w]));
  const outcomes = newOutcomes();
  const tools = createWhatsAppClassifierTools({
    runId: "test-run-1",
    pegasus,
    batch,
    outcomes,
    dryRun: options.dryRun ?? false,
    log: () => {},
    now: () => "2026-12-08T03:30:00Z",
  });

  const call = async (name: string, args: Record<string, unknown>) => {
    const found = tools.find((t) => t.name === name);
    assert.ok(found, `Expected tool '${name}' to exist.`);
    const res = await (
      found.handler as unknown as (
        toolArgs: unknown,
        extra: unknown,
      ) => Promise<{ content: { type: string; text?: string }[]; isError?: boolean }>
    )(args, {});
    return {
      text: res.content.map((b) => b.text ?? "").join(""),
      isError: res.isError === true,
    };
  };

  return { fixture, pegasus, batch, outcomes, tools, call };
}

describe("WhatsApp classifier tools", () => {
  it("exposes strictly the seven allowed tools (no create_case, close_case, unlink, or send)", async () => {
    const { tools } = await setupTools();
    assert.deepEqual(
      tools.map((t) => t.name),
      [...ToolNames],
    );
    for (const forbidden of ["create_case", "close_case", "unlink_case", "send_message", "file_to_case", "record_chase", "open_query"]) {
      assert.equal(tools.some((t) => t.name === forbidden), false);
    }
  });

  it("enforces cancellation abstention unconditionally on both link_case and mark_no_case", async () => {
    const { call, outcomes, pegasus } = await setupTools();
    await call("read_window", { windowId: "W-SYN-05" });

    const linkRes = await call("link_case", {
      windowId: "W-SYN-05",
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: ["40000000-0000-4000-8000-000000000005"],
      reason: "Attempt link on cancellation",
    });
    assert.equal(linkRes.isError, true);
    assert.match(linkRes.text, /cancellation wording/i);
    assert.equal(pegasus.writes.length, 0);
    assert.equal(outcomes.decisions.get("40000000-0000-4000-8000-000000000005")?.action, "abstain");
    assert.equal(outcomes.acts.get("40000000-0000-4000-8000-000000000005")?.action, "left_for_staff");

    const markRes = await call("mark_no_case", {
      windowId: "W-SYN-05",
      messageIds: ["40000000-0000-4000-8000-000000000005"],
      decision: "NoCaseNeeded",
      reason: "Attempt mark on cancellation",
    });
    assert.equal(markRes.isError, true);
    assert.equal(pegasus.writes.length, 0);
  });

  it("refuses linking to an unknown or archived Case and accepts Cases found via search_cases", async () => {
    const { call, pegasus } = await setupTools();
    await call("read_window", { windowId: "W-SYN-01" });

    const unknown = await call("link_case", {
      windowId: "W-SYN-01",
      caseId: "10000000-0000-4000-8000-000000000002",
      messageIds: ["40000000-0000-4000-8000-000000000001"],
      reason: "Not in candidateCases yet",
    });
    assert.equal(unknown.isError, true);
    assert.match(unknown.text, /not returned as a candidate or search result/i);
    assert.equal(pegasus.writes.length, 0);

    // Search makes the open Case SYN26002 available; archived SYN26005 is never returned by searchCases.
    const archivedSearch = await call("search_cases", { windowId: "W-SYN-01", query: "SYN26005" });
    assert.equal(archivedSearch.isError, false);
    assert.match(archivedSearch.text, /"count": 0/);

    const ok = await call("link_case", {
      windowId: "W-SYN-01",
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: ["40000000-0000-4000-8000-000000000001"],
      reason: "Matched AB12CDE to SYN26001.",
    });
    assert.equal(ok.isError, false);
    assert.equal(pegasus.writes.length, 1);
  });

  it("abstains on terminal-but-unarchived and Triage Case destinations without writing (CS1/CS2)", async () => {
    const fixture = structuredClone(loadSyntheticFixture());
    const w01 = fixture.windows.find((w) => w.windowId === "W-SYN-01");
    assert.ok(w01);
    const terminalCaseId = "10000000-0000-4000-8000-000000000091";
    const triageCaseId = "10000000-0000-4000-8000-000000000092";
    const terminalCase = {
      caseId: terminalCaseId,
      caseReference: "SYN26091",
      registration: "AB12CDE",
      claimant: "Cancelled Job",
      claimNumber: "CLM-91",
      principalCode: "SYN",
      caseType: "Inspection",
      state: "PrincipalCancelled",
      archived: false,
      isTriage: false,
    };
    const triageCase = {
      caseId: triageCaseId,
      caseReference: "TRG26092",
      registration: "AB12CDE",
      claimant: "Triage Job",
      claimNumber: null,
      principalCode: "SYN",
      caseType: "Triage",
      state: "Open",
      archived: false,
      isTriage: true,
    };
    fixture.cases.push(terminalCase, triageCase);
    w01.candidateCases.push(terminalCase, triageCase);

    const { call, outcomes, pegasus } = await setupTools({ fixture });
    await call("read_window", { windowId: "W-SYN-01" });

    const terminalRes = await call("link_case", {
      windowId: "W-SYN-01",
      caseId: terminalCaseId,
      messageIds: ["40000000-0000-4000-8000-000000000001"],
      reason: "Attempt link to terminal unarchived Case.",
    });
    assert.equal(terminalRes.isError, true);
    assert.match(terminalRes.text, /non-linkable state/i);
    assert.equal(pegasus.writes.length, 0);
    assert.equal(outcomes.decisions.get("40000000-0000-4000-8000-000000000001")?.action, "abstain");
    assert.equal(outcomes.acts.get("40000000-0000-4000-8000-000000000001")?.action, "left_for_staff");

    const triageRes = await call("link_case", {
      windowId: "W-SYN-01",
      caseId: triageCaseId,
      messageIds: ["40000000-0000-4000-8000-000000000001"],
      reason: "Attempt link to Triage Case.",
    });
    assert.equal(triageRes.isError, true);
    assert.match(triageRes.text, /Triage Case/i);
    assert.equal(pegasus.writes.length, 0);
  });

  it("refuses to overwrite a staff mark or link made concurrently after listing", async () => {
    const { call, pegasus } = await setupTools();
    await call("read_window", { windowId: "W-SYN-03" });

    // Simulate staff marking the message before the agent writes.
    await pegasus.markNoCase({
      messageIds: ["40000000-0000-4000-8000-000000000003"],
      decision: "PrePegasusCase",
      reason: "Staff decision",
      operationKey: "mcp:staff:concurrent-1",
    });

    const agentWrite = await call("mark_no_case", {
      windowId: "W-SYN-03",
      messageIds: ["40000000-0000-4000-8000-000000000003"],
      decision: "NoCaseNeeded",
      reason: "Agent disagrees",
    });
    assert.equal(agentWrite.isError, true);
    assert.match(agentWrite.text, /already marked/i);
    // Only staff's write exists; agent never overwrote it.
    assert.equal(pegasus.writes.length, 1);
    assert.equal(pegasus.writes[0]?.decision, "PrePegasusCase");
  });

  it("records verdicts without calling Pegasus writes when dryRun is true", async () => {
    const { call, pegasus, outcomes } = await setupTools({ dryRun: true });
    await call("read_window", { windowId: "W-SYN-03" });

    const res = await call("mark_no_case", {
      windowId: "W-SYN-03",
      messageIds: ["40000000-0000-4000-8000-000000000003"],
      decision: "NoCaseNeeded",
      reason: "Greeting only.",
    });
    assert.equal(res.isError, false);
    assert.match(res.text, /^Dry run:/);
    assert.equal(pegasus.writes.length, 0);
    assert.equal(outcomes.decisions.get("40000000-0000-4000-8000-000000000003")?.action, "mark_no_case");
  });

  it("refuses linking one message to a second distinct Case in both live and dryRun modes", async () => {
    for (const dryRun of [false, true]) {
      const { call, pegasus } = await setupTools({ dryRun });
      await call("read_window", { windowId: "W-SYN-06" });

      const first = await call("link_case", {
        windowId: "W-SYN-06",
        caseId: "10000000-0000-4000-8000-000000000003",
        messageIds: ["40000000-0000-4000-8000-000000000006"],
        reason: "First Case link.",
      });
      assert.equal(first.isError, false);

      const second = await call("link_case", {
        windowId: "W-SYN-06",
        caseId: "10000000-0000-4000-8000-000000000004",
        messageIds: ["40000000-0000-4000-8000-000000000006"],
        reason: "Attempt second distinct Case on same message.",
      });
      assert.equal(second.isError, true);
      assert.match(second.text, /already linked/i);
      assert.equal(pegasus.writes.length, dryRun ? 0 : 1);
    }
  });

  it("prevents leave_messages from overwriting a committed link or mark and blocks link -> leave -> mark in both live and dryRun", async () => {
    for (const dryRun of [false, true]) {
      const { call, outcomes, pegasus } = await setupTools({ dryRun });
      await call("read_window", { windowId: "W-SYN-01" });

      const linked = await call("link_case", {
        windowId: "W-SYN-01",
        caseId: "10000000-0000-4000-8000-000000000001",
        messageIds: ["40000000-0000-4000-8000-000000000001"],
        reason: "Matched AB12CDE.",
      });
      assert.equal(linked.isError, false);

      const leaveAfterLink = await call("leave_messages", {
        windowId: "W-SYN-01",
        messageIds: ["40000000-0000-4000-8000-000000000001"],
        reason: "Try to overwrite with abstain.",
      });
      assert.equal(leaveAfterLink.isError, true);
      assert.match(leaveAfterLink.text, /cannot replace a committed link/i);

      const markAfterLeave = await call("mark_no_case", {
        windowId: "W-SYN-01",
        messageIds: ["40000000-0000-4000-8000-000000000001"],
        decision: "NoCaseNeeded",
        reason: "Try to bypass single-decision check.",
      });
      assert.equal(markAfterLeave.isError, true);

      // Original link_case decision and act remain intact.
      const decision = outcomes.decisions.get("40000000-0000-4000-8000-000000000001");
      assert.equal(decision?.action, "link_case");
      assert.equal(outcomes.acts.get("40000000-0000-4000-8000-000000000001")?.action, "linked");
      assert.equal(pegasus.writes.length, dryRun ? 0 : 1);
    }
  });

  it("preserves a committed decision even if a late cancellation refusal occurs on the same target", async () => {
    const fixture = loadSyntheticFixture();
    const w01 = fixture.windows.find((w) => w.windowId === "W-SYN-01");
    assert.ok(w01 && w01.messages[0]);

    const { call, outcomes } = await setupTools({ dryRun: true, fixture });
    await call("read_window", { windowId: "W-SYN-01" });

    const linked = await call("link_case", {
      windowId: "W-SYN-01",
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: ["40000000-0000-4000-8000-000000000001"],
      reason: "Initial committed link.",
    });
    assert.equal(linked.isError, false);

    // Trigger a late write attempt; recordRefusal must never clobber the committed link_case.
    const lateMark = await call("mark_no_case", {
      windowId: "W-SYN-01",
      messageIds: ["40000000-0000-4000-8000-000000000001"],
      decision: "NoCaseNeeded",
      reason: "Late mark attempt.",
    });
    assert.equal(lateMark.isError, true);
    assert.equal(outcomes.decisions.get("40000000-0000-4000-8000-000000000001")?.action, "link_case");
    assert.equal(outcomes.acts.get("40000000-0000-4000-8000-000000000001")?.action, "linked");
  });

  it("blocks both link_case and mark_no_case when PDF text contains cancellation wording, and refuses marking vehicle-bearing messages", async () => {
    const fixture = loadSyntheticFixture();
    const w07 = fixture.windows.find((w) => w.windowId === "W-SYN-07");
    assert.ok(w07 && w07.messages[0]);
    w07.messages[0].pdfText = "Formal notice: please cancel this instruction (AB12CDE).";

    const { call, pegasus } = await setupTools({ fixture });
    await call("read_window", { windowId: "W-SYN-07" });

    const pdfLink = await call("link_case", {
      windowId: "W-SYN-07",
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: ["40000000-0000-4000-8000-000000000007"],
      reason: "Attempt link on PDF cancellation.",
    });
    assert.equal(pdfLink.isError, true);
    assert.match(pdfLink.text, /cancellation wording/i);

    const pdfMark = await call("mark_no_case", {
      windowId: "W-SYN-07",
      messageIds: ["40000000-0000-4000-8000-000000000007"],
      decision: "NoCaseNeeded",
      reason: "Attempt mark on PDF cancellation.",
    });
    assert.equal(pdfMark.isError, true);
    assert.equal(pegasus.writes.length, 0);

    // Post-cutover vehicle-bearing message (W-SYN-06) cannot be marked NoCaseNeeded or PrePegasusCase.
    await call("read_window", { windowId: "W-SYN-06" });
    const markVrmNoCase = await call("mark_no_case", {
      windowId: "W-SYN-06",
      messageIds: ["40000000-0000-4000-8000-000000000006"],
      decision: "NoCaseNeeded",
      reason: "Attempt NoCaseNeeded on vehicle-bearing message.",
    });
    assert.equal(markVrmNoCase.isError, true);
    assert.match(markVrmNoCase.text, /vehicle registration/i);

    const markVrmPrePeg = await call("mark_no_case", {
      windowId: "W-SYN-06",
      messageIds: ["40000000-0000-4000-8000-000000000006"],
      decision: "PrePegasusCase",
      reason: "Attempt PrePegasusCase on post-cutover vehicle-bearing message.",
    });
    assert.equal(markVrmPrePeg.isError, true);
    assert.match(markVrmPrePeg.text, /post-cutover/i);
    assert.equal(pegasus.writes.length, 0);
  });

  it("refuses link_case on picture messages and records abstention for staff", async () => {
    const { call, outcomes, pegasus } = await setupTools();
    await call("read_window", { windowId: "W-SYN-02" });

    const linkImg = await call("link_case", {
      windowId: "W-SYN-02",
      caseId: "10000000-0000-4000-8000-000000000002",
      messageIds: ["40000000-0000-4000-8000-000000000002"],
      reason: "Attempt to link an image message with a plate read.",
    });
    assert.equal(linkImg.isError, true);
    assert.match(linkImg.text, /picture/i);
    assert.equal(pegasus.writes.length, 0);
    assert.equal(outcomes.decisions.get("40000000-0000-4000-8000-000000000002")?.action, "abstain");
    assert.equal(outcomes.acts.get("40000000-0000-4000-8000-000000000002")?.action, "left_for_staff");
  });

  it("pages large read_window responses (64 messages / 58 targets with long text) under ReadWindowMaxResponseChars while preserving full-window safety checks", async () => {
    const base = loadSyntheticFixture();
    const templateWin = base.windows.find((w) => w.windowId === "W-SYN-01");
    assert.ok(templateWin);
    const templateMsg = templateWin.messages[0];
    assert.ok(templateMsg);

    const longBody = `AB12 CDE long engineering update: ${"X".repeat(3200)} END_LONG_BODY`;
    const longPdf = `AUDATEX REPORT HEADER: ${"P".repeat(4800)} END_LONG_PDF`;

    // Build a W006-scale window: 64 chronological messages (3 leading context + 58 targets + 3 trailing context).
    const messages: typeof templateWin.messages = [];
    const targetIds: string[] = [];
    for (let i = 0; i < 64; i++) {
      const id = `50000000-0000-4000-8000-${String(i + 1).padStart(12, "0")}`;
      const isTarget = i >= 3 && i < 61; // 58 targets
      if (isTarget) {
        targetIds.push(id);
      }
      const minute = String(i % 60).padStart(2, "0");
      const hour = String(9 + Math.floor(i / 60)).padStart(2, "0");
      const bodyText = i === 3
        ? `FIRST_TARGET_MARKER ${longBody}`
        : i === 60
          ? `LAST_TARGET_MARKER ${"L".repeat(1200)} END_LAST_TARGET`
          : `Message ${i + 1} update on AB12 CDE with repair status notes (${"N".repeat(650)}).`;
      messages.push({
        ...templateMsg,
        messageId: id,
        timestampUtc: `2026-12-05T${hour}:${minute}:00Z`,
        body: bodyText,
        registrations: isTarget ? ["AB12CDE"] : [],
        isTarget,
        triageDisposition: isTarget ? ("Undecided" as const) : ("NoCaseNeeded" as const),
        ...(i === 30 ? { pdfText: longPdf, fileName: "estimate.pdf", mimeType: "application/pdf" } : {}),
      });
    }

    const largeFixture: ReplayFixture = {
      schemaVersion: 1,
      source: base.source,
      cases: base.cases,
      windows: [
        {
          ...templateWin,
          windowId: "W006",
          targetMessageIds: targetIds,
          messages,
          adjudication: { status: "unadjudicated" },
        },
      ],
    };

    const { call } = await setupTools({ fixture: largeFixture });

    // Walk every read_window page via cursor until page.hasMore is false.
    let cursor: string | null = null;
    let pageCount = 0;
    const seenMessageIds: string[] = [];
    const seenTargetIds: string[] = [];
    let firstTargetBody = "";
    let lastTargetBody = "";
    let pdfSeen = "";
    let firstPageCandidateCount = 0;

    for (;;) {
      const res = await call(
        "read_window",
        cursor !== null ? { windowId: "W006", cursor } : { windowId: "W006" },
      );
      assert.equal(res.isError, false, `read_window failed on page ${pageCount + 1}: ${res.text}`);
      const pageBytes = Buffer.byteLength(res.text, "utf8");
      assert.ok(
        pageBytes <= ReadWindowMaxResponseChars,
        `Page ${pageCount + 1} serialized UTF-8 byte size ${pageBytes} exceeded ReadWindowMaxResponseChars (${ReadWindowMaxResponseChars}).`,
      );
      pageCount++;
      const parsed = JSON.parse(res.text) as WhatsAppWindowReadPage;
      assert.equal(parsed.page.totalMessages, 64);
      if (pageCount === 1) {
        firstPageCandidateCount = parsed.candidateCases.length;
      }
      // Header targetMessageIds is bounded to THIS page's targets (never repeats all 58 on every page).
      assert.deepEqual(
        parsed.summary.targetMessageIds,
        parsed.messages.filter((m) => m.isTarget).map((m) => m.messageId),
      );
      for (const msg of parsed.messages) {
        seenMessageIds.push(msg.messageId);
        if (msg.isTarget) {
          seenTargetIds.push(msg.messageId);
        }
        if (msg.messageId === targetIds[0]) {
          firstTargetBody = msg.body ?? "";
        }
        if (msg.messageId === targetIds[57]) {
          lastTargetBody = msg.body ?? "";
        }
        if (msg.pdfText) {
          pdfSeen = msg.pdfText;
        }
      }
      if (!parsed.page.hasMore) {
        assert.equal(parsed.page.nextCursor, null);
        break;
      }
      assert.ok(parsed.page.nextCursor !== null);
      cursor = parsed.page.nextCursor;
      assert.ok(pageCount < 64, "Paging loop must terminate cleanly");
    }

    assert.ok(pageCount > 1, "64-message long-text window must span multiple bounded pages");
    assert.equal(firstPageCandidateCount, 1);
    assert.equal(seenMessageIds.length, 64);
    assert.equal(new Set(seenMessageIds).size, 64);
    assert.deepEqual(seenTargetIds, targetIds);
    assert.ok(firstTargetBody.includes("FIRST_TARGET_MARKER") && firstTargetBody.includes("END_LONG_BODY"));
    assert.ok(firstTargetBody.length <= BodyLimit + 1);
    assert.ok(lastTargetBody.includes("LAST_TARGET_MARKER") && lastTargetBody.includes("END_LAST_TARGET"));
    assert.ok(pdfSeen.includes("AUDATEX REPORT HEADER") && pdfSeen.includes("END_LONG_PDF"));
    assert.ok(pdfSeen.length <= PdfTextLimit + 1);

    // Invalid cursors are rejected cleanly.
    const badCursor = await call("read_window", { windowId: "W006", cursor: "abc" });
    assert.equal(badCursor.isError, true);
    const oobCursor = await call("read_window", { windowId: "W006", cursor: "64" });
    assert.equal(oobCursor.isError, true);

    // Full-window safety check: cancellation wording on message #64 (last page) MUST
    // still refuse linking target #1 (first page) even if only page 1 was read.
    const cancelFixture = structuredClone(largeFixture);
    const cancelWin = cancelFixture.windows[0];
    assert.ok(cancelWin);
    const lastMsg = cancelWin.messages[63];
    assert.ok(lastMsg);
    lastMsg.body = "Please cancel this inspection — client withdrew.";
    const cancelSetup = await setupTools({ fixture: cancelFixture });
    const firstOnly = await cancelSetup.call("read_window", { windowId: "W006" });
    assert.equal(firstOnly.isError, false);
    const firstTargetId = targetIds[0];
    assert.ok(firstTargetId);
    const blockedLink = await cancelSetup.call("link_case", {
      windowId: "W006",
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: [firstTargetId],
      reason: "Attempt link despite cancellation on last page.",
    });
    assert.equal(blockedLink.isError, true);
    assert.match(blockedLink.text, /cancellation wording/i);
    assert.equal(cancelSetup.pegasus.writes.length, 0);

    // Consistent paged read + full-snapshot pinned expectedVersion protection:
    // Use two real FixtureWhatsAppPegasus backing fixtures so canonical versions match on
    // BOTH read and commit boundaries (including default version=1 when version is omitted).
    const editedTargetId: string = firstTargetId;
    const lateTargetRaw = targetIds[57];
    assert.ok(lateTargetRaw);
    const lateTargetId: string = lateTargetRaw;
    const baseMessage: (typeof templateWin.messages)[number] = templateMsg;

    const beforeFixture = structuredClone(largeFixture);
    const afterFixture = structuredClone(largeFixture);
    const afterWin = afterFixture.windows[0];
    assert.ok(afterWin);
    for (const msg of afterWin.messages) {
      if (msg.messageId === editedTargetId || msg.messageId === lateTargetId) {
        msg.version = 2;
      }
    }
    afterWin.messages.push({
      ...baseMessage,
      messageId: "50000000-0000-4000-8000-000000000999",
      timestampUtc: "2026-12-05T11:59:00Z",
      body: "Late arrival after page 1 read.",
      isTarget: false,
      triageDisposition: "NoCaseNeeded",
      version: 1,
    });

    const beforePegasus = new FixtureWhatsAppPegasus(beforeFixture);
    const afterPegasus = new FixtureWhatsAppPegasus(afterFixture);
    let page1Edited = false;
    const currentBackend = (): FixtureWhatsAppPegasus => (page1Edited ? afterPegasus : beforePegasus);
    const editPegasus: WhatsAppClassifierPegasus = {
      listEligibleWindows: (limit, cursor) => currentBackend().listEligibleWindows(limit, cursor),
      getWindow: (windowId) => currentBackend().getWindow(windowId),
      searchCases: (query, limit) => currentBackend().searchCases(query, limit),
      getCase: (caseId) => currentBackend().getCase(caseId),
      linkCase: (args) => currentBackend().linkCase(args),
      markNoCase: (args) => currentBackend().markNoCase(args),
      recordRun: (args) => currentBackend().recordRun(args),
    };

    const editListed = await editPegasus.listEligibleWindows();
    const editBatch = new Map(editListed.items.map((w) => [w.windowId, w]));
    const editOutcomes = newOutcomes();
    const editTools = createWhatsAppClassifierTools({
      runId: "paged-version-test",
      pegasus: editPegasus,
      batch: editBatch,
      outcomes: editOutcomes,
      dryRun: false,
      log: () => {},
      now: () => "2026-12-08T03:30:00Z",
    });
    const editCall = async (name: string, args: Record<string, unknown>) => {
      const found = editTools.find((t) => t.name === name);
      assert.ok(found);
      const res = await (
        found.handler as unknown as (
          a: unknown,
          e: unknown,
        ) => Promise<{ content: { type: string; text?: string }[]; isError?: boolean }>
      )(args, {});
      return { text: res.content.map((b) => b.text ?? "").join(""), isError: res.isError === true };
    };

    // Calling read_window with a cursor before reading page 1 is rejected cleanly.
    const unseededCursor = await editCall("read_window", { windowId: "W006", cursor: "1" });
    assert.equal(unseededCursor.isError, true);
    assert.match(unseededCursor.text, /without cursor first/i);

    // Page 1 pins observed versions (default 1) for ALL 64 messages in the initial snapshot.
    const editPage1Res = await editCall("read_window", { windowId: "W006" });
    assert.equal(editPage1Res.isError, false);
    const editPage1 = JSON.parse(editPage1Res.text) as WhatsAppWindowReadPage;
    assert.ok(editPage1.page.hasMore && editPage1.page.nextCursor !== null);

    // Live edit happens between page 1 and page 2: both page-1 target (editedTargetId) and
    // unseen last-page target (lateTargetId) move from default version 1 -> canonical version 2,
    // and a 65th message arrives in Pegasus.
    page1Edited = true;

    // Page 2 serves from the consistent page-1 snapshot (totalMessages still 64) and
    // must NOT refresh pinned versions.
    const editPage2Res = await editCall("read_window", {
      windowId: "W006",
      cursor: editPage1.page.nextCursor,
    });
    assert.equal(editPage2Res.isError, false);
    const editPage2 = JSON.parse(editPage2Res.text) as WhatsAppWindowReadPage;
    assert.equal(editPage2.page.totalMessages, 64);

    // Writing either the page-1 target OR the unseen last-page target MUST refuse stale_version.
    const staleWrite = await editCall("link_case", {
      windowId: "W006",
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: [editedTargetId],
      reason: "Attempt link using stale page-1 version after loading page 2.",
    });
    assert.equal(staleWrite.isError, true);
    assert.match(staleWrite.text, /changed since read_window/i);
    assert.equal(afterPegasus.writes.length, 0);

    const staleLateWrite = await editCall("link_case", {
      windowId: "W006",
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: [lateTargetId],
      reason: "Attempt link on changed later-page target before refreshing snapshot.",
    });
    assert.equal(staleLateWrite.isError, true);
    assert.match(staleLateWrite.text, /changed since read_window/i);
    assert.equal(afterPegasus.writes.length, 0);

    // Explicit fresh re-read without cursor refreshes snapshot + canonical versions to 2;
    // write now passes BOTH tools.ts check AND FixtureWhatsAppPegasus commit-time expectedVersions check!
    const refreshedPage1Res = await editCall("read_window", { windowId: "W006" });
    assert.equal(refreshedPage1Res.isError, false);
    const refreshedPage1 = JSON.parse(refreshedPage1Res.text) as WhatsAppWindowReadPage;
    assert.equal(refreshedPage1.page.totalMessages, 65);

    const freshWrite = await editCall("link_case", {
      windowId: "W006",
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: [editedTargetId],
      reason: "Link after explicit re-read.",
    });
    assert.equal(freshWrite.isError, false, `Expected freshWrite to succeed, got: ${freshWrite.text}`);
    assert.equal(afterPegasus.writes.length, 1);
  });

  it("bounds worst-case escaped/4-byte UTF-8 single messages with visible ellipsis and pages large candidateCases as structured records under ReadWindowMaxResponseChars", async () => {
    const base = loadSyntheticFixture();
    const baseW01 = base.windows.find((w) => w.windowId === "W-SYN-01");
    assert.ok(baseW01);
    const baseMsg = baseW01.messages[0];
    assert.ok(baseMsg);
    const baseCase = base.cases[0];
    assert.ok(baseCase);

    // 1) Single legal message whose escaped body + 4-byte UTF-8/emoji caption + quotedBody + pdfText
    //    exceeds ReadWindowMaxResponseChars (20,000 UTF-8 bytes) before adaptive clipping.
    const heavyEscapedBody = `START_BODY ${'"quote\\line"\n'.repeat(280)} END_BODY`;
    const heavyUtf8Caption = `START_UTF8 ${"£—🚗".repeat(900)} END_UTF8`;
    const heavyQuotedBody = `START_QUOTED ${'"q"\n'.repeat(800)} END_QUOTED`;
    const heavyPdfText = `START_PDF ${'"AUDATEX\\LINE"\n'.repeat(360)} END_PDF`;
    const oversizedMsgId = "90000000-0000-4000-8000-000000000001";

    const msgOverflowFixture: ReplayFixture = {
      schemaVersion: 1,
      source: base.source,
      cases: base.cases,
      windows: [
        {
          ...baseW01,
          windowId: "W-OVF-MSG",
          targetMessageIds: [oversizedMsgId],
          messages: [
            {
              ...baseMsg,
              messageId: oversizedMsgId,
              body: heavyEscapedBody,
              caption: heavyUtf8Caption,
              quotedBody: heavyQuotedBody,
              pdfText: heavyPdfText,
              fileName: "estimate.pdf",
              mimeType: "application/pdf",
              isTarget: true,
              version: 1,
            },
          ],
          adjudication: { status: "unadjudicated" },
        },
      ],
    };

    const msgSetup = await setupTools({ fixture: msgOverflowFixture });
    const msgRes = await msgSetup.call("read_window", { windowId: "W-OVF-MSG" });
    assert.equal(msgRes.isError, false, `Oversized message read failed: ${msgRes.text}`);
    const msgBytes = Buffer.byteLength(msgRes.text, "utf8");
    assert.ok(
      msgBytes <= ReadWindowMaxResponseChars,
      `Oversized message page was ${msgBytes} UTF-8 bytes (> ${ReadWindowMaxResponseChars})`,
    );
    const parsedMsgPage = JSON.parse(msgRes.text) as WhatsAppWindowReadPage;
    // If candidateCases was paged onto page 1 before the oversized message, follow nextCursor to the message page.
    let messageRow = parsedMsgPage.messages[0];
    if (!messageRow && parsedMsgPage.page.hasMore && parsedMsgPage.page.nextCursor) {
      const nextRes = await msgSetup.call("read_window", {
        windowId: "W-OVF-MSG",
        cursor: parsedMsgPage.page.nextCursor,
      });
      assert.equal(nextRes.isError, false);
      assert.ok(Buffer.byteLength(nextRes.text, "utf8") <= ReadWindowMaxResponseChars);
      const nextParsed = JSON.parse(nextRes.text) as WhatsAppWindowReadPage;
      assert.equal(nextParsed.page.hasMore, false);
      messageRow = nextParsed.messages[0];
    }
    assert.ok(messageRow, "Expected structured message row");
    assert.equal(messageRow.messageId, oversizedMsgId);
    assert.ok(messageRow.body !== null && messageRow.body.startsWith("START_BODY") && messageRow.body.endsWith("…"));
    assert.ok(messageRow.caption !== null && messageRow.caption.startsWith("START_UTF8") && messageRow.caption.includes("£—🚗") && messageRow.caption.endsWith("…"));
    assert.ok(messageRow.quotedBody !== null && messageRow.quotedBody.startsWith("START_QUOTED") && messageRow.quotedBody.endsWith("…"));
    assert.ok(typeof messageRow.pdfText === "string" && messageRow.pdfText.startsWith("START_PDF") && messageRow.pdfText.endsWith("…"));
    // No broken surrogate pairs in clipped 4-byte emoji caption.
    assert.equal(messageRow.caption.includes("\uFFFD"), false);

    // 2) Large candidateCases (100 structured candidate Cases) pages cleanly as structured
    //    records across bounded pages followed by structured message pages, all <= 20,000 UTF-8 bytes.
    const manyCases: typeof base.cases = [];
    for (let i = 1; i <= 100; i++) {
      manyCases.push({
        ...baseCase,
        caseId: `10000000-0000-4000-8000-${String(i).padStart(12, "0")}`,
        caseReference: `SYN26${String(i).padStart(3, "0")}`,
        claimant: `Claimant ${i} — ${"LongName".repeat(12)}`,
      });
    }
    const metaMsgId1 = "90000000-0000-4000-8000-000000000101";
    const metaMsgId2 = "90000000-0000-4000-8000-000000000102";
    const metaOverflowFixture: ReplayFixture = {
      schemaVersion: 1,
      source: base.source,
      cases: manyCases,
      windows: [
        {
          ...baseW01,
          windowId: "W-OVF-META",
          targetMessageIds: [metaMsgId1, metaMsgId2],
          candidateCases: manyCases,
          messages: [
            { ...baseMsg, messageId: metaMsgId1, timestampUtc: "2026-12-05T09:15:00Z", isTarget: true },
            { ...baseMsg, messageId: metaMsgId2, timestampUtc: "2026-12-05T09:16:00Z", isTarget: true },
          ],
          adjudication: { status: "unadjudicated" },
        },
      ],
    };

    const metaSetup = await setupTools({ fixture: metaOverflowFixture });
    let metaCursor: string | null = null;
    const seenCaseIds: string[] = [];
    const seenMetaMessageIds: string[] = [];
    const seenMetaTargetIds: string[] = [];
    let metaPages = 0;

    for (;;) {
      const res = await metaSetup.call(
        "read_window",
        metaCursor !== null ? { windowId: "W-OVF-META", cursor: metaCursor } : { windowId: "W-OVF-META" },
      );
      assert.equal(res.isError, false, `Paged candidateCases read failed: ${res.text}`);
      const bytes = Buffer.byteLength(res.text, "utf8");
      assert.ok(
        bytes <= ReadWindowMaxResponseChars,
        `Paged candidateCases page ${metaPages + 1} was ${bytes} UTF-8 bytes (> ${ReadWindowMaxResponseChars})`,
      );
      metaPages++;
      const parsed = JSON.parse(res.text) as WhatsAppWindowReadPage;
      for (const c of parsed.candidateCases) {
        seenCaseIds.push(c.caseId);
      }
      for (const msg of parsed.messages) {
        seenMetaMessageIds.push(msg.messageId);
      }
      seenMetaTargetIds.push(...parsed.summary.targetMessageIds);
      if (!parsed.page.hasMore) {
        break;
      }
      assert.ok(parsed.page.nextCursor !== null);
      metaCursor = parsed.page.nextCursor;
      assert.ok(metaPages < 30);
    }

    assert.ok(metaPages >= 3, "Expected 100 candidateCases + messages to span multiple structured pages");
    assert.equal(seenCaseIds.length, 100);
    assert.equal(new Set(seenCaseIds).size, 100);
    assert.deepEqual(seenMetaMessageIds, [metaMsgId1, metaMsgId2]);
    assert.deepEqual(seenMetaTargetIds, [metaMsgId1, metaMsgId2]);

    // Full-window candidateCases registration allows linking to candidate #100.
    const link100 = await metaSetup.call("link_case", {
      windowId: "W-OVF-META",
      caseId: "10000000-0000-4000-8000-000000000100",
      messageIds: [metaMsgId1],
      reason: "Matched candidate #100 from paged structured candidateCases.",
    });
    assert.equal(link100.isError, false);
    assert.equal(metaSetup.pegasus.writes.length, 1);

    // 3) Unrepresentable oversized non-text payload (e.g. huge registrations array exceeding
    //    ReadWindowMaxResponseChars even with zero text) returns a short explicit evidence_unavailable error.
    const unrepresentableId = "90000000-0000-4000-8000-000000000201";
    const hugeRegs = Array.from({ length: 2000 }, (_, i) => `AB${String(i).padStart(4, "0")}CD`);
    const unrepresentableFixture: ReplayFixture = {
      schemaVersion: 1,
      source: base.source,
      cases: base.cases,
      windows: [
        {
          ...baseW01,
          windowId: "W-OVF-UNREP",
          targetMessageIds: [unrepresentableId],
          candidateCases: [],
          messages: [
            {
              ...baseMsg,
              messageId: unrepresentableId,
              body: null,
              caption: null,
              quotedBody: null,
              registrations: hugeRegs,
              isTarget: true,
            },
          ],
          adjudication: { status: "unadjudicated" },
        },
      ],
    };
    const unrepSetup = await setupTools({ fixture: unrepresentableFixture });
    const unrepRes = await unrepSetup.call("read_window", { windowId: "W-OVF-UNREP" });
    assert.equal(unrepRes.isError, true);
    assert.match(unrepRes.text, /evidence is unavailable/i);
    assert.ok(Buffer.byteLength(unrepRes.text, "utf8") <= ReadWindowMaxResponseChars);
  });
});
