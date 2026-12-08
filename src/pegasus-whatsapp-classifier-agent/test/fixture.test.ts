import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, it } from "node:test";
import { FixtureWhatsAppPegasus, parseReplayFixture, type ReplayFixture } from "../src/fixture.js";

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

  it("filters Private chats out of listEligibleWindows from real auditCategory (never adjudication)", async () => {
    const fixture = loadSyntheticFixture();
    const pegasus = new FixtureWhatsAppPegasus(fixture);
    const listed = await pegasus.listEligibleWindows();
    const ids = listed.items.map((w) => w.windowId);

    assert.ok(ids.includes("W-SYN-01"));
    assert.ok(ids.includes("W-SYN-08"));
    assert.equal(ids.includes("W-SYN-09"), false);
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
    assert.equal(markAfterLink.items[0]?.outcome, "AlreadyLinked");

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
});
