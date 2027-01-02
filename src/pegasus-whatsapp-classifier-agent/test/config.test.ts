import assert from "node:assert/strict";
import { describe, it } from "node:test";
import {
  assertSameOrigin,
  readTimerConfig,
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

describe("classifier config guardrails", () => {
  function checkEndpoint(url: string) {
    assertSameOrigin(url, url);
  }
  it("binds the timer to its configured origin and dedicated client, with only the shared switch", () => {
    const env = baseEnv({
      PEGASUS_MCP_URL: "https://web.example/mcp",
      PEGASUS_TOKEN_URL: "https://web.example/connect/token",
      WA_CLASSIFIER_CLIENT_ID: "limited",
      WA_CLASSIFIER_CLIENT_SECRET: "separate",
      CLASSIFIER_DRY_RUN: "false",
      WA_CLASSIFIER_DRY_RUN: "true",
    });
    const timer = readTimerConfig(env);
    assert.equal(timer.clientId, "limited");
    assert.equal(timer.clientSecret, "separate");
    assert.equal(timer.batch, 10);
    assert.equal(timer.dryRun, false);
    assert.equal(timer.model, "claude-sonnet-5-5");
    assert.equal(timer.reviewedFile, undefined);
    assert.equal(timer.runLogDir, undefined);
    assert.equal(readTimerConfig({ ...env, CLASSIFIER_DRY_RUN: "true" }).dryRun, true);
    assert.equal(readTimerConfig({ ...env, CLASSIFIER_DRY_RUN: "True" }).dryRun, true);
    assert.equal(readTimerConfig({ ...env, CLASSIFIER_DRY_RUN: "TRUE" }).dryRun, true);
    assert.equal(readTimerConfig({ ...env, CLASSIFIER_DRY_RUN: "False" }).dryRun, false);
    assert.equal(readTimerConfig({ ...env, CLASSIFIER_DRY_RUN: "FALSE" }).dryRun, false);
    assert.throws(() => readTimerConfig({ ...env, CLASSIFIER_DRY_RUN: "yes" }), /CLASSIFIER_DRY_RUN must be true or false/);
    assert.equal(readTimerConfig({ ...env, CLASSIFIER_MODEL: "  claude-opus-4-6  " }).model, "claude-opus-4-6");
    assert.equal(readTimerConfig({ ...env, CLASSIFIER_MODEL: "   " }).model, "claude-sonnet-5-5");
    assert.throws(() => readWhatsAppConfig(env), /forbidden/);
    for (const key of ["WA_CLASSIFIER_CLIENT_ID", "WA_CLASSIFIER_CLIENT_SECRET", "CLASSIFIER_DRY_RUN"]) {
      assert.throws(() => readTimerConfig({ ...env, [key]: undefined }), new RegExp(key));
    }
    assert.throws(() => readTimerConfig({ ...env, WA_CLASSIFIER_CLIENT_ID: env.PEGASUS_CLIENT_ID }), /own Automation/);
    assert.throws(() => readTimerConfig({ ...env, PEGASUS_TOKEN_URL: "https://elsewhere.example/connect/token" }), /provisioned/);
    for (const host of ["http://web.example", "https://web.example:8443", "https://user:pass@web.example"]) {
      assert.throws(() => readTimerConfig({ ...env, PEGASUS_MCP_URL: host + "/mcp", PEGASUS_TOKEN_URL: host + "/connect/token" }));
    }
  });

  it("accepts only the sole authorized hosted test origin and local loopback, rejecting all other hosted origins", () => {
    assert.doesNotThrow(() => checkEndpoint(`${AuthorizedHostedTestOrigin}/mcp`));
    assert.doesNotThrow(() => checkEndpoint(`${AuthorizedHostedTestOrigin}/connect/token`));
    assert.doesNotThrow(() => checkEndpoint("http://localhost:7139/mcp"));
    assert.doesNotThrow(() => checkEndpoint("https://localhost:7139/mcp"));
    assert.doesNotThrow(() => checkEndpoint("http://127.0.0.1:7139/mcp"));
    assert.doesNotThrow(() => checkEndpoint("http://[::1]:7139/mcp"));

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
        () => checkEndpoint(forbidden),
        /forbidden|credentials/i,
        `Expected ${forbidden} to be rejected`,
      );
    }

    // Mismatched origins between MCP and token URL are rejected.
    assert.throws(
      () => assertSameOrigin(`${AuthorizedHostedTestOrigin}/mcp`, "http://localhost:7139/connect/token"),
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
