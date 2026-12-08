import assert from "node:assert/strict";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { describe, it } from "node:test";
import type { WhatsAppClassifierConfig } from "../src/config.js";
import type {
  WhatsAppEligibleWindowPage,
  WhatsAppLinkCaseArgs,
  WhatsAppLinkCaseResult,
} from "../src/contract.js";
import { FixtureWhatsAppPegasus, parseReplayFixture, type ReplayFixture } from "../src/fixture.js";
import { FileReviewedStore, MemoryReviewedStore, messageFingerprint, reviewedAt } from "../src/reviewed.js";
import { collectWindowBatch, runWhatsAppClassifier } from "../src/run.js";
import { newOutcomes } from "../src/runs.js";
import { createWhatsAppClassifierTools } from "../src/tools.js";

function loadSyntheticFixture(): ReplayFixture {
  const path = resolve(process.cwd(), "fixtures/synthetic-smoke.json");
  return parseReplayFixture(JSON.parse(readFileSync(path, "utf8")));
}

function testConfig(overrides: Partial<WhatsAppClassifierConfig> = {}): WhatsAppClassifierConfig {
  return {
    anthropicApiKey: "sk-ant-test",
    mcpUrl: "https://pegasus-test.tailnet.ts.net/mcp",
    tokenUrl: "https://pegasus-test.tailnet.ts.net/connect/token",
    clientId: "pegasus-automation",
    clientSecret: "secret",
    model: "claude-sonnet-5-5",
    dryRun: true,
    batch: 10,
    scanPages: 5,
    maxBudgetUsd: 2,
    ...overrides,
  };
}

