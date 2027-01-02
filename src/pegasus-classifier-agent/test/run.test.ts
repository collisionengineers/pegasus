import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { fingerprint, isCandidate, isEligible } from "../src/eligibility.js";
import type { MailDetail, MailPage, MailSummary } from "../src/pegasus.js";
import { MemoryReviewedStore } from "../src/reviewed.js";
import {
  checkHidden,
  collectBatch,
  CollectionTimeLimitMs,
  HiddenTicksToFail,
  MaxFailedAttempts,
  MinimumModelTimeMs,
  recordOutcomes,
  runAgent,
  RunTimeLimitMs,
  sweep,
  TurnsPerEmail,
  turnBudget,
} from "../src/run.js";
import type { ClassifierConfig } from "../src/config.js";
import { FixturePegasus } from "../src/fixture-pegasus.js";
import { createClassifierServer, newOutcomes } from "../src/tools.js";
import { candidate, harness, mail } from "./support.js";

const quiet = () => {};

describe("eligibility", () => {
  it("lists a classified message whose caseId Pegasus left out as having no Case (#1890)", () => {
    const summary = { ...mail({ outcome: "Classified", category: "triage-request" }).summary } as Partial<MailSummary>;
    delete summary.caseId;
    assert.ok(isCandidate(summary as MailSummary));
  });

  it("does not list a classified message with a Case", () => {
    assert.ok(!isCandidate(mail({ outcome: "Classified", category: "correspondence", caseId: "c0ffee00-0000-4000-8000-000000000001" }).summary));
  });

  it("leaves mail decided by staff, an Automation caller or a Principal", () => {
    assert.ok(isEligible(mail()));
    for (const actor of ["staff:alex", "automation:pegasus-automation", "principal:qdos"]) {
      assert.ok(!isEligible(mail({ actor })), actor);
    }
  });

  it("passes over a row the pipeline did not decide without reading it", async () => {
    assert.ok(isCandidate(mail().summary));
    const decided = ["staff:alex", "automation:pegasus-automation", "principal:qdos"].map((actor) => mail({ actor }));
    for (const detail of decided) {
      assert.ok(!isCandidate(detail.summary), detail.classification!.currentActor);
    }
    const undecided = { ...mail().summary, classification: null, classificationActor: null };
    assert.ok(!isCandidate(undecided));

    let reads = 0;
    const collected = await collectBatch(
      { scanPages: 1, batch: 20 },
      {
        list: async (): Promise<MailPage> => ({ items: decided.map((detail) => detail.summary), continuation: null, awaitingDecisionCount: 0 }),
        get: async () => { reads++; return mail(); },
        linkDestinations: async () => [],
      },
      new MemoryReviewedStore());
    assert.equal(reads, 0);
    assert.equal(collected.candidatesListed, 0);
  });
});

describe("the turn budget (#1918)", () => {
  it("is stated once: nine calls per e-mail beside the list and the summary", () => {
    assert.equal(TurnsPerEmail, 9);
    assert.equal(turnBudget(1), 14);
    assert.equal(turnBudget(20), 185);
  });
});

