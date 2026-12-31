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

it("waits out a rate refusal of the token request and of a tool call, and sends the same request again", async () => {
  const previous = globalThis.fetch;
  const waited: number[] = [];
  const sent: string[] = [];
  const refusals = new Map([["https://example.test/token", 1], ["https://example.test/mcp", 2]]);
  globalThis.fetch = async (input, init) => {
    const url = String(input);
    sent.push(url);
    const left = refusals.get(url) ?? 0;
    refusals.set(url, left - 1);
    if (left > 0) {
      return new Response("refused", { status: 429, headers: { "Retry-After": "7" } });
    }
    if (url.endsWith("/token")) {
      return new Response(JSON.stringify({ access_token: "token", expires_in: 600 }), { status: 200 });
    }
    assert.equal(init?.body, "{}");
    assert.equal(new Headers(init?.headers).get("Authorization"), "Bearer token");
    return new Response("{}", { status: 200 });
  };
  try {
    const client = new PegasusMail(config, async (milliseconds) => {
      waited.push(milliseconds);
    }) as unknown as { send(url: string, init: RequestInit): Promise<Response> };
    const response = await client.send("https://example.test/mcp", { method: "POST", body: "{}" });
    assert.equal(response.status, 200);
    assert.deepEqual(waited, [7000, 7000, 7000]);
    assert.deepEqual(sent.map((url) => url.split("/").at(-1)), ["token", "token", "mcp", "mcp", "mcp"]);
  } finally {
    globalThis.fetch = previous;
  }
});

it("gives a tool call time for every wait a rate refusal may ask for", async () => {
  const timeouts: (number | undefined)[] = [];
  const client = new PegasusMail(config);
  (client as unknown as { client: unknown }).client = {
    callTool: async (_call: unknown, _schema: unknown, options?: { timeout?: number }) => {
      timeouts.push(options?.timeout);
      return { structuredContent: { items: [] } };
    },
  };
  await client.list(null);
  assert.deepEqual(timeouts, [240_000]);
});
