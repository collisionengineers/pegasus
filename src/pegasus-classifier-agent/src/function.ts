// The only entry point for a sweep is this Functions timer; it never overlaps itself.
import { app } from "@azure/functions";
import { runClassifier } from "./run.js";
import { BlobSweepMarker, handleTick } from "./sweep-request.js";

app.timer("classify", {
  schedule: "0 * * * * *",
  handler: async (_timer, context) => {
    const log = (message: string, properties?: Record<string, unknown>) => context.log(message, properties ?? {});
    const interval = Number(process.env.CLASSIFIER_SWEEP_INTERVAL_MINUTES ?? "15");
    if (!Number.isInteger(interval) || interval < 1 || 60 % interval !== 0) throw new Error("invalid CLASSIFIER_SWEEP_INTERVAL_MINUTES");
    const marker = new BlobSweepMarker(process.env.CLASSIFIER_STORAGE_ACCOUNT ?? "");
    await handleTick(new Date(), interval, marker, async () => {
      const summary = await runClassifier(log);
      context.log("run complete", summary);
    }, (message, properties) => context.error(message, properties ?? {}));
  },
});