describe("recordOutcomes (#1915)", () => {
  it("counts a completed run's missing verdict as one attempt and closes the message after the cap", async () => {
    const detail = mail();
    const store = new MemoryReviewedStore();
    for (let run = 1; run <= MaxFailedAttempts; run++) {
      const { batch, outcomes, pegasus } = harness([candidate(detail)]);
      await recordOutcomes(batch, outcomes, true, store, pegasus, quiet);
      const record = await store.get(detail.summary.id);
      assert.equal(record?.attempts, run);
      assert.equal(record?.outcome, run < MaxFailedAttempts ? "retrying" : "failed");
    }
  });

  it("writes nothing for a message left while the lookups were unavailable", async () => {
    const detail = mail();
    const store = new MemoryReviewedStore();
    const run = harness([candidate(detail)]);
    await run.call("search_mailboxes", { messageId: detail.summary.id, query: "QDOS26001" });
    await run.call("search_old_system_folders", { messageId: detail.summary.id, query: "QDOS26001" });
    await run.call("leave_email", { messageId: detail.summary.id, reason: "Neither lookup could be read." });
    await recordOutcomes(run.batch, run.outcomes, true, store, run.pegasus, quiet);
    assert.equal(await store.get(detail.summary.id), undefined);
  });

  it("marks reviewed a message whose later write in the same run succeeded", async () => {
    const detail = mail();
    const store = new MemoryReviewedStore();
    const run = harness([candidate(detail)]);
    run.outcomes.failed.set(detail.summary.id, "an earlier refusal");
    await run.call("classify_email", { messageId: detail.summary.id, category: "pre-pegasus-case", reason: "The sender chases an old-system job." });
    assert.equal(run.outcomes.failed.size, 0);
    await recordOutcomes(run.batch, run.outcomes, true, store, run.pegasus, quiet);
    assert.equal((await store.get(detail.summary.id))?.outcome, "reviewed");
  });

  it("stores reviewed at what the list row reads after the run's own write", async () => {
    const detail = mail();
    const store = new MemoryReviewedStore();
    const run = harness([candidate(detail)]);
    await run.call("classify_email", { messageId: detail.summary.id, category: "pre-pegasus-case", reason: "The sender chases an old-system job." });
    await recordOutcomes(run.batch, run.outcomes, true, store, run.pegasus, quiet);
    const after = fingerprint((await run.pegasus.get(detail.summary.id)).summary);
    assert.notEqual(after, fingerprint(detail.summary));
    assert.equal((await store.get(detail.summary.id))?.fingerprint, after);
  });

  it("marks a deliberately left message reviewed after one run", async () => {
    const detail = mail({ outcome: "Classified", category: "triage-request" });
    const store = new MemoryReviewedStore();
    const run = harness([candidate(detail)]);
    await run.call("leave_email", { messageId: detail.summary.id, reason: "No registration." });
    await recordOutcomes(run.batch, run.outcomes, true, store, run.pegasus, quiet);
    assert.deepEqual(await store.get(detail.summary.id), { fingerprint: fingerprint(detail.summary), outcome: "reviewed", attempts: 0 });
  });

  it("writes nothing for messages a cut-short run did not reach", async () => {
    const detail = mail();
    const store = new MemoryReviewedStore();
    const { batch, outcomes, pegasus } = harness([candidate(detail)]);
    await recordOutcomes(batch, outcomes, false, store, pegasus, quiet);
    assert.equal(await store.get(detail.summary.id), undefined);
  });
});

describe("the hidden-list warning (#1892)", () => {
  function listing(items: MailSummary[], awaitingDecisionCount: number) {
    const details = new Map(items.map((summary) => [summary.id, mail()]));
    return {
      list: async (): Promise<MailPage> => ({ items, continuation: null, awaitingDecisionCount }),
      get: async (id: string) => details.get(id)!,
      linkDestinations: async () => [],
    };
  }
  const config = { scanPages: 1, batch: 20 };

  it("warns each run the list shows no candidate while Pegasus counts mail awaiting a decision, and resets once one shows", async () => {
    const store = new MemoryReviewedStore();
    const logs: string[] = [];
    const hidden = listing([mail({ outcome: "Classified", category: "correspondence", caseId: "c0ffee00-0000-4000-8000-000000000001" }).summary], 3);
    let ticks = 0;
    for (let run = 1; run <= HiddenTicksToFail; run++) {
      const result = await checkHidden(await collectBatch(config, hidden, store), store, (message) => logs.push(message));
      assert.ok(result.hidden);
      ticks = result.ticks;
    }
    assert.equal(ticks, HiddenTicksToFail);
    assert.equal(logs.filter((message) => message === "warning: candidates hidden").length, HiddenTicksToFail);

    const shown = listing([mail().summary], 3);
    const result = await checkHidden(await collectBatch(config, shown, store), store, quiet);
    assert.deepEqual(result, { hidden: false, ticks: 0 });
    assert.equal(await store.hiddenTicks(), 0);
  });

  it("is quiet when Pegasus counts nothing awaiting a decision", async () => {
    const store = new MemoryReviewedStore();
    const result = await checkHidden(await collectBatch(config, listing([], 0), store), store, quiet);
    assert.deepEqual(result, { hidden: false, ticks: 0 });
  });

  it("does not warn for candidates the store already closed", async () => {
    const store = new MemoryReviewedStore();
    const closed = mail({ outcome: "Classified", category: "triage-request" });
    await store.set(closed.summary.id, { fingerprint: fingerprint(closed.summary), outcome: "reviewed", attempts: 0 });
    const collected = await collectBatch(config, listing([closed.summary], 1), store);
    assert.equal(collected.batch.size, 0);
    assert.equal(collected.candidatesListed, 1);
    assert.equal((await checkHidden(collected, store, quiet)).hidden, false);
  });
});

