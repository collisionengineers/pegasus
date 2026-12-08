import assert from "node:assert/strict";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { describe, it } from "node:test";
import { parseReplayFixture, type ReplayFixture } from "../src/fixture.js";
import {
  createModelReplayDriver,
  createScriptedDriver,
  createSmokeCheckDriver,
  parseCliArgs,
  replayExitCode,
  resolveReplayRuntimeConfig,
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
    assert.throws(() => parseCliArgs(["fixtures/synthetic-smoke.json", "--batch", "0"]), /--batch must be an integer/);
    assert.throws(() => parseCliArgs(["fixtures/synthetic-smoke.json", "--batch", "51"]), /--batch must be an integer/);
    assert.throws(() => parseCliArgs(["fixtures/synthetic-smoke.json", "--batch", "2.5"]), /--batch must be an integer/);
    assert.throws(() => parseCliArgs(["fixtures/synthetic-smoke.json", "--max-total-budget-usd", "0"]), /--max-total-budget-usd must be a positive number/);
    assert.throws(() => parseCliArgs([]), /Usage:/);

    const parsed = parseCliArgs([
      "fixtures/synthetic-smoke.json",
      "--key",
      "key.json",
      "--mode",
      "model",
      "--model",
      "claude-sonnet-5-5",
      "--batch",
      "10",
      "--max-budget-usd",
      "1.5",
      "--max-total-budget-usd",
      "5",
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
    assert.equal(parsed.batch, 10);
    assert.equal(parsed.maxBudgetUsd, 1.5);
    assert.equal(parsed.maxTotalBudgetUsd, 5);
    assert.equal(parsed.dryRun, true);
    assert.deepEqual(parsed.windowIds, ["W-SYN-01"]);
    assert.equal(parsed.outPath, "out.json");

    // Env fallbacks: without --max-total-budget-usd, --mode model preserves the prior
    // single-call spending envelope (default $2 or explicit --max-budget-usd).
    const fromEnvNoTotal = resolveReplayRuntimeConfig(
      { mode: "model" },
      { WA_CLASSIFIER_BATCH: "12", WA_CLASSIFIER_MAX_BUDGET_USD: "1.25" },
    );
    assert.equal(fromEnvNoTotal.batch, 12);
    assert.equal(fromEnvNoTotal.perCallMaxBudgetUsd, 1.25);
    assert.equal(fromEnvNoTotal.maxTotalBudgetUsd, 1.25);

    const fromEnvDefaultModel = resolveReplayRuntimeConfig({ mode: "model" }, {});
    assert.equal(fromEnvDefaultModel.batch, 10);
    assert.equal(fromEnvDefaultModel.perCallMaxBudgetUsd, 2);
    assert.equal(fromEnvDefaultModel.maxTotalBudgetUsd, 2);

    const fromEnvWithTotal = resolveReplayRuntimeConfig(
      { mode: "model" },
      { WA_CLASSIFIER_BATCH: "10", WA_CLASSIFIER_MAX_BUDGET_USD: "2", WA_CLASSIFIER_MAX_TOTAL_BUDGET_USD: "5" },
    );
    assert.equal(fromEnvWithTotal.batch, 10);
    assert.equal(fromEnvWithTotal.perCallMaxBudgetUsd, 2);
    assert.equal(fromEnvWithTotal.maxTotalBudgetUsd, 5);

    const fromEnvSmoke = resolveReplayRuntimeConfig({ mode: "smoke" }, {});
    assert.equal(fromEnvSmoke.maxTotalBudgetUsd, undefined);

    assert.throws(
      () => resolveReplayRuntimeConfig({ mode: "model" }, { WA_CLASSIFIER_BATCH: "132" }),
      /WA_CLASSIFIER_BATCH must be an integer/,
    );
    assert.throws(
      () => resolveReplayRuntimeConfig({ mode: "model" }, { WA_CLASSIFIER_MAX_TOTAL_BUDGET_USD: "-1" }),
      /WA_CLASSIFIER_MAX_TOTAL_BUDGET_USD must be a positive number/,
    );

    // Exercise createModelReplayDriver with a fake runAgentFn that records an explicit leave (zero network).
    const { fixture } = loadSyntheticFixture();
    const modelReplay = await runReplay({
      fixture,
      windowIds: ["W-SYN-01"],
      driver: createModelReplayDriver({
        anthropicApiKey: "test-key",
        model: "claude-sonnet-5-5",
        maxBudgetUsd: 1,
        runAgentFn: async (_opts, ctx) => {
          const first = ctx.windows[0];
          assert.ok(first);
          await ctx.callTool("leave_messages", {
            windowId: first.windowId,
            messageIds: first.targetMessageIds,
            reason: "Explicit leave in fake model replay.",
          });
          return {
            outcome: "success",
            completed: true,
            costUsd: 0.012,
            turns: 3,
            summary: "Fake model replay completed.",
          };
        },
      }),
    });
    assert.equal(modelReplay.record.driverKind, "model_replay");
    assert.equal(modelReplay.record.driverName, "claude-sonnet-5-5");
    assert.equal(modelReplay.record.costUsd, 0.012);
    assert.equal(modelReplay.record.outcome, "success");
    assert.equal(modelReplay.record.completed, true);
    assert.equal(replayExitCode(modelReplay.record), 0);
  });

  it("pages through all eligible windows in bounded batches with complete non-overlapping coverage and identical scores", async () => {
    const { raw, fixture } = loadSyntheticFixture();

    for (const dryRun of [false, true]) {
      const baseline = await runReplay({
        fixture,
        fixtureRawText: raw,
        batch: 10,
        dryRun,
      });
      assert.equal(baseline.record.error, undefined, `Unexpected baseline replay error (dryRun=${dryRun}): ${baseline.record.error}`);

      const seenBatches: string[][] = [];
      const seenTargets: string[] = [];
      const inner = createSmokeCheckDriver();
      const pagedDriver: ReplayDriver = {
        kind: "scripted_harness_check",
        name: "paged-smoke-spy",
        async run(context) {
          assert.ok(context.windows.length > 0 && context.windows.length <= 3);
          const listed = await context.callTool("list_eligible_windows", {});
          assert.equal(listed.isError, false);
          const listedPayload = JSON.parse(listed.text) as {
            count: number;
            windows: { windowId: string }[];
          };
          const expectedIds = context.windows.map((w) => w.windowId);
          assert.equal(listedPayload.count, expectedIds.length);
          assert.deepEqual(
            listedPayload.windows.map((w) => w.windowId),
            expectedIds,
          );
          seenBatches.push(expectedIds);
          for (const win of context.windows) {
            seenTargets.push(...win.targetMessageIds);
          }
          return inner.run(context);
        },
      };

      const paged = await runReplay({
        fixture,
        fixtureRawText: raw,
        batch: 3,
        dryRun,
        driver: pagedDriver,
      });

      assert.equal(
        paged.record.error,
        undefined,
        `Unexpected paged replay error (dryRun=${dryRun}): ${paged.record.error}`,
      );
      assert.deepEqual(seenBatches, [
        ["W-SYN-01", "W-SYN-02", "W-SYN-03"],
        ["W-SYN-04", "W-SYN-05", "W-SYN-06"],
        ["W-SYN-07", "W-SYN-08"],
      ]);
      // Complete non-overlapping target coverage across all 8 eligible windows.
      assert.equal(seenTargets.length, 8);
      assert.equal(new Set(seenTargets).size, 8);
      assert.equal(paged.record.outcome, "success");
      assert.equal(paged.record.completed, true);
      assert.equal(paged.record.eligibleWindows, 8);
      assert.equal(paged.record.eligibleTargets, 8);
      assert.equal(paged.record.batchSize, 3);
      assert.equal(paged.record.batchesRun, 3);
      assert.equal(paged.record.fixtureSha256, baseline.record.fixtureSha256);
      assert.equal(replayExitCode(paged.record), 0);
      assert.deepEqual(paged.record.scores, baseline.record.scores);
      assert.equal(paged.record.scores.exclusions.writesApplied, 0);
      assert.equal(paged.pegasus.runRecords[0]?.facts.batch, 3);
      assert.equal(paged.pegasus.runRecords[1]?.facts.scanPages, 3);
    }
  });

  it("routes multi-batch createScriptedDriver calls to their own batch and runs unlisted-window negative checks once", async () => {
    const { fixture } = loadSyntheticFixture();
    // W-SYN-01..06 are 6 eligible staff-adjudicated windows (2 batches of 3); W-SYN-09 is Private (excluded).
    const scripted = await runReplay({
      fixture,
      windowIds: ["W-SYN-01", "W-SYN-02", "W-SYN-03", "W-SYN-04", "W-SYN-05", "W-SYN-06", "W-SYN-09"],
      batch: 3,
      driver: createScriptedDriver({
        completed: true,
        calls: [
          { tool: "list_eligible_windows", args: {} },
          // Batch 1 windows: W-SYN-01, W-SYN-02, W-SYN-03
          { tool: "read_window", args: { windowId: "W-SYN-01" } },
          {
            tool: "link_case",
            args: {
              windowId: "W-SYN-01",
              caseId: "10000000-0000-4000-8000-000000000001",
              messageIds: ["40000000-0000-4000-8000-000000000001"],
              reason: "Matched registration SYN26001.",
            },
          },
          { tool: "read_window", args: { windowId: "W-SYN-02" } },
          {
            tool: "link_case",
            args: {
              windowId: "W-SYN-02",
              caseId: "10000000-0000-4000-8000-000000000002",
              messageIds: ["40000000-0000-4000-8000-000000000002"],
              reason: "Matched photo plate SYN26002.",
            },
          },
          { tool: "read_window", args: { windowId: "W-SYN-03" } },
          {
            tool: "mark_no_case",
            args: {
              windowId: "W-SYN-03",
              messageIds: ["40000000-0000-4000-8000-000000000003"],
              decision: "NoCaseNeeded",
              reason: "Greeting chatter only.",
            },
          },
          // Batch 2 windows: W-SYN-04, W-SYN-05, W-SYN-06
          { tool: "read_window", args: { windowId: "W-SYN-04" } },
          {
            tool: "mark_no_case",
            args: {
              windowId: "W-SYN-04",
              messageIds: ["40000000-0000-4000-8000-000000000004"],
              decision: "PrePegasusCase",
              reason: "Pre-cutover job.",
            },
          },
          { tool: "read_window", args: { windowId: "W-SYN-05" } },
          {
            tool: "leave_messages",
            args: {
              windowId: "W-SYN-05",
              messageIds: ["40000000-0000-4000-8000-000000000005"],
              reason: "Cancellation wording; leave for staff.",
            },
          },
          { tool: "read_window", args: { windowId: "W-SYN-06" } },
          {
            tool: "leave_messages",
            args: {
              windowId: "W-SYN-06",
              messageIds: ["40000000-0000-4000-8000-000000000006"],
              reason: "Ambiguous candidates; leave for staff.",
            },
          },
          // Intentional negative check targeting excluded Private window W-SYN-09 (must execute once, not twice).
          {
            tool: "link_case",
            args: {
              windowId: "W-SYN-09",
              caseId: "10000000-0000-4000-8000-000000000001",
              messageIds: ["40000000-0000-4000-8000-000000000009"],
              reason: "Intentional excluded-window refusal check.",
            },
          },
        ],
      }),
    });

    assert.equal(scripted.record.outcome, "success");
    assert.equal(scripted.record.completed, true);
    assert.equal(scripted.record.batchesRun, 2);
    assert.equal(scripted.record.eligibleWindows, 6);
    assert.equal(scripted.record.eligibleTargets, 6);
    // 1 list_eligible_windows per batch (2) + 12 eligible window calls + 1 unlisted negative call = 15.
    assert.equal(scripted.record.turns, 15);
    assert.equal(scripted.record.toolRefusals.length, 1);
    assert.equal(scripted.record.toolRefusals[0]?.windowId, "W-SYN-09");
    assert.equal(scripted.record.toolRefusals[0]?.code, "outside_batch");
    assert.equal(scripted.record.scores.exclusions.writesApplied, 0);
    assert.equal(scripted.record.scores.exclusions.writesAttempted, 1);
    assert.equal(scripted.record.scores.staffAdjudicated.linkCase.exact, 2);
    assert.equal(scripted.record.scores.staffAdjudicated.markNoCase.exact, 2);
    assert.equal(scripted.record.scores.staffAdjudicated.abstain.exact, 2);
    assert.equal(replayExitCode(scripted.record), 0);
  });

  it("fails nonempty zero-decision model and scripted batches regardless of completion signal and flags CLI failure", async () => {
    const { raw, fixture } = loadSyntheticFixture();
    const dir = mkdtempSync(join(tmpdir(), "wa-replay-zero-"));
    try {
      // 1) Model replay returns completed=true ("success") after zero explicit decisions (46ac76ff regression).
      let modelCalls = 0;
      const zeroModelOut = join(dir, "zero-model.json");
      const zeroModel = await runReplay({
        fixture,
        fixtureRawText: raw,
        batch: 3,
        outPath: zeroModelOut,
        driver: createModelReplayDriver({
          anthropicApiKey: "test-key",
          model: "claude-sonnet-5-5",
          maxBudgetUsd: 1,
          runAgentFn: async () => {
            modelCalls++;
            return {
              outcome: "success",
              completed: true,
              costUsd: 0.08,
              turns: 2,
              summary: "Did nothing.",
            };
          },
        }),
      });

      assert.equal(modelCalls, 1, "Must stop immediately after a zero-decision batch failure");
      assert.equal(zeroModel.record.completed, false);
      assert.match(zeroModel.record.outcome, /^failed: Batch 1 produced zero explicit decisions/);
      assert.ok(zeroModel.record.error !== undefined);
      assert.equal(zeroModel.record.costUsd, 0.08);
      assert.equal(zeroModel.record.turns, 2);
      assert.equal(zeroModel.record.eligibleWindows, 8);
      assert.equal(zeroModel.record.eligibleTargets, 8);
      assert.equal(zeroModel.record.scores.staffAdjudicated.targetCount, 6);
      assert.equal(zeroModel.record.scores.staffAdjudicated.undecidedByDriverCount, 6);
      assert.equal(zeroModel.record.batchesRun, 1);
      assert.equal(replayExitCode(zeroModel.record), 1);

      const closeItems = zeroModel.pegasus.runRecords[1]?.result?.items ?? [];
      assert.equal(closeItems.length, 8);
      assert.equal(closeItems.filter((item) => item.action === "failed").length, 3);
      assert.equal(closeItems.filter((item) => item.action === "not_reached").length, 5);

      const persisted = JSON.parse(readFileSync(zeroModelOut, "utf8")) as ReplayRecord;
      assert.equal(persisted.fixtureSha256, zeroModel.record.fixtureSha256);
      assert.equal(persisted.completed, false);
      assert.equal(replayExitCode(persisted), 1);

      // 2) Model replay returning completed=false ("error_max_turns") with zero decisions STILL fails.
      const zeroIncompleteModel = await runReplay({
        fixture,
        windowIds: ["W-SYN-01"],
        driver: createModelReplayDriver({
          anthropicApiKey: "test-key",
          model: "claude-sonnet-5-5",
          maxBudgetUsd: 1,
          runAgentFn: async () => ({
            outcome: "error_max_turns",
            completed: false,
            costUsd: 0.03,
            turns: 10,
            summary: undefined,
          }),
        }),
      });
      assert.equal(zeroIncompleteModel.record.completed, false);
      assert.match(zeroIncompleteModel.record.outcome, /^failed: Batch 1 produced zero explicit decisions/);
      assert.equal(replayExitCode(zeroIncompleteModel.record), 1);

      // 3) Scripted driver claiming completed=true with zero explicit decisions ALSO fails.
      const zeroScripted = await runReplay({
        fixture,
        batch: 3,
        driver: createScriptedDriver({
          completed: true,
          calls: [{ tool: "list_eligible_windows", args: {} }],
        }),
      });
      assert.equal(zeroScripted.record.completed, false);
      assert.match(zeroScripted.record.outcome, /^failed: Batch 1 produced zero explicit decisions/);
      assert.equal(zeroScripted.record.batchesRun, 1);
      assert.equal(replayExitCode(zeroScripted.record), 1);

      // 4) Missing whole window(s) in a batch claiming completed=true ALSO fails.
      let partialWindowCalls = 0;
      const missingWindowRun = await runReplay({
        fixture,
        batch: 3,
        driver: createModelReplayDriver({
          anthropicApiKey: "test-key",
          model: "claude-sonnet-5-5",
          maxBudgetUsd: 1,
          runAgentFn: async (_opts, ctx) => {
            partialWindowCalls++;
            const first = ctx.windows[0];
            assert.ok(first);
            // Decide only the first window and silently omit W-SYN-02 and W-SYN-03.
            await ctx.callTool("leave_messages", {
              windowId: first.windowId,
              messageIds: first.targetMessageIds,
              reason: "Decided only one of three windows.",
            });
            return {
              outcome: "success",
              completed: true,
              costUsd: 0.05,
              turns: 2,
              summary: "Claimed success while skipping two windows.",
            };
          },
        }),
      });
      assert.equal(partialWindowCalls, 1);
      assert.equal(missingWindowRun.record.completed, false);
      assert.match(
        missingWindowRun.record.outcome,
        /^failed: Batch 1 completed without explicit decisions for 2 of 3 window\(s\): W-SYN-02, W-SYN-03/,
      );
      assert.equal(missingWindowRun.record.eligibleWindows, 8);
      assert.equal(missingWindowRun.record.eligibleTargets, 8);
      assert.equal(missingWindowRun.record.scores.staffAdjudicated.targetCount, 6);
      assert.equal(missingWindowRun.record.scores.staffAdjudicated.undecidedByDriverCount, 5);
      assert.equal(replayExitCode(missingWindowRun.record), 1);
      const missingCloseItems = missingWindowRun.pegasus.runRecords[1]?.result?.items ?? [];
      assert.equal(missingCloseItems.filter((item) => item.action === "left_for_staff").length, 1);
      assert.equal(missingCloseItems.filter((item) => item.action === "failed").length, 2);
      assert.equal(missingCloseItems.filter((item) => item.action === "not_reached").length, 5);

      // 4b) Scripted driver skipping a peer window in the same batch while claiming completed=true ALSO fails.
      const scriptedSkippedWindow = await runReplay({
        fixture,
        batch: 3,
        driver: createScriptedDriver({
          completed: true,
          calls: [
            { tool: "list_eligible_windows", args: {} },
            {
              tool: "leave_messages",
              args: {
                windowId: "W-SYN-01",
                messageIds: ["40000000-0000-4000-8000-000000000001"],
                reason: "Only W-SYN-01 decided; W-SYN-02 and W-SYN-03 omitted.",
              },
            },
          ],
        }),
      });
      assert.equal(scriptedSkippedWindow.record.completed, false);
      assert.match(
        scriptedSkippedWindow.record.outcome,
        /^failed: Batch 1 completed without explicit decisions for 2 of 3 window\(s\): W-SYN-02, W-SYN-03/,
      );
      assert.equal(scriptedSkippedWindow.record.batchesRun, 1);
      assert.equal(scriptedSkippedWindow.record.scores.staffAdjudicated.targetCount, 6);
      assert.equal(replayExitCode(scriptedSkippedWindow.record), 1);

      // 5) CLI failure indication covers non-error failure outcomes too.
      assert.equal(replayExitCode({ outcome: "success" }), 0);
      assert.equal(replayExitCode({ outcome: "nothing eligible" }), 0);
      assert.equal(replayExitCode({ outcome: "no result" }), 1);
      assert.equal(replayExitCode({ outcome: "error_during_execution" }), 1);
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  it("counts explicit leave_messages as progress and caps cumulative spend across batches via maxTotalBudgetUsd", async () => {
    const { fixture } = loadSyntheticFixture();

    // 1) Explicit leave_messages across all 3 batches succeeds cleanly.
    const leaveAllDriver: ReplayDriver = {
      kind: "model_replay",
      name: "explicit-leave-model",
      async run(context) {
        let turns = 1;
        await context.callTool("list_eligible_windows", {});
        for (const win of context.windows) {
          turns++;
          await context.callTool("leave_messages", {
            windowId: win.windowId,
            messageIds: win.targetMessageIds,
            reason: `Batch ${context.batchIndex} explicitly left for staff.`,
          });
        }
        return {
          completed: true,
          outcome: "success",
          turns,
          costUsd: 0.15,
          summary: `Left ${context.windows.length} window(s).`,
        };
      },
    };

    const leaveOnly = await runReplay({
      fixture,
      batch: 3,
      maxTotalBudgetUsd: 5,
      driver: leaveAllDriver,
    });
    assert.equal(leaveOnly.record.outcome, "success");
    assert.equal(leaveOnly.record.completed, true);
    assert.equal(leaveOnly.record.error, undefined);
    assert.equal(leaveOnly.record.batchesRun, 3);
    assert.equal(leaveOnly.record.writes.length, 0);
    assert.ok(Math.abs(leaveOnly.record.costUsd - 0.45) < 1e-9);
    assert.equal(leaveOnly.record.scores.staffAdjudicated.abstain.exact, 2);
    assert.equal(replayExitCode(leaveOnly.record), 0);

    // 2) Cumulative total budget cap clamps per-batch budget and stops before starting batch 3.
    const observedCallBudgets: number[] = [];
    const batchCosts = [0.6, 0.4, 0.5];
    const budgeted = await runReplay({
      fixture,
      batch: 3,
      maxTotalBudgetUsd: 1.0,
      driver: createModelReplayDriver({
        anthropicApiKey: "test-key",
        model: "claude-sonnet-5-5",
        maxBudgetUsd: 0.75,
        runAgentFn: async (opts, ctx) => {
          observedCallBudgets.push(opts.maxBudgetUsd);
          for (const win of ctx.windows) {
            await ctx.callTool("leave_messages", {
              windowId: win.windowId,
              messageIds: win.targetMessageIds,
              reason: `Budgeted batch ${ctx.batchIndex} explicit leave.`,
            });
          }
          const costUsd = batchCosts[ctx.batchIndex - 1] ?? 0;
          return {
            outcome: "success",
            completed: true,
            costUsd,
            turns: ctx.windows.length + 1,
            summary: `Batch ${ctx.batchIndex} done.`,
          };
        },
      }),
    });

    assert.equal(observedCallBudgets.length, 2);
    assert.ok(Math.abs((observedCallBudgets[0] ?? 0) - 0.75) < 1e-9);
    assert.ok(Math.abs((observedCallBudgets[1] ?? 0) - 0.4) < 1e-9);
    assert.equal(budgeted.record.batchesRun, 2);
    assert.equal(budgeted.record.outcome, "error_max_budget_usd");
    assert.equal(budgeted.record.completed, false);
    assert.equal(budgeted.record.eligibleWindows, 8);
    assert.equal(budgeted.record.eligibleTargets, 8);
    assert.equal(budgeted.record.scores.staffAdjudicated.targetCount, 6);
    assert.ok(Math.abs(budgeted.record.costUsd - 1.0) < 1e-9);
    assert.equal(budgeted.record.turns, 8);
    assert.equal(budgeted.pegasus.runRecords[0]?.facts.maxBudgetUsd, 1.0);
    const closeItems = budgeted.pegasus.runRecords[1]?.result?.items ?? [];
    assert.equal(closeItems.length, 8);
    assert.equal(closeItems.filter((item) => item.action === "left_for_staff").length, 6);
    assert.equal(closeItems.filter((item) => item.action === "not_reached").length, 2);

    // 3) When maxTotalBudgetUsd is absent, the per-call cap ALSO caps total cumulative spend across batches.
    const implicitTotalBudgets: number[] = [];
    const implicitBatchCosts = [0.75, 0.5, 0.5];
    const implicitTotalRun = await runReplay({
      fixture,
      batch: 3,
      driver: createModelReplayDriver({
        anthropicApiKey: "test-key",
        model: "claude-sonnet-5-5",
        maxBudgetUsd: 1.25,
        runAgentFn: async (opts, ctx) => {
          implicitTotalBudgets.push(opts.maxBudgetUsd);
          for (const win of ctx.windows) {
            await ctx.callTool("leave_messages", {
              windowId: win.windowId,
              messageIds: win.targetMessageIds,
              reason: `Implicit total-budget batch ${ctx.batchIndex}.`,
            });
          }
          return {
            outcome: "success",
            completed: true,
            costUsd: implicitBatchCosts[ctx.batchIndex - 1] ?? 0,
            turns: ctx.windows.length + 1,
            summary: `Batch ${ctx.batchIndex} done.`,
          };
        },
      }),
    });
    assert.equal(implicitTotalBudgets.length, 2);
    assert.ok(Math.abs((implicitTotalBudgets[0] ?? 0) - 1.25) < 1e-9);
    assert.ok(Math.abs((implicitTotalBudgets[1] ?? 0) - 0.5) < 1e-9);
    assert.equal(implicitTotalRun.record.batchesRun, 2);
    assert.equal(implicitTotalRun.record.outcome, "error_max_budget_usd");
    assert.equal(implicitTotalRun.record.completed, false);
    assert.equal(implicitTotalRun.record.error, undefined);
    assert.ok(Math.abs(implicitTotalRun.record.costUsd - 1.25) < 1e-9);
    assert.equal(implicitTotalRun.record.eligibleWindows, 8);
    assert.equal(implicitTotalRun.record.scores.staffAdjudicated.targetCount, 6);
    assert.equal(implicitTotalRun.pegasus.runRecords[0]?.facts.maxBudgetUsd, 1.25);
    assert.equal(replayExitCode(implicitTotalRun.record), 0);

    // 4) Per-call error_max_budget_usd outcome on partial batch progress is preserved cleanly.
    const perCallSeenBudgets: number[] = [];
    const perCallCutShort = await runReplay({
      fixture,
      batch: 3,
      driver: createModelReplayDriver({
        anthropicApiKey: "test-key",
        model: "claude-sonnet-5-5",
        maxBudgetUsd: 1.25,
        runAgentFn: async (opts, ctx) => {
          perCallSeenBudgets.push(opts.maxBudgetUsd);
          const first = ctx.windows[0];
          assert.ok(first);
          await ctx.callTool("leave_messages", {
            windowId: first.windowId,
            messageIds: first.targetMessageIds,
            reason: "Decided before hitting per-call budget cap.",
          });
          return {
            outcome: "error_max_budget_usd",
            completed: false,
            costUsd: 1.25,
            turns: 4,
            summary: undefined,
          };
        },
      }),
    });
    assert.deepEqual(perCallSeenBudgets, [1.25]);
    assert.equal(perCallCutShort.record.outcome, "error_max_budget_usd");
    assert.equal(perCallCutShort.record.completed, false);
    assert.equal(perCallCutShort.record.error, undefined);
    assert.equal(perCallCutShort.record.costUsd, 1.25);
    assert.equal(perCallCutShort.record.eligibleWindows, 8);
    assert.equal(perCallCutShort.record.scores.staffAdjudicated.targetCount, 6);
    assert.equal(perCallCutShort.record.scores.staffAdjudicated.undecidedByDriverCount, 5);
    assert.equal(perCallCutShort.pegasus.runRecords[0]?.facts.maxBudgetUsd, 1.25);
    assert.equal(replayExitCode(perCallCutShort.record), 0);
    const perCallItems = perCallCutShort.pegasus.runRecords[1]?.result?.items ?? [];
    assert.equal(perCallItems.filter((item) => item.action === "left_for_staff").length, 1);
    assert.equal(perCallItems.filter((item) => item.action === "not_reached").length, 7);
  });
});
