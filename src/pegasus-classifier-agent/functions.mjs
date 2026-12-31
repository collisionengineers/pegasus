// The release stages both TypeScript builds beside this Functions entry point.
import { app } from "@azure/functions";
import "./dist/function.js";
import { TableReviewedStore } from "./dist/reviewed.js";
import { TableRunStore } from "./dist/runs.js";
import { readTimerConfig } from "./whatsapp/dist/config.js";
import { runWhatsAppClassifier } from "./whatsapp/dist/run.js";
import { exitCodeForOutcome } from "./whatsapp/dist/runs.js";

app.timer("classifyWhatsApp", {
  schedule: "%WA_CLASSIFIER_TICK_CRON%",
  handler: (_timer, context) => runWhatsAppTick(context),
});

export async function runWhatsAppTick(context, sweep = runWhatsAppClassifier) {
  const account = process.env.CLASSIFIER_STORAGE_ACCOUNT;
  if (!account) throw new Error("CLASSIFIER_STORAGE_ACCOUNT is not set.");
  const config = readTimerConfig(process.env);
  const store = TableRunStore.inAccount(account);
  const summary = await sweep({
    config,
    reviewed: config.dryRun ? undefined : new TableReviewedStore(account, "whatsapp"),
    mirror: async ({ runId, facts, result }, startedAt, finishedAt) => {
      const run = { runId, facts, startedAt };
      if (result) await store.close(run, finishedAt, result, new Map());
      else await store.open(run);
    },
    log: (message, properties) => {
      if (message === "run record failed") context.warn(message, { source: "whatsapp", ...properties });
      else context.log(message, { source: "whatsapp", ...properties });
    },
  });
  context.log("run complete", { source: "whatsapp", ...summary });
  if (exitCodeForOutcome(summary.outcome) !== 0) {
    throw new Error(`WhatsApp classifier run ${summary.runId}: ${summary.outcome}`);
  }
}
