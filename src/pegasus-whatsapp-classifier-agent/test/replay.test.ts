import assert from "node:assert/strict";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { describe, it } from "node:test";
import { parseReplayFixture, type ReplayFixture } from "../src/fixture.js";
import {
  createModelReplayDriver,
  createScriptedDriver,
  parseCliArgs,
  runReplay,
  type ReplayDriver,
} from "../src/replay.js";
import type { ReplayRecord } from "../src/scoring.js";

function loadSyntheticFixture(): { raw: string; fixture: ReplayFixture } {
  const path = resolve(process.cwd(), "fixtures/synthetic-smoke.json");
  const raw = readFileSync(path, "utf8");
  return { raw, fixture: parseReplayFixture(JSON.parse(raw)) };
}

describe("runReplay", () => {
  it("runs the smoke driver end-to-end, writes an immutable ReplayRecord, and records open/close RunRecords", async () => {
    const { raw, fixture } = loadSyntheticFixture();
    const dir = mkdtempSync(join(tmpdir(), "wa-replay-test-"));
    try {
      const outPath = join(dir, "record.json");
      const result = await runReplay({
        fixture,
        fixtureRawText: raw,
        outPath,
        runId: "11111111-1111-4111-8111-111111111111",
      });

      assert.equal(result.record.outcome, "success");
      assert.equal(result.record.completed, true);
      assert.equal(result.record.driverKind, "scripted_harness_check");
      assert.equal(result.record.eligibleWindows, 8);
      assert.equal(result.record.scores.exclusions.writesApplied, 0);
      assert.equal(result.record.scores.staffAdjudicated.linkCase.exact, 2);
      assert.equal(result.record.scores.staffAdjudicated.linkCase.wrongCaseCount, 0);
      assert.equal(result.record.scores.staffAdjudicated.abstain.cancellationEnforced, 1);

      // Both open and close RunRecords are recorded via the shared pegasus_classifier_run_record contract.
      assert.equal(result.pegasus.runRecords.length, 2);
      assert.equal(result.pegasus.runRecords[0]?.stage, "open");
      assert.equal(result.pegasus.runRecords[1]?.stage, "close");
      assert.equal(result.pegasus.runRecords[1]?.result?.outcome, "success");
      assert.equal(result.pegasus.runRecords[1]?.result?.awaitingDecision, 0);

      const persisted = JSON.parse(readFileSync(outPath, "utf8")) as ReplayRecord;
      assert.equal(persisted.runId, "11111111-1111-4111-8111-111111111111");
      assert.equal(persisted.fixtureSha256, result.record.fixtureSha256);
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  it("retains empty ('nothing eligible') run records aligned with run.ts when no eligible windows remain", async () => {
    const { fixture } = loadSyntheticFixture();
    const dir = mkdtempSync(join(tmpdir(), "wa-replay-empty-"));
    try {
      const outPath = join(dir, "empty.json");
      // W-SYN-09 is a Private chat -> 0 eligible windows.
      const result = await runReplay({
        fixture,
        windowIds: ["W-SYN-09"],
        outPath,
      });

      assert.equal(result.record.outcome, "nothing eligible");
      assert.equal(result.record.completed, true);
      assert.equal(result.record.eligibleWindows, 0);
      assert.equal(result.record.scores.exclusions.writesApplied, 0);
      assert.equal(result.pegasus.runRecords.length, 2);
      assert.equal(result.pegasus.runRecords[1]?.result?.outcome, "nothing eligible");
      assert.equal(result.pegasus.runRecords[1]?.result?.awaitingDecision, 0);

      const persisted = JSON.parse(readFileSync(outPath, "utf8")) as ReplayRecord;
      assert.equal(persisted.outcome, "nothing eligible");
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  it("retains failed and cut_short run outcomes and still writes ReplayRecord", async () => {
    const { fixture } = loadSyntheticFixture();
    const dir = mkdtempSync(join(tmpdir(), "wa-replay-fail-"));
    try {
      const failingDriver: ReplayDriver = {
        kind: "scripted_harness_check",
        name: "failing-driver",
        async run(context) {
          await context.callTool("list_eligible_windows", {});
          throw new Error("Simulated driver crash");
        },
      };
      const failPath = join(dir, "failed.json");
      const failed = await runReplay({
        fixture,
        windowIds: ["W-SYN-01"],
        driver: failingDriver,
        outPath: failPath,
      });

      assert.equal(failed.record.completed, false);
      assert.match(failed.record.outcome, /^failed: Simulated driver crash/);
      assert.equal(failed.record.error, "Simulated driver crash");
      assert.equal(failed.pegasus.runRecords.length, 2);
      assert.equal(failed.pegasus.runRecords[1]?.result?.error, "Simulated driver crash");
      const persistedFail = JSON.parse(readFileSync(failPath, "utf8")) as ReplayRecord;
      assert.equal(persistedFail.error, "Simulated driver crash");

      const cutShort = await runReplay({
        fixture,
        windowIds: ["W-SYN-01", "W-SYN-02"],
        driver: createScriptedDriver({
          completed: false,
          outcome: "error_max_turns",
          calls: [{ tool: "list_eligible_windows", args: {} }],
        }),
      });
      assert.equal(cutShort.record.outcome, "error_max_turns");
      assert.equal(cutShort.record.completed, false);
      const closeItems = cutShort.pegasus.runRecords[1]?.result?.items ?? [];
      assert.ok(closeItems.length === 2);
      assert.ok(closeItems.every((item) => item.action === "not_reached"));
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  it("supports --mode model replay distinctly tagged as model_replay and rejects unknown CLI flags", async () => {
    assert.throws(() => parseCliArgs(["fixtures/synthetic-smoke.json", "--bogus"]), /Unknown option '--bogus'/);
    assert.throws(() => parseCliArgs(["fixtures/synthetic-smoke.json", "--mode", "invalid"]), /--mode must be one of/);
    assert.throws(() => parseCliArgs(["fixtures/synthetic-smoke.json", "--mode", "scripted"]), /--mode scripted requires --script/);
    assert.throws(() => parseCliArgs([]), /Usage:/);

    const parsed = parseCliArgs([
      "fixtures/synthetic-smoke.json",
      "--key",
      "key.json",
      "--mode",
      "model",
      "--model",
      "claude-sonnet-5-5",
      "--max-budget-usd",
      "1.5",
      "--dry-run",
      "--window",
      "W-SYN-01",
      "--out",
      "out.json",
    ]);
    assert.equal(parsed.fixturePath, "fixtures/synthetic-smoke.json");
    assert.equal(parsed.keyPath, "key.json");
    assert.equal(parsed.mode, "model");
    assert.equal(parsed.model, "claude-sonnet-5-5");
    assert.equal(parsed.maxBudgetUsd, 1.5);
    assert.equal(parsed.dryRun, true);
    assert.deepEqual(parsed.windowIds, ["W-SYN-01"]);
    assert.equal(parsed.outPath, "out.json");

    // Exercise createModelReplayDriver with a fake runAgentFn (zero network).
    const { fixture } = loadSyntheticFixture();
    const modelReplay = await runReplay({
      fixture,
      windowIds: ["W-SYN-01"],
      driver: createModelReplayDriver({
        anthropicApiKey: "test-key",
        model: "claude-sonnet-5-5",
        maxBudgetUsd: 1,
        runAgentFn: async () => ({
          outcome: "success",
          completed: true,
          costUsd: 0.012,
          turns: 3,
          summary: "Fake model replay completed.",
        }),
      }),
    });
    assert.equal(modelReplay.record.driverKind, "model_replay");
    assert.equal(modelReplay.record.driverName, "claude-sonnet-5-5");
    assert.equal(modelReplay.record.costUsd, 0.012);
    assert.equal(modelReplay.record.outcome, "success");
  });
});