describe("sweep reading time limit", () => {
  const baseConfig: ClassifierConfig = {
    anthropicApiKey: "test-key",
    mcpUrl: "https://web.example/mcp",
    tokenUrl: "https://web.example/connect/token",
    clientId: "pegasus-automation",
    clientSecret: "secret",
    model: "claude-sonnet-5-5",
    dryRun: true,
    batch: 20,
    scanPages: 10,
    maxBudgetUsd: 2,
    storageAccount: undefined,
  };

  class SlowSweepPegasus extends FixturePegasus {
    elapsedMs = 0;
    listCalls = 0;
    getCalls = 0;

    constructor(
      private readonly detailsList: MailDetail[],
      private readonly cost: { listMs?: number; getMs?: number },
      private readonly pageSize = 100,
    ) {
      super({ candidates: detailsList.map((detail) => candidate(detail)) });
    }

    readonly now = () => this.elapsedMs;

    async list(continuation: string | null): Promise<MailPage> {
      this.listCalls++;
      this.elapsedMs += this.cost.listMs ?? 0;
      const start = continuation ? Number(continuation) : 0;
      const slice = this.detailsList.slice(start, start + this.pageSize);
      const next = start + slice.length < this.detailsList.length ? String(start + slice.length) : null;
      return { items: slice.map((item) => item.summary), continuation: next, awaitingDecisionCount: this.detailsList.length };
    }

    override async get(messageId: string): Promise<MailDetail> {
      this.getCalls++;
      this.elapsedMs += this.cost.getMs ?? 0;
      return await super.get(messageId);
    }
  }

  it("stops collecting after six minutes and hands the remaining time to the model", async () => {
    const details = Array.from({ length: 8 }, () => mail());
    const sim = new SlowSweepPegasus(details, { getMs: 70_000 });
    const closed: unknown[] = [];
    let observedBatchSize = 0;
    let observedTimeLimitMs: number | undefined;
    const summary = await sweep(
      baseConfig,
      sim,
      new MemoryReviewedStore(),
      { close: async (ending) => { closed.push(ending); } },
      quiet,
      0,
      {
        now: sim.now,
        runAgentFn: async (_cfg, _server, batchSize, _log, timeLimitMs) => {
          observedBatchSize = batchSize;
          observedTimeLimitMs = timeLimitMs;
          return { outcome: "success", completed: true, costUsd: 0.01, turns: 1, summary: "Done." };
        },
      },
    );
    // Six e-mails at 70s each cross CollectionTimeLimitMs (360s); the 7th is not read.
    assert.equal(sim.getCalls, 6);
    assert.equal(observedBatchSize, 6);
    assert.equal(observedTimeLimitMs, RunTimeLimitMs - 6 * 70_000);
    assert.ok(observedTimeLimitMs! >= MinimumModelTimeMs);
    assert.equal(summary.eligible, 6);
    assert.equal(closed.length, 1);
  });

  it("fails without calling the model when under a minute or non-positive time remains", async () => {
    for (const getMs of [RunTimeLimitMs - MinimumModelTimeMs + 1_000, RunTimeLimitMs, RunTimeLimitMs + 30_000]) {
      const details = [mail(), mail()];
      const sim = new SlowSweepPegasus(details, { getMs });
      let modelCalled = false;
      await assert.rejects(
        () => sweep(
          baseConfig,
          sim,
          new MemoryReviewedStore(),
          { close: async () => {} },
          quiet,
          0,
          {
            now: sim.now,
            runAgentFn: async () => {
              modelCalled = true;
              return { outcome: "success", completed: true, costUsd: 0, turns: 0, summary: undefined };
            },
          },
        ),
        /ran out of time before the model was called/i,
      );
      assert.equal(modelCalled, false);
      assert.equal(sim.getCalls, 1);
    }

    const detail = mail();
    const run = harness([candidate(detail)]);
    const server = createClassifierServer({ pegasus: run.pegasus, batch: run.batch, outcomes: newOutcomes(), dryRun: true, log: quiet });
    await assert.rejects(() => runAgent(baseConfig, server, 1, quiet, 0), /ran out of time/i);
    await assert.rejects(() => runAgent(baseConfig, server, 1, quiet, -5_000), /ran out of time/i);
  });

  it("fails without incrementing hiddenTicks when collecting runs out of time before finding an eligible e-mail", async () => {
    const details = Array.from({ length: 6 }, () => mail());
    const store = new MemoryReviewedStore();
    for (const detail of details) {
      await store.set(detail.summary.id, { fingerprint: fingerprint(detail.summary), outcome: "reviewed", attempts: 0 });
    }
    const sim = new SlowSweepPegasus(details, { listMs: CollectionTimeLimitMs / 2 + 10_000 }, 3);
    let modelCalled = false;
    await assert.rejects(
      () => sweep(
        baseConfig,
        sim,
        store,
        { close: async () => {} },
        quiet,
        0,
        {
          now: sim.now,
          runAgentFn: async () => {
            modelCalled = true;
            return { outcome: "success", completed: true, costUsd: 0, turns: 0, summary: undefined };
          },
        },
      ),
      /ran out of time before it reached an eligible e-mail/i,
    );
    assert.equal(modelCalled, false);
    assert.equal(sim.listCalls, 2);
    assert.equal(sim.getCalls, 0);
    assert.equal(await store.hiddenTicks(), 0);
  });
});
