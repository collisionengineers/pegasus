import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, it } from "node:test";
import { FixtureWhatsAppPegasus, parseReplayFixture, type ReplayFixture } from "../src/fixture.js";
import { newOutcomes } from "../src/runs.js";
import { createWhatsAppClassifierTools, ToolNames } from "../src/tools.js";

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
});
