import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, it } from "node:test";
import {
  combineBlindedInputAndKey,
  FixtureWhatsAppPegasus,
  parseBlindedReplayInput,
  parseReplayFixture,
  type BlindedReplayInput,
  type ReplayFixture,
} from "../src/fixture.js";

function loadSyntheticFixture(): ReplayFixture {
  const path = resolve(process.cwd(), "fixtures/synthetic-smoke.json");
  return parseReplayFixture(JSON.parse(readFileSync(path, "utf8")));
}

describe("FixtureWhatsAppPegasus", () => {
  it("never leaks adjudication labels, proposals, or exclusion reasons into any read response", async () => {
    const fixture = loadSyntheticFixture();
    // Inject distinctive sentinel strings into adjudication notes/authors to prove zero leakage.
    for (const win of fixture.windows) {
      win.adjudication = {
        ...win.adjudication,
        note: `SECRET_LABEL_SENTINEL_${win.windowId}`,
      };
    }

    const pegasus = new FixtureWhatsAppPegasus(fixture);
    const listed = await pegasus.listEligibleWindows();
    const payloads: string[] = [JSON.stringify(listed)];

    for (const win of fixture.windows) {
      const detail = await pegasus.getWindow(win.windowId);
      payloads.push(JSON.stringify(detail));
    }
    payloads.push(JSON.stringify(await pegasus.searchCases("SYN")));
    payloads.push(JSON.stringify(await pegasus.getCase("10000000-0000-4000-8000-000000000001")));

    const combined = payloads.join("\n");
    for (const forbidden of [
      "SECRET_LABEL_SENTINEL",
      "adjudication",
      "adjudicatedBy",
      "proposedBy",
      "exclusionReason",
      "staff_adjudicated",
      "planner-draft",
      "synthetic-fixture",
    ]) {
      assert.equal(
        combined.includes(forbidden),
        false,
        `Read payload leaked forbidden label/metadata token '${forbidden}'.`,
      );
    }
  });

  it("filters Private, album_container, and call_log windows out of listEligibleWindows from real live fields", async () => {
    const fixture = loadSyntheticFixture();
    const pegasus = new FixtureWhatsAppPegasus(fixture);
    const listed = await pegasus.listEligibleWindows();
    const ids = listed.items.map((w) => w.windowId);

    assert.ok(ids.includes("W-SYN-01"));
    assert.ok(ids.includes("W-SYN-08"));
    assert.equal(ids.includes("W-SYN-09"), false);
    assert.equal(ids.includes("W-SYN-10"), false);
    assert.equal(ids.includes("W-SYN-11"), false);
  });

  it("pages listEligibleWindows losslessly in stable cursor order in both dryRun and write modes", async () => {
    for (const dryRun of [false, true]) {
      const fixture = loadSyntheticFixture();
      const pegasus = new FixtureWhatsAppPegasus(fixture, { dryRun });

      const page1 = await pegasus.listEligibleWindows(3, null);
      assert.deepEqual(
        page1.items.map((w) => w.windowId),
        ["W-SYN-01", "W-SYN-02", "W-SYN-03"],
      );
      assert.ok(page1.nextCursor !== null && page1.nextCursor !== undefined);
      assert.equal(page1.nextCursor.beforeId, "W-SYN-03");

      // Decide W-SYN-01 and W-SYN-03 while leaving W-SYN-02 Undecided;
      // page 2 must still start at W-SYN-04 with zero repeats or skips.
      await pegasus.linkCase({
        caseId: "10000000-0000-4000-8000-000000000001",
        messageIds: ["40000000-0000-4000-8000-000000000001"],
        reason: "Page 1 link",
        operationKey: `mcp:wa-link:page1-${dryRun}`,
      });
      await pegasus.markNoCase({
        messageIds: ["40000000-0000-4000-8000-000000000003"],
        decision: "NoCaseNeeded",
        reason: "Page 1 mark",
        operationKey: `mcp:wa-mark:page1-${dryRun}`,
      });

      const page2 = await pegasus.listEligibleWindows(3, page1.nextCursor);
      assert.deepEqual(
        page2.items.map((w) => w.windowId),
        ["W-SYN-04", "W-SYN-05", "W-SYN-06"],
      );
      assert.ok(page2.nextCursor !== null && page2.nextCursor !== undefined);
      assert.equal(page2.nextCursor.beforeId, "W-SYN-06");

      const page3 = await pegasus.listEligibleWindows(3, page2.nextCursor);
      assert.deepEqual(
        page3.items.map((w) => w.windowId),
        ["W-SYN-07", "W-SYN-08"],
      );
      assert.equal(page3.nextCursor, null);
    }

    // Exact multiple of page size terminates with nextCursor=null on final page,
    // and an unknown cursor returns empty without looping.
    const exactPegasus = new FixtureWhatsAppPegasus(loadSyntheticFixture());
    const half1 = await exactPegasus.listEligibleWindows(4, null);
    assert.equal(half1.items.length, 4);
    assert.ok(half1.nextCursor !== null && half1.nextCursor !== undefined);
    const half2 = await exactPegasus.listEligibleWindows(4, half1.nextCursor);
    assert.equal(half2.items.length, 4);
    assert.equal(half2.nextCursor, null);

    const unknown = await exactPegasus.listEligibleWindows(4, {
      beforeUtc: "2026-12-01T00:00:00Z",
      beforeId: "W-DOES-NOT-EXIST",
    });
    assert.deepEqual(unknown.items, []);
    assert.equal(unknown.nextCursor, null);
  });

  it("shares canonical message state and preserves target ownership across overlapping windows in both orders", async () => {
    const base = loadSyntheticFixture();
    const eligibleWindow = base.windows.find((w) => w.windowId === "W-SYN-01");
    const excludedWindow = base.windows.find((w) => w.windowId === "W-SYN-10");
    assert.ok(eligibleWindow && excludedWindow);

    const eligibleMsg = eligibleWindow.messages[0];
    const excludedMsg = excludedWindow.messages[0];
    assert.ok(eligibleMsg && excludedMsg);
    const eligibleMessageId: string = eligibleMsg.messageId;

    // Put the eligible target message inside the excluded window's ±5 context,
    // and test BOTH window orders ([eligible, excluded] and [excluded, eligible]).
    const excludedWithOverlap = {
      ...excludedWindow,
      messages: [
        { ...eligibleMsg, isTarget: false },
        excludedMsg,
      ],
    };
    const eligibleWithOverlap = {
      ...eligibleWindow,
      messages: [
        eligibleMsg,
        { ...excludedMsg, isTarget: false },
      ],
    };

    for (const order of [
      [eligibleWithOverlap, excludedWithOverlap],
      [excludedWithOverlap, eligibleWithOverlap],
    ]) {
      const overlapFixture: ReplayFixture = {
        schemaVersion: 1,
        source: base.source,
        cases: base.cases,
        windows: order,
      };
      const pegasus = new FixtureWhatsAppPegasus(overlapFixture);
      const listed = await pegasus.listEligibleWindows();
      assert.deepEqual(listed.items.map((w) => w.windowId), ["W-SYN-01"]);

      const link = await pegasus.linkCase({
        caseId: "10000000-0000-4000-8000-000000000001",
        messageIds: [eligibleMessageId],
        reason: "Overlap ownership check",
        operationKey: "mcp:wa-link:overlap-1",
      });
      assert.deepEqual(link.linkedMessageIds, [eligibleMessageId]);
      assert.equal(pegasus.writes[0]?.windowId, "W-SYN-01");

      // Canonical state is immediately visible when reading the overlapping window too.
      const excludedDetail = await pegasus.getWindow("W-SYN-10");
      assert.ok(excludedDetail);
      const seenInContext = excludedDetail.messages.find((m) => m.messageId === eligibleMessageId);
      assert.deepEqual(seenInContext?.linkedCaseIds, ["10000000-0000-4000-8000-000000000001"]);
    }
  });

  it("applies linkCase and markNoCase idempotently and enforces commit-time rechecks", async () => {
    const fixture = loadSyntheticFixture();
    const pegasus = new FixtureWhatsAppPegasus(fixture);

    const first = await pegasus.linkCase({
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: ["40000000-0000-4000-8000-000000000001"],
      reason: "Test link",
      operationKey: "mcp:wa-link:key-1",
    });
    assert.equal(first.replayed, false);
    assert.deepEqual(first.linkedMessageIds, ["40000000-0000-4000-8000-000000000001"]);
    assert.equal(pegasus.writes.length, 1);

    const replay = await pegasus.linkCase({
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: ["40000000-0000-4000-8000-000000000001"],
      reason: "Test link",
      operationKey: "mcp:wa-link:key-1",
    });
    assert.equal(replay.replayed, true);
    assert.equal(pegasus.writes.length, 1);

    // Attempting to mark the now-linked message with a new key is refused at commit time.
    const markAfterLink = await pegasus.markNoCase({
      messageIds: ["40000000-0000-4000-8000-000000000001"],
      decision: "NoCaseNeeded",
      reason: "Should refuse",
      operationKey: "mcp:wa-mark:key-2",
    });
    assert.equal(markAfterLink.markedCount, 0);
    assert.equal(markAfterLink.items[0]?.outcome, "StandsLinked");

    // Attempting to link a Private chat message or cancellation-wording message is refused.
    const priv = await pegasus.linkCase({
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: ["40000000-0000-4000-8000-000000000009"],
      reason: "Should refuse private",
      operationKey: "mcp:wa-link:key-3",
    });
    assert.equal(priv.linkedMessageIds.length, 0);
    assert.deepEqual(priv.refusedMessageIds, ["40000000-0000-4000-8000-000000000009"]);

    const cancel = await pegasus.linkCase({
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: ["40000000-0000-4000-8000-000000000005"],
      reason: "Should refuse cancellation",
      operationKey: "mcp:wa-link:key-4",
    });
    assert.equal(cancel.linkedMessageIds.length, 0);
    assert.deepEqual(cancel.refusedMessageIds, ["40000000-0000-4000-8000-000000000005"]);
    assert.deepEqual(cancel.messageOutcomes, [{ messageId: "40000000-0000-4000-8000-000000000005", outcome: "decided" }]);

    // MR2: FixtureWhatsAppPegasus.linkCase reports messageOutcomes including burst_pending and ineligible_type.
    const burstFixture = structuredClone(fixture);
    const w01Copy = burstFixture.windows.find((w) => w.windowId === "W-SYN-01");
    const w02Copy = burstFixture.windows.find((w) => w.windowId === "W-SYN-02");
    assert.ok(w01Copy && w02Copy);
    const m01 = w01Copy.messages[0];
    const m02 = w02Copy.messages[0];
    assert.ok(m01 && m02);
    m01.burstPending = true;
    m02.messageType = "album";
    const outcomePegasus = new FixtureWhatsAppPegasus(burstFixture);
    const mixed = await outcomePegasus.linkCase({
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: [m01.messageId, m02.messageId],
      reason: "Test burst_pending and ineligible_type outcomes",
      operationKey: "mcp:wa-link:key-outcomes",
    });
    assert.deepEqual(mixed.messageOutcomes, [
      { messageId: m01.messageId, outcome: "burst_pending" },
      { messageId: m02.messageId, outcome: "ineligible_type" },
    ]);
  });

  it("leaves message state unchanged when dryRun is true", async () => {
    const fixture = loadSyntheticFixture();
    const pegasus = new FixtureWhatsAppPegasus(fixture, { dryRun: true });

    await pegasus.markNoCase({
      messageIds: ["40000000-0000-4000-8000-000000000003"],
      decision: "NoCaseNeeded",
      reason: "Dry run mark",
      operationKey: "mcp:wa-mark:dry-1",
    });

    const detail = await pegasus.getWindow("W-SYN-03");
    assert.equal(detail?.messages[0]?.triageDisposition, "Undecided");
    assert.equal(pegasus.writes[0]?.dryRun, true);
  });

  it("loads a blinded input + separate key, verifies SHA-256, and keeps analyst proposals out of staffAdjudicated", () => {
    const fixture = loadSyntheticFixture();
    const w01 = fixture.windows[0];
    assert.ok(w01);
    const targetId = w01.targetMessageIds[0];
    assert.ok(targetId);
    const blinded: BlindedReplayInput = {
      schemaVersion: 1,
      source: fixture.source,
      cases: fixture.cases,
      windows: [
        {
          summary: {
            windowId: w01.windowId,
            chatId: w01.chatId,
            chatName: w01.chatName,
            chatIsGroup: w01.chatIsGroup,
            auditCategory: w01.auditCategory,
            confirmedContacts: w01.confirmedContacts,
            targetMessageIds: w01.targetMessageIds,
            messageCount: w01.messages.length,
            latestTargetUtc: w01.messages[0]?.timestampUtc ?? null,
          },
          messages: w01.messages,
          candidateCases: w01.candidateCases,
        },
      ],
    };

    const parsedInput = parseBlindedReplayInput(blinded);
    const key = {
      schemaVersion: 1 as const,
      inputSha256: "deadbeef",
      labelProvenance: "analyst_proposal_not_staff_adjudicated_truth",
      windows: [
        {
          windowId: w01.windowId,
          targetMessageIds: w01.targetMessageIds,
          adjudication: {
            status: "adjudicated" as const,
            staffAdjudicated: false,
            expected: {
              [targetId]: {
                action: "link_case" as const,
                caseIds: ["10000000-0000-4000-8000-000000000001"],
                caseReferences: ["SYN26001"],
              },
            },
          },
        },
      ],
    };

    // Mismatched SHA-256 is rejected.
    assert.throws(() => combineBlindedInputAndKey(parsedInput, key, "cafebabe"), /does not match/);

    // Matching SHA-256 maps staffAdjudicated=false to status='proposed' (never staff truth).
    const combined = combineBlindedInputAndKey(parsedInput, key, "deadbeef");
    assert.equal(combined.windows[0]?.adjudication.status, "proposed");

    // Multi-Case expected link_case in a key is rejected (must be unadjudicated).
    const multiCaseKey = {
      ...key,
      windows: [
        {
          windowId: w01.windowId,
          targetMessageIds: w01.targetMessageIds,
          adjudication: {
            status: "adjudicated" as const,
            staffAdjudicated: false,
            expected: {
              [targetId]: {
                action: "link_case" as const,
                caseIds: ["c1", "c2"],
                caseReferences: ["R1", "R2"],
              },
            },
          },
        },
      ],
    };
    assert.throws(() => combineBlindedInputAndKey(parsedInput, multiCaseKey, "deadbeef"), /unadjudicated/);
  });
});
