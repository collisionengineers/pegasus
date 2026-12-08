import assert from "node:assert/strict";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { describe, it } from "node:test";
import { parseReplayFixture, type ReplayFixture } from "../src/fixture.js";
import { WhatsAppSystemPrompt } from "../src/prompt.js";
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
import { NoVerdict } from "../src/runs.js";
import { ReadWindowMaxResponseChars, type WhatsAppWindowReadPage } from "../src/tools.js";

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
        /^failed: Batch 1 completed without explicit decisions for 2 of 3 eligible target\(s\) in 2 window\(s\): W-SYN-02 \(1\/1 missing\), W-SYN-03 \(1\/1 missing\)/,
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
        /^failed: Batch 1 completed without explicit decisions for 2 of 3 eligible target\(s\) in 2 window\(s\): W-SYN-02 \(1\/1 missing\), W-SYN-03 \(1\/1 missing\)/,
      );
      assert.equal(scriptedSkippedWindow.record.batchesRun, 1);
      assert.equal(scriptedSkippedWindow.record.scores.staffAdjudicated.targetCount, 6);
      assert.equal(replayExitCode(scriptedSkippedWindow.record), 1);

      // 4c) Partially decided multi-target window (W023 regression): mixed confirmed decisions
      //     (link_case + mark_no_case) + one non-abstaining refusal (unknown_case) + one silently
      //     omitted target MUST fail on completed=true while preserving confirmed decisions and
      //     original refusal evidence.
      const baseW01 = fixture.windows.find((w) => w.windowId === "W-SYN-01");
      const baseW03 = fixture.windows.find((w) => w.windowId === "W-SYN-03");
      assert.ok(baseW01 && baseW03);
      const m01 = baseW01.messages[0];
      const m03 = baseW03.messages[0];
      assert.ok(m01 && m03);
      const mixLinkId = "60000000-0000-4000-8000-000000000001";
      const mixMarkId = "60000000-0000-4000-8000-000000000002";
      const mixRefusedId = "60000000-0000-4000-8000-000000000003";
      const mixOmittedId = "60000000-0000-4000-8000-000000000004";
      const mixedFixture: ReplayFixture = {
        schemaVersion: 1,
        source: fixture.source,
        cases: fixture.cases,
        windows: [
          {
            ...baseW01,
            windowId: "W023",
            targetMessageIds: [mixLinkId, mixMarkId, mixRefusedId, mixOmittedId],
            messages: [
              { ...m01, messageId: mixLinkId, timestampUtc: "2026-12-05T09:15:00Z", isTarget: true },
              { ...m03, messageId: mixMarkId, timestampUtc: "2026-12-05T09:16:00Z", isTarget: true },
              { ...m01, messageId: mixRefusedId, timestampUtc: "2026-12-05T09:17:00Z", isTarget: true },
              { ...m03, messageId: mixOmittedId, timestampUtc: "2026-12-05T09:18:00Z", isTarget: true },
            ],
            adjudication: {
              status: "staff_adjudicated",
              adjudicatedBy: "synthetic-fixture",
              expected: {
                [mixLinkId]: {
                  action: "link_case",
                  caseId: "10000000-0000-4000-8000-000000000001",
                  caseReference: "SYN26001",
                },
                [mixMarkId]: { action: "mark_no_case", decision: "NoCaseNeeded" },
                [mixRefusedId]: {
                  action: "link_case",
                  caseId: "10000000-0000-4000-8000-000000000001",
                  caseReference: "SYN26001",
                },
                [mixOmittedId]: { action: "mark_no_case", decision: "NoCaseNeeded" },
              },
            },
          },
        ],
      };

      const partialMixed = await runReplay({
        fixture: mixedFixture,
        driver: createScriptedDriver({
          completed: true,
          calls: [
            { tool: "list_eligible_windows", args: {} },
            { tool: "read_window", args: { windowId: "W023" } },
            {
              tool: "link_case",
              args: {
                windowId: "W023",
                caseId: "10000000-0000-4000-8000-000000000001",
                messageIds: [mixLinkId],
                reason: "Confirmed VRM match SYN26001.",
              },
            },
            {
              tool: "mark_no_case",
              args: {
                windowId: "W023",
                messageIds: [mixMarkId],
                decision: "NoCaseNeeded",
                reason: "Greeting chatter.",
              },
            },
            {
              tool: "link_case",
              args: {
                windowId: "W023",
                caseId: "10000000-0000-4000-8000-000000000099",
                messageIds: [mixRefusedId],
                reason: "Unknown Case id refusal must be preserved.",
              },
            },
            // mixOmittedId is intentionally left with zero decision.
          ],
        }),
      });

      assert.equal(partialMixed.record.completed, false);
      assert.match(
        partialMixed.record.outcome,
        /^failed: Batch 1 completed without explicit decisions for 2 of 4 eligible target\(s\) in 1 window\(s\): W023 \(2\/4 missing\)/,
      );
      assert.equal(replayExitCode(partialMixed.record), 1);
      // Confirmed link + mark decisions and writes are preserved.
      assert.equal(partialMixed.record.writes.length, 2);
      assert.equal(partialMixed.record.scores.staffAdjudicated.targetCount, 4);
      assert.equal(partialMixed.record.scores.staffAdjudicated.decidedCount, 2);
      assert.equal(partialMixed.record.scores.staffAdjudicated.undecidedByDriverCount, 2);
      assert.equal(partialMixed.record.scores.staffAdjudicated.linkCase.exact, 1);
      assert.equal(partialMixed.record.scores.staffAdjudicated.markNoCase.exact, 1);
      // Original unknown_case refusal evidence is preserved (never overwritten by NoVerdict),
      // while the silently omitted target gets NoVerdict.
      const mixItems = partialMixed.pegasus.runRecords[1]?.result?.items ?? [];
      assert.equal(mixItems.length, 4);
      assert.equal(mixItems.find((i) => i.messageId === mixLinkId)?.action, "linked");
      assert.equal(mixItems.find((i) => i.messageId === mixMarkId)?.action, "marked");
      const refusedItem = mixItems.find((i) => i.messageId === mixRefusedId);
      assert.equal(refusedItem?.action, "failed");
      assert.match(refusedItem?.refusal ?? "", /^unknown_case:/);
      const omittedItem = mixItems.find((i) => i.messageId === mixOmittedId);
      assert.equal(omittedItem?.action, "failed");
      assert.equal(omittedItem?.refusal, NoVerdict);
      assert.equal(partialMixed.record.toolRefusals.some((r) => r.messageId === mixRefusedId && r.code === "unknown_case"), true);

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

  it("consumes all 58 targets of a W006-scale 64-message window via read_window cursor paging with every serialized tool result under ReadWindowMaxResponseChars", async () => {
    const { fixture: base } = loadSyntheticFixture();
    const templateWin = base.windows.find((w) => w.windowId === "W-SYN-01");
    assert.ok(templateWin);
    const templateMsg = templateWin.messages[0];
    assert.ok(templateMsg);

    const messages: typeof templateWin.messages = [];
    const targetIds: string[] = [];
    for (let i = 0; i < 64; i++) {
      const id = `70000000-0000-4000-8000-${String(i + 1).padStart(12, "0")}`;
      const isTarget = i >= 3 && i < 61; // 58 targets
      if (isTarget) {
        targetIds.push(id);
      }
      const minute = String(i % 60).padStart(2, "0");
      const hour = String(9 + Math.floor(i / 60)).padStart(2, "0");
      const body = i === 3
        ? `W006_FIRST_TARGET AB12 CDE ${"A".repeat(2500)} END_FIRST`
        : i === 60
          ? `W006_LAST_TARGET AB12 CDE ${"Z".repeat(2500)} END_LAST`
          : `W006 message ${i + 1} for AB12 CDE (${"M".repeat(700)}).`;
      messages.push({
        ...templateMsg,
        messageId: id,
        timestampUtc: `2026-12-05T${hour}:${minute}:00Z`,
        body,
        registrations: isTarget ? ["AB12CDE"] : [],
        isTarget,
        triageDisposition: isTarget ? ("Undecided" as const) : ("NoCaseNeeded" as const),
      });
    }

    const w006Fixture: ReplayFixture = {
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

    const observedToolPayloadSizes: number[] = [];
    let readPages = 0;
    const seenTargets: string[] = [];
    let sawFirst = false;
    let sawLast = false;

    const w006Driver: ReplayDriver = {
      kind: "scripted_harness_check",
      name: "w006-cursor-consumer",
      async run(context) {
        let turns = 0;
        const listed = await context.callTool("list_eligible_windows", {});
        turns++;
        assert.equal(listed.isError, false);
        observedToolPayloadSizes.push(listed.text.length);
        assert.ok(listed.text.length <= ReadWindowMaxResponseChars);

        let pageCursor: string | null = null;
        for (;;) {
          const readRes = await context.callTool(
            "read_window",
            pageCursor !== null ? { windowId: "W006", cursor: pageCursor } : { windowId: "W006" },
          );
          turns++;
          assert.equal(readRes.isError, false);
          const readByteLength = Buffer.byteLength(readRes.text, "utf8");
          observedToolPayloadSizes.push(readByteLength);
          assert.ok(
            readByteLength <= ReadWindowMaxResponseChars,
            `read_window page ${readPages + 1} UTF-8 byte length ${readByteLength} exceeded ${ReadWindowMaxResponseChars}`,
          );
          readPages++;
          const page = JSON.parse(readRes.text) as WhatsAppWindowReadPage;
          for (const msg of page.messages) {
            if (msg.isTarget) {
              seenTargets.push(msg.messageId);
              if (msg.body?.includes("W006_FIRST_TARGET") && msg.body.includes("END_FIRST")) {
                sawFirst = true;
              }
              if (msg.body?.includes("W006_LAST_TARGET") && msg.body.includes("END_LAST")) {
                sawLast = true;
              }
            }
          }
          if (!page.page.hasMore || !page.page.nextCursor) {
            break;
          }
          pageCursor = page.page.nextCursor;
        }

        // Explicitly decide all 58 targets across link_case (first 50) + leave_messages (last 8).
        const first50 = seenTargets.slice(0, 50);
        const last8 = seenTargets.slice(50);
        const linkRes = await context.callTool("link_case", {
          windowId: "W006",
          caseId: "10000000-0000-4000-8000-000000000001",
          messageIds: first50,
          reason: "Matched AB12CDE across paged W006 window.",
        });
        turns++;
        assert.equal(linkRes.isError, false);
        observedToolPayloadSizes.push(linkRes.text.length);

        const leaveRes = await context.callTool("leave_messages", {
          windowId: "W006",
          messageIds: last8,
          reason: "Left final 8 W006 targets for staff.",
        });
        turns++;
        assert.equal(leaveRes.isError, false);
        observedToolPayloadSizes.push(leaveRes.text.length);

        return {
          completed: true,
          outcome: "success",
          turns,
          costUsd: 0,
          summary: `Consumed ${seenTargets.length} targets across ${readPages} read_window pages.`,
        };
      },
    };

    const result = await runReplay({
      fixture: w006Fixture,
      driver: w006Driver,
    });

    assert.equal(result.record.error, undefined, `Unexpected W006 replay error: ${result.record.error}`);
    assert.equal(result.record.outcome, "success");
    assert.equal(result.record.completed, true);
    assert.equal(replayExitCode(result.record), 0);
    assert.ok(readPages > 1, "Expected W006 to require multiple read_window pages");
    assert.equal(seenTargets.length, 58);
    assert.deepEqual(seenTargets, targetIds);
    assert.equal(sawFirst, true);
    assert.equal(sawLast, true);
    assert.ok(observedToolPayloadSizes.every((size) => size <= ReadWindowMaxResponseChars));
    assert.equal(result.record.scores.unadjudicated.targetCount, 58);
    assert.equal(result.record.scores.unadjudicated.byPredictedAction.link_case, 50);
    assert.equal(result.record.scores.unadjudicated.byPredictedAction.abstain, 8);
    assert.equal(result.record.scores.unadjudicated.byPredictedAction.none, 0);

    // Default smoke driver also enumerates all 58 targets cleanly from paged read_window data.
    const smokeW006 = await runReplay({ fixture: w006Fixture });
    assert.equal(smokeW006.record.error, undefined, `Unexpected smoke W006 error: ${smokeW006.record.error}`);
    assert.equal(smokeW006.record.outcome, "success");
    assert.equal(smokeW006.record.scores.unadjudicated.targetCount, 58);
    assert.equal(smokeW006.record.scores.unadjudicated.byPredictedAction.link_case, 58);
    assert.equal(smokeW006.record.scores.unadjudicated.byPredictedAction.none, 0);
  });

  it("leaves a PDF whose filename carries one Case's reference and another Case's registration for staff without linking or marking", async () => {
    // Scope the prompt assertion strictly to the PDF conflict rule line itself.
    const pdfConflictRule = WhatsAppSystemPrompt
      .split("\n")
      .find((line) => line.includes("CONFLICTING PDF FILENAME EVIDENCE"));
    assert.ok(pdfConflictRule, "Expected WhatsAppSystemPrompt to define CONFLICTING PDF FILENAME EVIDENCE.");
    assert.match(pdfConflictRule, /Case reference and a vehicle registration that resolve to two distinct Pegasus Cases/i);
    assert.match(pdfConflictRule, /leave the message for staff with leave_messages/i);
    assert.match(pdfConflictRule, /Never link by either signal alone and never mark as NoCaseNeeded or PrePegasusCase/i);

    const { fixture: base } = loadSyntheticFixture();
    const baseW01 = base.windows.find((w) => w.windowId === "W-SYN-01");
    const caseRefMatch = base.cases.find((c) => c.caseReference === "SYN26001");
    const caseVrmMatch = base.cases.find((c) => c.caseReference === "SYN26002");
    assert.ok(baseW01 && baseW01.messages[0] && caseRefMatch && caseVrmMatch);

    const conflictMessageId = "91000000-0000-4000-8000-000000000110";
    const conflictFixture: ReplayFixture = {
      ...base,
      windows: [
        {
          ...baseW01,
          windowId: "W110-CONFLICT",
          targetMessageIds: [conflictMessageId],
          candidateCases: [caseVrmMatch],
          messages: [
            {
              ...baseW01.messages[0],
              messageId: conflictMessageId,
              messageType: "document",
              body: null,
              fileName: "SYN26001 CD34EFG Repairable report.pdf",
              mimeType: "application/pdf",
              registrations: ["CD34EFG"],
              pdfText: "Repairable inspection report attached.",
              isTarget: true,
            },
          ],
          adjudication: {
            status: "staff_adjudicated",
            adjudicatedBy: "synthetic-fixture",
            expected: {
              [conflictMessageId]: { action: "abstain", reasonKind: "signal_conflict" },
            },
          },
        },
      ],
    };

    let resolvedRefCaseId = "";
    let resolvedVrmCaseId = "";

    const result = await runReplay({
      fixture: conflictFixture,
      driver: {
        kind: "scripted_harness_check",
        name: "pdf-conflict-scripted-check",
        async run(context) {
          await context.callTool("list_eligible_windows", {});
          const readRes = await context.callTool("read_window", { windowId: "W110-CONFLICT" });
          assert.equal(readRes.isError, false);
          const page = JSON.parse(readRes.text) as WhatsAppWindowReadPage;
          assert.equal(page.messages[0]?.fileName, "SYN26001 CD34EFG Repairable report.pdf");

          const refSearch = await context.callTool("search_cases", { windowId: "W110-CONFLICT", query: "SYN26001" });
          const vrmSearch = await context.callTool("search_cases", { windowId: "W110-CONFLICT", query: "CD34EFG" });
          const refHit = (JSON.parse(refSearch.text) as { cases: { caseId: string; caseReference: string }[] }).cases[0];
          const vrmHit = (JSON.parse(vrmSearch.text) as { cases: { caseId: string; caseReference: string }[] }).cases[0];
          assert.ok(refHit && vrmHit);
          resolvedRefCaseId = refHit.caseId;
          resolvedVrmCaseId = vrmHit.caseId;
          assert.notEqual(resolvedRefCaseId, resolvedVrmCaseId);

          const leaveRes = await context.callTool("leave_messages", {
            windowId: "W110-CONFLICT",
            messageIds: [conflictMessageId],
            reason: `PDF filename names ${refHit.caseReference} and registration CD34EFG (${vrmHit.caseReference}); two signals disagree.`,
          });
          assert.equal(leaveRes.isError, false);
          return { completed: true, outcome: "success", turns: 5, costUsd: 0 };
        },
      },
    });

    assert.equal(result.record.error, undefined, `Unexpected replay error: ${result.record.error}`);
    assert.equal(result.record.outcome, "success");
    assert.equal(replayExitCode(result.record), 0);
    assert.equal(resolvedRefCaseId, caseRefMatch.caseId);
    assert.equal(resolvedVrmCaseId, caseVrmMatch.caseId);
    assert.notEqual(resolvedRefCaseId, resolvedVrmCaseId);
    assert.equal(result.record.writes.length, 0);
    assert.equal(result.outcomes.decisions.get(conflictMessageId)?.action, "abstain");
    assert.equal(result.pegasus.runRecords[1]?.result?.items[0]?.action, "left_for_staff");
    assert.equal(result.record.scores.staffAdjudicated.abstain.exact, 1);
    assert.equal(result.record.scores.staffAdjudicated.linkCase.predicted, 0);
    assert.equal(result.record.scores.staffAdjudicated.markNoCase.predicted, 0);
    const afterDetail = await result.pegasus.getWindow("W110-CONFLICT");
    assert.equal(afterDetail?.messages[0]?.triageDisposition, "Undecided");
    assert.deepEqual(afterDetail?.messages[0]?.linkedCaseIds, []);
  });

  it("enforces the three context rules (mixed-vehicle burst, bare Thanks between Cases, short reply after single-Case request) while preserving PDF conflict and eligibility guardrails", async () => {
    const promptLines = WhatsAppSystemPrompt.split("\n");
    const pdfConflictRule = promptLines.find((line) => line.includes("CONFLICTING PDF FILENAME EVIDENCE"));
    const mixedBurstRule = promptLines.find((line) => line.includes("MIXED-VEHICLE PHOTO BURST"));
    const bareThanksRule = promptLines.find((line) => line.includes("BARE ACKNOWLEDGEMENT BETWEEN DIFFERENT CASES"));
    const shortReplyRule = promptLines.find((line) => line.includes("SHORT REPLY AFTER A SINGLE-CASE REQUEST"));

    assert.ok(pdfConflictRule, "Expected PDF conflict rule to remain in WhatsAppSystemPrompt.");
    assert.ok(mixedBurstRule, "Expected MIXED-VEHICLE PHOTO BURST rule in WhatsAppSystemPrompt.");
    assert.match(mixedBurstRule, /match two or more different Pegasus Cases/i);
    assert.match(mixedBurstRule, /leave the ENTIRE burst for staff with leave_messages/i);
    assert.match(mixedBurstRule, /never link individual photos/i);
    assert.match(mixedBurstRule, /only ONE plate matches a Pegasus Case.*may be linked to that Case/i);

    assert.ok(bareThanksRule, "Expected BARE ACKNOWLEDGEMENT BETWEEN DIFFERENT CASES rule in WhatsAppSystemPrompt.");
    assert.match(bareThanksRule, /"Thanks"/i);
    assert.match(bareThanksRule, /two different Cases/i);
    assert.match(bareThanksRule, /mark it as NoCaseNeeded with mark_no_case/i);

    assert.ok(shortReplyRule, "Expected SHORT REPLY AFTER A SINGLE-CASE REQUEST rule in WhatsAppSystemPrompt.");
    assert.match(shortReplyRule, /short reply right after a request or messages about a single Case/i);
    assert.match(shortReplyRule, /left for staff with leave_messages/i);
    assert.match(shortReplyRule, /never link it by proximity alone and never mark it as NoCaseNeeded/i);

    const { fixture: base } = loadSyntheticFixture();
    const baseW01 = base.windows.find((w) => w.windowId === "W-SYN-01");
    const caseOne = base.cases.find((c) => c.caseReference === "SYN26001");
    const caseTwo = base.cases.find((c) => c.caseReference === "SYN26002");
    assert.ok(baseW01 && baseW01.messages[0] && caseOne && caseTwo);
    const tpl = baseW01.messages[0];

    const burstPhoto1 = "92000000-0000-4000-8000-000000000115";
    const burstPhoto2 = "92000000-0000-4000-8000-000000000116";
    const burstPhoto3 = "92000000-0000-4000-8000-000000000117";
    const singleCaseBurstPhoto1 = "92000000-0000-4000-8000-000000000118";
    const singleCaseBurstPhoto2 = "92000000-0000-4000-8000-000000000119";
    const singleCaseBurstPhoto3 = "92000000-0000-4000-8000-000000000120";
    const thanksBefore = "92000000-0000-4000-8000-000000000121";
    const thanksTarget = "92000000-0000-4000-8000-000000000122";
    const thanksAfter = "92000000-0000-4000-8000-000000000123";
    const replyRequest = "92000000-0000-4000-8000-000000000124";
    const replyTarget = "92000000-0000-4000-8000-000000000125";
    const vehicleThanks = "92000000-0000-4000-8000-000000000126";

    const contextFixture: ReplayFixture = {
      ...base,
      windows: [
        {
          ...baseW01,
          windowId: "W-MIXED-BURST",
          targetMessageIds: [burstPhoto1, burstPhoto2, burstPhoto3],
          candidateCases: [caseOne, caseTwo],
          messages: [
            {
              ...tpl,
              messageId: burstPhoto1,
              messageType: "image",
              body: null,
              caption: null,
              fileName: "veh1.jpg",
              mimeType: "image/jpeg",
              registrations: [],
              plateReads: [{ registration: "AB12CDE", confidence: 0.96, outcome: "Suggested", disposition: "Confirmed" }],
              photoPlateRead: { registrations: ["AB12CDE"] },
              timestampUtc: "2026-11-10T10:00:00Z",
              isTarget: true,
            },
            {
              ...tpl,
              messageId: burstPhoto2,
              messageType: "image",
              body: null,
              caption: null,
              fileName: "veh2.jpg",
              mimeType: "image/jpeg",
              registrations: [],
              plateReads: [{ registration: "CD34EFG", confidence: 0.95, outcome: "Suggested", disposition: "Pending" }],
              photoPlateRead: { registrations: ["CD34EFG"] },
              timestampUtc: "2026-11-10T10:00:05Z",
              isTarget: true,
            },
            {
              ...tpl,
              messageId: burstPhoto3,
              messageType: "image",
              body: null,
              caption: null,
              fileName: "closeup.jpg",
              mimeType: "image/jpeg",
              registrations: [],
              timestampUtc: "2026-11-10T10:00:10Z",
              isTarget: true,
            },
          ],
          adjudication: {
            status: "staff_adjudicated",
            adjudicatedBy: "synthetic-fixture",
            expected: {
              [burstPhoto1]: { action: "abstain", reasonKind: "mixed_vehicle_burst" },
              [burstPhoto2]: { action: "abstain", reasonKind: "mixed_vehicle_burst" },
              [burstPhoto3]: { action: "abstain", reasonKind: "mixed_vehicle_burst" },
            },
          },
        },
        {
          ...baseW01,
          windowId: "W-MIXED-BURST-ONE-CASE",
          targetMessageIds: [singleCaseBurstPhoto1, singleCaseBurstPhoto2, singleCaseBurstPhoto3],
          candidateCases: [caseOne],
          messages: [
            {
              ...tpl,
              messageId: singleCaseBurstPhoto1,
              messageType: "image",
              body: null,
              caption: null,
              fileName: "case1.jpg",
              mimeType: "image/jpeg",
              registrations: [],
              plateReads: [{ registration: "AB12CDE", confidence: 0.96, outcome: "Suggested", disposition: "Confirmed" }],
              photoPlateRead: { registrations: ["AB12CDE"] },
              timestampUtc: "2026-11-10T10:15:00Z",
              isTarget: true,
            },
            {
              ...tpl,
              messageId: singleCaseBurstPhoto2,
              messageType: "image",
              body: null,
              caption: null,
              fileName: "other-yard-car.jpg",
              mimeType: "image/jpeg",
              registrations: [],
              plateReads: [{ registration: "ZZ99ZZZ", confidence: 0.92, outcome: "Suggested", disposition: "Pending" }],
              photoPlateRead: { registrations: ["ZZ99ZZZ"] },
              timestampUtc: "2026-11-10T10:15:04Z",
              isTarget: true,
            },
            {
              ...tpl,
              messageId: singleCaseBurstPhoto3,
              messageType: "image",
              body: null,
              caption: null,
              fileName: "damage-closeup.jpg",
              mimeType: "image/jpeg",
              registrations: [],
              timestampUtc: "2026-11-10T10:15:08Z",
              isTarget: true,
            },
          ],
          adjudication: {
            status: "staff_adjudicated",
            adjudicatedBy: "synthetic-fixture",
            expected: {
              [singleCaseBurstPhoto1]: { action: "link_case", caseId: caseOne.caseId, caseReference: caseOne.caseReference },
              [singleCaseBurstPhoto2]: { action: "link_case", caseId: caseOne.caseId, caseReference: caseOne.caseReference },
              [singleCaseBurstPhoto3]: { action: "link_case", caseId: caseOne.caseId, caseReference: caseOne.caseReference },
            },
          },
        },
        {
          ...baseW01,
          windowId: "W-THANKS-BETWEEN",
          targetMessageIds: [thanksTarget],
          candidateCases: [caseOne, caseTwo],
          messages: [
            {
              ...tpl,
              messageId: thanksBefore,
              messageType: "chat",
              body: "Report sent for SYN26001.",
              registrations: [],
              linkedCaseIds: [caseOne.caseId],
              timestampUtc: "2026-11-10T11:00:00Z",
              isTarget: false,
            },
            {
              ...tpl,
              messageId: thanksTarget,
              messageType: "chat",
              body: "Thanks",
              registrations: [],
              timestampUtc: "2026-11-10T11:02:00Z",
              isTarget: true,
            },
            {
              ...tpl,
              messageId: thanksAfter,
              messageType: "chat",
              body: "Can we book SYN26002 tomorrow?",
              registrations: [],
              linkedCaseIds: [caseTwo.caseId],
              timestampUtc: "2026-11-10T11:05:00Z",
              isTarget: false,
            },
          ],
          adjudication: {
            status: "staff_adjudicated",
            adjudicatedBy: "synthetic-fixture",
            expected: {
              [thanksTarget]: { action: "mark_no_case", decision: "NoCaseNeeded" },
            },
          },
        },
        {
          ...baseW01,
          windowId: "W-SHORT-REPLY",
          targetMessageIds: [replyTarget],
          candidateCases: [caseOne],
          messages: [
            {
              ...tpl,
              messageId: replyRequest,
              messageType: "chat",
              fromMe: true,
              isCollisionEngineersSender: true,
              body: "Please send the extra photos for SYN26001.",
              registrations: [],
              linkedCaseIds: [caseOne.caseId],
              timestampUtc: "2026-11-10T12:00:00Z",
              isTarget: false,
            },
            {
              ...tpl,
              messageId: replyTarget,
              messageType: "chat",
              body: "I will, thanks mate!",
              registrations: [],
              timestampUtc: "2026-11-10T12:01:14Z",
              isTarget: true,
            },
          ],
          adjudication: {
            status: "staff_adjudicated",
            adjudicatedBy: "synthetic-fixture",
            expected: {
              [replyTarget]: { action: "abstain", reasonKind: "short_reply_single_case" },
            },
          },
        },
        {
          ...baseW01,
          windowId: "W-GUARDRAIL-VRM-THANKS",
          targetMessageIds: [vehicleThanks],
          candidateCases: [caseOne, caseTwo],
          messages: [
            {
              ...tpl,
              messageId: vehicleThanks,
              messageType: "chat",
              body: "Thanks, AB12CDE sorted",
              registrations: ["AB12CDE"],
              timestampUtc: "2026-11-10T13:00:00Z",
              isTarget: true,
            },
          ],
          adjudication: {
            status: "staff_adjudicated",
            adjudicatedBy: "synthetic-fixture",
            expected: {
              [vehicleThanks]: { action: "abstain", reasonKind: "vehicle_guardrail" },
            },
          },
        },
      ],
    };

    let twoCaseBurstMatchedCases = 0;
    let oneCaseBurstMatchedCases = 0;
    let vehicleMarkRefusal = "";

    const result = await runReplay({
      fixture: contextFixture,
      batch: 10,
      driver: {
        kind: "scripted_harness_check",
        name: "context-rules-scripted-check",
        async run(context) {
          await context.callTool("list_eligible_windows", {});

          // 1a) Mixed-vehicle burst whose plates match two different Cases: leave entire burst for staff.
          const burstRead = await context.callTool("read_window", { windowId: "W-MIXED-BURST" });
          assert.equal(burstRead.isError, false);
          const burstPage = JSON.parse(burstRead.text) as WhatsAppWindowReadPage;
          const burstPlates = new Set(
            burstPage.messages.flatMap((m) =>
              (m.plateReads ?? [])
                .filter((p) => p.outcome === "Suggested" && (p.disposition === "Confirmed" || p.disposition === "Pending") && p.registration)
                .map((p) => p.registration as string),
            ),
          );
          const matchedTwoBurstCaseIds = new Set<string>();
          for (const plate of burstPlates) {
            const found = await context.callTool("search_cases", { windowId: "W-MIXED-BURST", query: plate });
            assert.equal(found.isError, false);
            const hits = (JSON.parse(found.text) as { cases: { caseId: string }[] }).cases;
            for (const hit of hits) {
              matchedTwoBurstCaseIds.add(hit.caseId);
            }
          }
          twoCaseBurstMatchedCases = matchedTwoBurstCaseIds.size;
          assert.equal(twoCaseBurstMatchedCases, 2);
          const leaveBurst = await context.callTool("leave_messages", {
            windowId: "W-MIXED-BURST",
            messageIds: [burstPhoto1, burstPhoto2, burstPhoto3],
            reason: "Mixed-vehicle photo burst matching two different Cases (SYN26001 and SYN26002); leaving entire burst for staff.",
          });
          assert.equal(leaveBurst.isError, false);

          // 1b) Mixed-vehicle burst where only ONE plate matches a Case: link the burst to that Case.
          const singleCaseBurstRead = await context.callTool("read_window", { windowId: "W-MIXED-BURST-ONE-CASE" });
          assert.equal(singleCaseBurstRead.isError, false);
          const singleCaseBurstPage = JSON.parse(singleCaseBurstRead.text) as WhatsAppWindowReadPage;
          const singleBurstPlates = new Set(
            singleCaseBurstPage.messages.flatMap((m) =>
              (m.plateReads ?? [])
                .filter((p) => p.outcome === "Suggested" && (p.disposition === "Confirmed" || p.disposition === "Pending") && p.registration)
                .map((p) => p.registration as string),
            ),
          );
          assert.equal(singleBurstPlates.size, 2);
          const matchedOneBurstCaseIds = new Set<string>();
          for (const plate of singleBurstPlates) {
            const found = await context.callTool("search_cases", { windowId: "W-MIXED-BURST-ONE-CASE", query: plate });
            assert.equal(found.isError, false);
            const hits = (JSON.parse(found.text) as { cases: { caseId: string }[] }).cases;
            for (const hit of hits) {
              matchedOneBurstCaseIds.add(hit.caseId);
            }
          }
          oneCaseBurstMatchedCases = matchedOneBurstCaseIds.size;
          assert.equal(oneCaseBurstMatchedCases, 1);
          const [onlyMatchedCaseId] = [...matchedOneBurstCaseIds];
          assert.ok(onlyMatchedCaseId);
          const linkSingleCaseBurst = await context.callTool("link_case", {
            windowId: "W-MIXED-BURST-ONE-CASE",
            caseId: onlyMatchedCaseId,
            messageIds: [singleCaseBurstPhoto1, singleCaseBurstPhoto2, singleCaseBurstPhoto3],
            reason: "Two plates read in burst (AB12CDE, ZZ99ZZZ) but only AB12CDE matches a Pegasus Case (SYN26001); linking burst.",
          });
          assert.equal(linkSingleCaseBurst.isError, false);

          // 2) Bare "Thanks" between two different Cases: mark NoCaseNeeded.
          const thanksRead = await context.callTool("read_window", { windowId: "W-THANKS-BETWEEN" });
          assert.equal(thanksRead.isError, false);
          const markThanks = await context.callTool("mark_no_case", {
            windowId: "W-THANKS-BETWEEN",
            messageIds: [thanksTarget],
            decision: "NoCaseNeeded",
            reason: "Bare Thanks acknowledgement between two different Cases.",
          });
          assert.equal(markThanks.isError, false);

          // 3) Short reply right after a request about one Case: leave for staff.
          const replyRead = await context.callTool("read_window", { windowId: "W-SHORT-REPLY" });
          assert.equal(replyRead.isError, false);
          const leaveReply = await context.callTool("leave_messages", {
            windowId: "W-SHORT-REPLY",
            messageIds: [replyTarget],
            reason: "Short reply after single-Case request without explicit reference; leave for staff.",
          });
          assert.equal(leaveReply.isError, false);

          // 4) Existing guardrail check: "Thanks" carrying a vehicle registration is still refused by mark_no_case.
          const guardRead = await context.callTool("read_window", { windowId: "W-GUARDRAIL-VRM-THANKS" });
          assert.equal(guardRead.isError, false);
          const refusedMark = await context.callTool("mark_no_case", {
            windowId: "W-GUARDRAIL-VRM-THANKS",
            messageIds: [vehicleThanks],
            decision: "NoCaseNeeded",
            reason: "Attempt to mark vehicle-bearing Thanks.",
          });
          assert.equal(refusedMark.isError, true);
          vehicleMarkRefusal = refusedMark.text;
          const leaveVehicleThanks = await context.callTool("leave_messages", {
            windowId: "W-GUARDRAIL-VRM-THANKS",
            messageIds: [vehicleThanks],
            reason: "Vehicle-bearing message refused for NoCaseNeeded; left for staff.",
          });
          assert.equal(leaveVehicleThanks.isError, false);

          return { completed: true, outcome: "success", turns: 16, costUsd: 0 };
        },
      },
    });

    assert.equal(result.record.error, undefined, `Unexpected replay error: ${result.record.error}`);
    assert.equal(result.record.outcome, "success");
    assert.equal(replayExitCode(result.record), 0);
    assert.equal(twoCaseBurstMatchedCases, 2);
    assert.equal(oneCaseBurstMatchedCases, 1);
    assert.match(vehicleMarkRefusal, /carries a vehicle registration and must not be marked NoCaseNeeded/i);
    assert.equal(
      result.record.toolRefusals.some((r) => r.messageId === vehicleThanks && r.code === "vehicle_bearing_no_case"),
      true,
    );

    // Writes: one link_case for the single-Case mixed burst and one mark_no_case for the bare "Thanks".
    assert.equal(result.record.writes.length, 2);
    assert.equal(result.record.writes[0]?.kind, "link_case");
    assert.equal(result.record.writes[0]?.caseId, caseOne.caseId);
    assert.deepEqual(result.record.writes[0]?.messageIds, [
      singleCaseBurstPhoto1,
      singleCaseBurstPhoto2,
      singleCaseBurstPhoto3,
    ]);
    assert.equal(result.record.writes[1]?.kind, "mark_no_case");
    assert.equal(result.record.writes[1]?.decision, "NoCaseNeeded");
    assert.deepEqual(result.record.writes[1]?.messageIds, [thanksTarget]);
    assert.equal(result.record.scores.staffAdjudicated.targetCount, 9);
    assert.equal(result.record.scores.staffAdjudicated.linkCase.exact, 3);
    assert.equal(result.record.scores.staffAdjudicated.linkCase.predicted, 3);
    assert.equal(result.record.scores.staffAdjudicated.linkCase.wrongCaseCount, 0);
    assert.equal(result.record.scores.staffAdjudicated.markNoCase.exact, 1);
    assert.equal(result.record.scores.staffAdjudicated.abstain.exact, 5);
    assert.deepEqual(result.record.scores.staffAdjudicated.mismatches, []);

    const burstAfter = await result.pegasus.getWindow("W-MIXED-BURST");
    assert.ok(burstAfter);
    for (const msg of burstAfter.messages) {
      assert.equal(msg.triageDisposition, "Undecided");
      assert.deepEqual(msg.linkedCaseIds, []);
    }

    const singleCaseBurstAfter = await result.pegasus.getWindow("W-MIXED-BURST-ONE-CASE");
    assert.ok(singleCaseBurstAfter);
    for (const msg of singleCaseBurstAfter.messages) {
      assert.equal(msg.triageDisposition, "Undecided");
      assert.deepEqual(msg.linkedCaseIds, [caseOne.caseId]);
    }

    const thanksAfterDetail = await result.pegasus.getWindow("W-THANKS-BETWEEN");
    assert.equal(
      thanksAfterDetail?.messages.find((m) => m.messageId === thanksTarget)?.triageDisposition,
      "NoCaseNeeded",
    );

    const replyAfterDetail = await result.pegasus.getWindow("W-SHORT-REPLY");
    const replyMsg = replyAfterDetail?.messages.find((m) => m.messageId === replyTarget);
    assert.equal(replyMsg?.triageDisposition, "Undecided");
    assert.deepEqual(replyMsg?.linkedCaseIds, []);

    const guardrailAfterDetail = await result.pegasus.getWindow("W-GUARDRAIL-VRM-THANKS");
    const guardrailMsg = guardrailAfterDetail?.messages.find((m) => m.messageId === vehicleThanks);
    assert.equal(guardrailMsg?.triageDisposition, "Undecided");
    assert.deepEqual(guardrailMsg?.linkedCaseIds, []);
  });
});
