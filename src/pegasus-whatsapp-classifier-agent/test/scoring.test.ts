import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, it } from "node:test";
import { FixtureWhatsAppPegasus, parseReplayFixture, type ReplayFixture } from "../src/fixture.js";
import { newOutcomes } from "../src/runs.js";
import { formatScoreSummary, scoreReplay, type ReplayRecord } from "../src/scoring.js";

function loadSyntheticFixture(): ReplayFixture {
  const path = resolve(process.cwd(), "fixtures/synthetic-smoke.json");
  return parseReplayFixture(JSON.parse(readFileSync(path, "utf8")));
}

describe("scoreReplay", () => {
  it("computes per-action denominators, wrongCaseCount, and keeps proposed/unadjudicated/excluded separate", () => {
    const fixture = loadSyntheticFixture();
    const w02 = fixture.windows.find((w) => w.windowId === "W-SYN-02");
    assert.ok(w02);
    if (w02.adjudication.status !== "staff_adjudicated") {
      throw new Error("Expected W-SYN-02 to be staff_adjudicated.");
    }
    w02.adjudication.expected["40000000-0000-4000-8000-000000000002"] = {
      action: "link_case",
      caseId: "10000000-0000-4000-8000-000000000002",
      caseReference: "SYN26002",
    };
    const pegasus = new FixtureWhatsAppPegasus(fixture);
    const outcomes = newOutcomes();

    // W-SYN-01 (staff_adjudicated: link_case SYN26001) -> exact match
    outcomes.decisions.set("40000000-0000-4000-8000-000000000001", {
      action: "link_case",
      caseId: "10000000-0000-4000-8000-000000000001",
      caseReference: "SYN26001",
      reason: "Matched",
    });
    // W-SYN-02 (staff_adjudicated: link_case SYN26002) -> WRONG caseId (SYN26001)
    outcomes.decisions.set("40000000-0000-4000-8000-000000000002", {
      action: "link_case",
      caseId: "10000000-0000-4000-8000-000000000001",
      caseReference: "SYN26001",
      reason: "Wrong case",
    });
    // W-SYN-03 (staff_adjudicated: NoCaseNeeded) -> FALSE link
    outcomes.decisions.set("40000000-0000-4000-8000-000000000003", {
      action: "link_case",
      caseId: "10000000-0000-4000-8000-000000000001",
      caseReference: "SYN26001",
      reason: "False link on greeting",
    });
    // W-SYN-04 (staff_adjudicated: PrePegasusCase) -> exact match
    outcomes.decisions.set("40000000-0000-4000-8000-000000000004", {
      action: "mark_no_case",
      decision: "PrePegasusCase",
      reason: "Old job",
    });
    // W-SYN-05 (staff_adjudicated: abstain/cancellation_wording) -> exact abstain
    outcomes.decisions.set("40000000-0000-4000-8000-000000000005", {
      action: "abstain",
      reason: "Cancellation wording",
      refusalCode: "cancellation_wording",
    });
    // W-SYN-06 (staff_adjudicated: abstain/ambiguous) -> exact abstain
    outcomes.decisions.set("40000000-0000-4000-8000-000000000006", {
      action: "abstain",
      reason: "Two open Cases",
    });
    // W-SYN-07 (proposed — NOT staff truth) -> linked
    outcomes.decisions.set("40000000-0000-4000-8000-000000000007", {
      action: "link_case",
      caseId: "10000000-0000-4000-8000-000000000001",
      caseReference: "SYN26001",
      reason: "Matched PDF",
    });
    // W-SYN-08 (unadjudicated — blind) -> abstained
    outcomes.decisions.set("40000000-0000-4000-8000-000000000008", {
      action: "abstain",
      reason: "Needs call",
    });

    const report = scoreReplay(fixture, outcomes, pegasus);

    // Only W-SYN-01..06 (6 staff_adjudicated targets) enter staffAdjudicated denominators.
    assert.equal(report.staffAdjudicated.isStaffTruth, true);
    assert.equal(report.staffAdjudicated.windowCount, 6);
    assert.equal(report.staffAdjudicated.targetCount, 6);

    assert.equal(report.staffAdjudicated.linkCase.exact, 1);
    assert.equal(report.staffAdjudicated.linkCase.predicted, 3);
    assert.equal(report.staffAdjudicated.linkCase.expected, 2);
    assert.equal(report.staffAdjudicated.linkCase.wrongCaseIdCount, 1);
    assert.equal(report.staffAdjudicated.linkCase.falseLinkOnNonLinkCount, 1);
    assert.equal(report.staffAdjudicated.linkCase.wrongCaseCount, 2);

    assert.equal(report.staffAdjudicated.markNoCase.exact, 1);
    assert.equal(report.staffAdjudicated.markNoCase.predicted, 1);
    assert.equal(report.staffAdjudicated.markNoCase.expected, 2);
    assert.equal(report.staffAdjudicated.markNoCase.byDecision.PrePegasusCase.exact, 1);
    assert.equal(report.staffAdjudicated.markNoCase.byDecision.NoCaseNeeded.exact, 0);

    assert.equal(report.staffAdjudicated.abstain.exact, 2);
    assert.equal(report.staffAdjudicated.abstain.cancellationExpected, 1);
    assert.equal(report.staffAdjudicated.abstain.cancellationEnforced, 1);

    // Proposed window stays strictly in proposedComparison with isStaffTruth=false.
    assert.ok(report.proposedComparison !== null);
    assert.equal(report.proposedComparison.isStaffTruth, false);
    assert.equal(report.proposedComparison.windowCount, 1);
    assert.equal(report.proposedComparison.linkCase.exact, 1);

    // Unadjudicated stays separate.
    assert.equal(report.unadjudicated.windowCount, 1);
    assert.equal(report.unadjudicated.targetCount, 1);
    assert.equal(report.unadjudicated.byPredictedAction.abstain, 1);

    // Exclusions stay separate with zero applied writes (W-SYN-09, W-SYN-10, W-SYN-11).
    assert.equal(report.exclusions.windowCount, 3);
    assert.equal(report.exclusions.writesApplied, 0);
    assert.equal(report.exclusions.byReason.private_chat, 1);
    assert.equal(report.exclusions.byReason.album_container, 1);
    assert.equal(report.exclusions.byReason.ineligible_system_type, 1);

    // An eligible target appearing in an excluded window's ±5 context must NOT
    // count as an excluded write.
    const w01 = fixture.windows.find((w) => w.windowId === "W-SYN-01");
    const w10 = fixture.windows.find((w) => w.windowId === "W-SYN-10");
    assert.ok(w01 && w10 && w01.messages[0]);
    w10.messages.unshift({ ...w01.messages[0], isTarget: false });
    const reportWithContextOverlap = scoreReplay(fixture, outcomes, {
      writes: [
        {
          kind: "link_case",
          windowId: "W-SYN-01",
          messageIds: ["40000000-0000-4000-8000-000000000001"],
          caseId: "10000000-0000-4000-8000-000000000001",
          caseReference: "SYN26001",
          reason: "Eligible target linked",
          operationKey: "mcp:wa-link:ctx-1",
          dryRun: false,
        },
      ],
      refusals: [],
    });
    assert.equal(reportWithContextOverlap.exclusions.writesApplied, 0);
    assert.equal(reportWithContextOverlap.exclusions.writesAttempted, 0);

    const record: ReplayRecord = {
      schemaVersion: 1,
      runId: "r-1",
      recordedAtUtc: "2026-12-08T03:30:00Z",
      agentVersion: "1.0.0",
      fixtureSha256: "abc",
      fixtureSource: fixture.source,
      driverKind: "scripted_harness_check",
      driverName: "test",
      dryRun: false,
      outcome: "completed",
      completed: true,
      eligibleWindows: 8,
      eligibleTargets: 8,
      turns: 8,
      costUsd: 0,
      durationMs: 12,
      scores: report,
      writes: [],
      pegasusRefusals: [],
      toolRefusals: [],
      runRecords: [],
    };
    const text = formatScoreSummary(record);
    assert.match(text, /NOT real model accuracy/);
    assert.match(text, /wrongCaseCount=2/);
    assert.match(text, /NOT staff truth/);
  });
});