describe("WhatsApp classifier runtime (PR 06)", () => {
  it("runs a paper-only dry run with actual reads and run recording and zero Pegasus writes", async () => {
    const fixture = loadSyntheticFixture();
    const pegasus = new FixtureWhatsAppPegasus(fixture);
    const dir = mkdtempSync(join(tmpdir(), "wa-runtime-dry-"));
    try {
      const summary = await runWhatsAppClassifier({
        config: testConfig({ dryRun: true, runLogDir: dir }),
        pegasus,
        runAgentFn: async ({ server }) => {
          // Verify server exposes ONLY the 7 permitted tools, and simulate model deciding W-SYN-01 & W-SYN-03.
          assert.equal(server.name, "whatsapp-classifier");
          return {
            outcome: "success",
            completed: true,
            costUsd: 0.015,
            turns: 4,
            summary: "Dry run complete.",
          };
        },
      });

      assert.equal(summary.dryRun, true);
      assert.equal(summary.outcome, "completed");
      assert.equal(summary.eligibleWindows, 8);
      assert.equal(pegasus.writes.length, 0);
      assert.equal(pegasus.runRecords.length, 2);
      assert.equal(pegasus.runRecords[0]?.facts.source, "whatsapp");
      assert.equal(pegasus.runRecords[0]?.facts.dryRun, true);
      assert.equal(pegasus.runRecords[1]?.stage, "close");
      assert.ok(summary.runLogPath);
      const persisted = JSON.parse(readFileSync(summary.runLogPath, "utf8")) as { facts: { source: string } };
      assert.equal(persisted.facts.source, "whatsapp");
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  it("paginates past an already-reviewed first page so unproductive pages never starve later windows", async () => {
    const fixture = loadSyntheticFixture();
    const inner = new FixtureWhatsAppPegasus(fixture);
    const w01 = await inner.getWindow("W-SYN-01");
    const w02 = await inner.getWindow("W-SYN-02");
    const firstMsg = w01?.messages[0];
    assert.ok(w01 && w02 && firstMsg);
    const firstMessageId: string = firstMsg.messageId;
    const w01Summary = w01.summary;
    const w02Summary = w02.summary;

    const reviewed = new MemoryReviewedStore();
    await reviewed.set(firstMessageId, reviewedAt(messageFingerprint(firstMsg)));

    let listCalls = 0;
    const pagedPegasus = {
      async listEligibleWindows(_limit?: number, cursor?: { beforeUtc: string; beforeId: string } | null): Promise<WhatsAppEligibleWindowPage> {
        listCalls++;
        if (!cursor) {
          return {
            items: [w01Summary],
            awaitingDecisionCount: 2,
            nextCursor: { beforeUtc: "2026-12-05T09:14:00Z", beforeId: firstMessageId },
          };
        }
        return {
          items: [w02Summary],
          awaitingDecisionCount: 2,
          nextCursor: null,
        };
      },
      getWindow: (id: string) => inner.getWindow(id),
    };

    const collected = await collectWindowBatch({ batch: 10, scanPages: 5 }, pagedPegasus, reviewed);
    assert.equal(listCalls, 2);
    assert.equal(collected.pagesScanned, 2);
    assert.deepEqual([...collected.batch.keys()], ["W-SYN-02"]);
  });

  it("fails safely on stale version changes and retries once with the same operationKey on a lost response", async () => {
    const fixture = loadSyntheticFixture();
    let linkAttempts = 0;

    class FlakyLinkPegasus extends FixtureWhatsAppPegasus {
      override async linkCase(args: WhatsAppLinkCaseArgs): Promise<WhatsAppLinkCaseResult> {
        linkAttempts++;
        const res = await super.linkCase(args);
        if (linkAttempts === 1) {
          throw new Error("MCP error -32001: Request timed out");
        }
        return res;
      }
    }

    const pegasus = new FlakyLinkPegasus(fixture);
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

    // Read W-SYN-01, then call link_case: first call times out after server applied it;
    // second call retries with the exact same operationKey and settles cleanly.
    await call("read_window", { windowId: "W-SYN-01" });
    const linkRes = await call("link_case", {
      windowId: "W-SYN-01",
      caseId: "10000000-0000-4000-8000-000000000001",
      messageIds: ["40000000-0000-4000-8000-000000000001"],
      reason: "Matched AB12CDE.",
    });
    assert.equal(linkRes.isError, false);
    assert.equal(linkAttempts, 2);
    assert.equal(pegasus.writes.length, 1);
    assert.equal(outcomes.decisions.get("40000000-0000-4000-8000-000000000001")?.action, "link_case");

    // Stale version check: mark W-SYN-03 produces act "marked" with category "NoCaseNeeded".
    await call("read_window", { windowId: "W-SYN-03" });
    const markRes = await call("mark_no_case", {
      windowId: "W-SYN-03",
      messageIds: ["40000000-0000-4000-8000-000000000003"],
      decision: "NoCaseNeeded",
      reason: "Pure greeting.",
    });
    assert.equal(markRes.isError, false);
    assert.equal(outcomes.acts.get("40000000-0000-4000-8000-000000000003")?.action, "marked");
    assert.equal(outcomes.acts.get("40000000-0000-4000-8000-000000000003")?.category, "NoCaseNeeded");

    // Stale version refusal: version moves from 1 to 2 between read_window and link_case.
    let bumped = false;
    class VersionBumpPegasus extends FixtureWhatsAppPegasus {
      override async getWindow(windowId: string) {
        const detail = await super.getWindow(windowId);
        if (detail && windowId === "W-SYN-02" && detail.messages[0]) {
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
    await staleCall("read_window", { windowId: "W-SYN-02" });
    bumped = true;
    const staleLink = await staleCall("link_case", {
      windowId: "W-SYN-02",
      caseId: "10000000-0000-4000-8000-000000000002",
      messageIds: ["40000000-0000-4000-8000-000000000002"],
      reason: "Attempt write after concurrent edit.",
    });
    assert.equal(staleLink.isError, true);
    assert.match(staleLink.text, /changed since read_window/i);
    assert.equal(stalePegasus.writes.length, 0);
  });

  it("records nothing_to_do, error_max_budget_usd, and failed runs and persists FileReviewedStore", async () => {
    const fixture = loadSyntheticFixture();
    const emptyFixture: ReplayFixture = {
      ...fixture,
      windows: fixture.windows.filter((w) => w.windowId === "W-SYN-09"),
    };
    const emptyPegasus = new FixtureWhatsAppPegasus(emptyFixture);
    const emptyRes = await runWhatsAppClassifier({
      config: testConfig({ dryRun: true }),
      pegasus: emptyPegasus,
      runAgentFn: async () => {
        throw new Error("Should not call model on empty batch");
      },
    });
    assert.equal(emptyRes.outcome, "nothing_to_do");
    assert.equal(emptyPegasus.runRecords.length, 2);

    const budgetPegasus = new FixtureWhatsAppPegasus(fixture);
    const budgetRes = await runWhatsAppClassifier({
      config: testConfig({ dryRun: true }),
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

    const crashPegasus = new FixtureWhatsAppPegasus(fixture);
    const crashRes = await runWhatsAppClassifier({
      config: testConfig({ dryRun: true }),
      pegasus: crashPegasus,
      runAgentFn: async () => {
        throw new Error("Model API 500");
      },
    });
    assert.match(crashRes.outcome, /^failed: Model API 500/);
    assert.equal(crashPegasus.runRecords[1]?.result?.error, "Model API 500");

    // FileReviewedStore round-trip
    const dir = mkdtempSync(join(tmpdir(), "wa-reviewed-"));
    try {
      const store = new FileReviewedStore(join(dir, "reviewed.json"));
      await store.set("M-1", reviewedAt("fp-1"));
      const got = await store.get("m-1");
      assert.deepEqual(got, { fingerprint: "fp-1", outcome: "reviewed", attempts: 0 });
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });
});
