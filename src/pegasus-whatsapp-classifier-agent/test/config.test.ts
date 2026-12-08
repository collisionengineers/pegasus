import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { assertTestEndpointUrl, readWhatsAppConfig } from "../src/config.js";

function baseEnv(overrides: Record<string, string | undefined> = {}): Record<string, string | undefined> {
  return {
    ANTHROPIC_API_KEY: "sk-ant-test",
    PEGASUS_MCP_URL: "https://pegasus-test.tailnet.ts.net/mcp",
    PEGASUS_TOKEN_URL: "https://pegasus-test.tailnet.ts.net/connect/token",
    PEGASUS_CLIENT_ID: "pegasus-automation",
    PEGASUS_CLIENT_SECRET: "secret",
    ...overrides,
  };
}

describe("test-instance-only config guardrails", () => {
  it("accepts Tailscale, localhost, and *.test endpoints and rejects production or Azure URLs", () => {
    assert.doesNotThrow(() => assertTestEndpointUrl("https://pegasus-test.tailnet.ts.net/mcp", "PEGASUS_MCP_URL"));
    assert.doesNotThrow(() => assertTestEndpointUrl("http://localhost:5000/mcp", "PEGASUS_MCP_URL"));
    assert.doesNotThrow(() => assertTestEndpointUrl("http://127.0.0.1:5000/mcp", "PEGASUS_MCP_URL"));
    assert.doesNotThrow(() => assertTestEndpointUrl("https://pegasus.test/mcp", "PEGASUS_MCP_URL"));

    for (const forbidden of [
      "https://pegasus.collisionengineers.co.uk/mcp",
      "https://pegasus-prod.azurewebsites.net/mcp",
      "https://pegasus-web.azurewebsites.net/mcp",
      "https://prod.pegasus.internal/mcp",
      "https://unknown-public-host.example.org/mcp",
    ]) {
      assert.throws(() => assertTestEndpointUrl(forbidden, "PEGASUS_MCP_URL"), /forbidden|not a recognised test-instance host/i);
    }

    // Even setting WA_CLASSIFIER_ALLOWED_TEST_HOST cannot bypass the production domain block.
    assert.throws(
      () => assertTestEndpointUrl(
        "https://pegasus.collisionengineers.co.uk/mcp",
        "PEGASUS_MCP_URL",
        "pegasus.collisionengineers.co.uk",
      ),
      /forbidden production/i,
    );
  });

  it("defaults to dryRun=true and requires explicit double opt-in for test writes", () => {
    const def = readWhatsAppConfig(baseEnv());
    assert.equal(def.dryRun, true);
    assert.equal(def.batch, 10);

    // Dry run false without explicit opt-in is refused.
    assert.throws(
      () => readWhatsAppConfig(baseEnv({ WA_CLASSIFIER_DRY_RUN: "false" })),
      /WA_CLASSIFIER_ENABLE_TEST_WRITES=true/,
    );

    const writesEnabled = readWhatsAppConfig(
      baseEnv({
        WA_CLASSIFIER_DRY_RUN: "false",
        WA_CLASSIFIER_ENABLE_TEST_WRITES: "true",
        WA_CLASSIFIER_BATCH: "5",
      }),
    );
    assert.equal(writesEnabled.dryRun, false);
    assert.equal(writesEnabled.batch, 5);
  });
});
