import assert from "node:assert/strict";
import { describe, it } from "node:test";
import {
  assertSameTestOrigin,
  assertTestEndpointUrl,
  AuthorizedHostedTestOrigin,
  DefaultReviewedFile,
  DefaultRunLogDir,
  readWhatsAppConfig,
} from "../src/config.js";

function baseEnv(overrides: Record<string, string | undefined> = {}): Record<string, string | undefined> {
  return {
    ANTHROPIC_API_KEY: "sk-ant-test",
    PEGASUS_MCP_URL: `${AuthorizedHostedTestOrigin}/mcp`,
    PEGASUS_TOKEN_URL: `${AuthorizedHostedTestOrigin}/connect/token`,
    PEGASUS_CLIENT_ID: "whatsapp-classifier-fixture",
    PEGASUS_CLIENT_SECRET: "secret",
    ...overrides,
  };
}

describe("test-instance-only config guardrails", () => {
  it("accepts only the sole authorized hosted test origin and local loopback, rejecting all other hosted origins", () => {
    assert.doesNotThrow(() => assertTestEndpointUrl(`${AuthorizedHostedTestOrigin}/mcp`, "PEGASUS_MCP_URL"));
    assert.doesNotThrow(() => assertTestEndpointUrl(`${AuthorizedHostedTestOrigin}/connect/token`, "PEGASUS_TOKEN_URL"));
    assert.doesNotThrow(() => assertTestEndpointUrl("http://localhost:7139/mcp", "PEGASUS_MCP_URL"));
    assert.doesNotThrow(() => assertTestEndpointUrl("https://localhost:7139/mcp", "PEGASUS_MCP_URL"));
    assert.doesNotThrow(() => assertTestEndpointUrl("http://127.0.0.1:7139/mcp", "PEGASUS_MCP_URL"));
    assert.doesNotThrow(() => assertTestEndpointUrl("http://[::1]:7139/mcp", "PEGASUS_MCP_URL"));

    for (const forbidden of [
      "https://pegasus.collisionengineers.co.uk/mcp",
      "https://pegasus-prod.azurewebsites.net/mcp",
      "https://pegasus-web.azurewebsites.net/mcp",
      "https://other-host.tail432b53.ts.net/mcp",
      "https://pegasus-test.tailnet.ts.net/mcp",
      "http://cemattypc-1.tail432b53.ts.net/mcp",
      "https://cemattypc-1.tail432b53.ts.net:8443/mcp",
      "https://pegasus.local/mcp",
      "https://pegasus.test/mcp",
      "https://user:pass@cemattypc-1.tail432b53.ts.net/mcp",
      "https://unknown-public-host.example.org/mcp",
    ]) {
      assert.throws(
        () => assertTestEndpointUrl(forbidden, "PEGASUS_MCP_URL"),
        /forbidden|credentials/i,
        `Expected ${forbidden} to be rejected`,
      );
    }

    // Mismatched origins between MCP and token URL are rejected.
    assert.throws(
      () => assertSameTestOrigin(`${AuthorizedHostedTestOrigin}/mcp`, "http://localhost:7139/connect/token"),
      /same authorized test origin/i,
    );
  });

  it("defaults to dryRun=true with durable runLogDir and reviewedFile paths and requires explicit double opt-in for test writes", () => {
    const def = readWhatsAppConfig(baseEnv());
    assert.equal(def.dryRun, true);
    assert.equal(def.batch, 10);
    assert.equal(def.reviewedFile, DefaultReviewedFile);
    assert.equal(def.runLogDir, DefaultRunLogDir);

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
