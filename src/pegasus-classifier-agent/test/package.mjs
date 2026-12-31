// Exercise the extracted Linux package in isolation from the source checkout.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import Module from "node:module";
import { join } from "node:path";
import { pathToFileURL } from "node:url";

// The Functions worker supplies this module; standing in for it here shows what
// the packaged entry point registers.
const registered = [];
const functionsCore = {
  setProgrammingModel() {}, log() {}, registerHook() {},
  registerFunction({ name, bindings }) {
    registered.push([name, Object.values(bindings).find(({ direction }) => direction === "in")?.type]);
  },
};
const loadModule = Module._load;
Module._load = function (request, ...rest) {
  return request === "@azure/functions-core" ? functionsCore : loadModule.call(this, request, ...rest);
};

const load = path => import(pathToFileURL(join(process.argv[2], path)));
const manifest = JSON.parse(readFileSync(join(process.argv[2], "package.json"), "utf8"));
const { runWhatsAppTick } = await load(manifest.main);
assert.deepEqual(registered.sort(), [["classify", "timerTrigger"], ["classifyWhatsApp", "timerTrigger"], ["version", "httpTrigger"]]);
assert.equal((await load("dist/runs.js")).agentVersion(), "1.0.0");
assert.equal((await load("whatsapp/dist/runs.js")).agentVersion(), "1.0.0");

const { TableReviewedStore } = await load("dist/reviewed.js");
const rows = new Map();
const table = {
  async upsertEntity(row) { rows.set(row.partitionKey + "/" + row.rowKey, row); },
  async getEntity(partition, key) {
    const row = rows.get(partition + "/" + key);
    if (!row) throw Object.assign(new Error("missing"), { statusCode: 404 });
    return row;
  },
};
const first = new TableReviewedStore(table, "whatsapp");
const cursor = { beforeId: "anchor", beforeUtc: "2026-12-31T12:00:00Z" };
const record = { fingerprint: "one", attempts: 1, outcome: "retrying" };
assert.equal(await first.getCursor(), null);
await first.set("message", record);
await first.setCursor(cursor);
const next = new TableReviewedStore(table, "whatsapp");
assert.deepEqual(await next.get("message"), record);
assert.deepEqual(await next.getCursor(), cursor);
assert.equal(await new TableReviewedStore(table).get("message"), undefined);
await next.setCursor(null);
assert.equal(await first.getCursor(), null);

Object.assign(process.env, {
  CLASSIFIER_STORAGE_ACCOUNT: "fixture", CLASSIFIER_DRY_RUN: "true",
  PEGASUS_MCP_URL: "https://web.example/mcp", PEGASUS_TOKEN_URL: "https://web.example/connect/token",
  WA_CLASSIFIER_CLIENT_ID: "limited", WA_CLASSIFIER_CLIENT_SECRET: "dedicated", ANTHROPIC_API_KEY: "fixture",
});
const warnings = [];
const context = { log() {}, warn(message, props) { warnings.push([message, props.source]); } };
await assert.rejects(runWhatsAppTick(context, async ({ config, log, reviewed }) => {
  assert.equal(config.clientId, "limited");
  assert.equal(config.dryRun, true);
  assert.equal(reviewed, undefined);
  log("run record failed", { stage: "open" });
  return { runId: "fixture", outcome: "pegasus unavailable" };
}), /WhatsApp classifier run fixture: pegasus unavailable/);
assert.deepEqual(warnings, [["run record failed", "whatsapp"]]);
