import assert from "node:assert/strict";
import { it } from "node:test";
import { PegasusMail, PegasusUnavailableError } from "../src/pegasus.js";
import type { ClassifierConfig } from "../src/config.js";

const config: ClassifierConfig = {
  anthropicApiKey: "test", mcpUrl: "https://example.test/mcp", tokenUrl: "https://example.test/token",
  clientId: "client", clientSecret: "secret", model: "test", dryRun: true,
  batch: 1, scanPages: 1, maxBudgetUsd: 1, storageAccount: undefined,
};

it("uses the mail scope, refreshes a short token and caches a fresh one", async () => {
  const previous = globalThis.fetch;
  let calls = 0;
  globalThis.fetch = async (_input, init) => {
    calls++;
    assert.equal((init?.body as URLSearchParams).get("scope"), "automation.mail automation.intake automation.cases");
    return new Response(JSON.stringify({ access_token: `token-${calls}`, expires_in: calls === 1 ? 30 : 600 }), { status: 200 });
  };
  try {
    const client = new PegasusMail(config) as unknown as { accessToken(): Promise<string> };
    assert.equal(await client.accessToken(), "token-1");
    assert.equal(await client.accessToken(), "token-2");
    assert.equal(await client.accessToken(), "token-2");
    assert.equal(calls, 2);
  } finally {
    globalThis.fetch = previous;
  }
});

it("keeps 403 and 503 as unavailable and other failures as ordinary errors", async () => {
  const previous = globalThis.fetch;
  try {
    for (const status of [403, 503, 500]) {
      globalThis.fetch = async () => new Response(null, { status });
      const client = new PegasusMail(config) as unknown as { accessToken(): Promise<string> };
      await assert.rejects(() => client.accessToken(), error => {
        assert.ok(error instanceof Error);
        assert.equal(error instanceof PegasusUnavailableError, status !== 500);
        return true;
      });
    }
  } finally {
    globalThis.fetch = previous;
  }
});
