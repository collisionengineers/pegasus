// The only entry point for a sweep is this Functions timer; it never overlaps itself.
// The one HTTP function answers the running build and nothing else.
import { app } from "@azure/functions";
import { answerBuildVersion } from "./build-version.js";
import { runClassifier } from "./run.js";
import { BlobSweepMarker, handleTick } from "./sweep-request.js";

const marker = new BlobSweepMarker(process.env.CLASSIFIER_STORAGE_ACCOUNT ?? "");
const memory = { lastScheduledSlot: undefined as number | undefined };

app.timer("classify", {
  schedule: "%CLASSIFIER_TICK_CRON%",
  handler: async (_timer, context) => {
    const log = (message: string, properties?: Record<string, unknown>) => context.log(message, properties ?? {});
    let interval = Number(process.env.CLASSIFIER_SWEEP_INTERVAL_MINUTES ?? "15");
    if (!Number.isInteger(interval) || interval < 1 || 60 % interval !== 0) {
      context.error("invalid CLASSIFIER_SWEEP_INTERVAL_MINUTES; using 15");
      interval = 15;
    }
    await handleTick(new Date(), interval, marker, memory, async () => {
      const summary = await runClassifier(log);
      context.log("run complete", summary);
    }, (message, properties) => context.error(message, properties ?? {}), log);
  },
});

app.http("version", {
  methods: ["GET"],
  authLevel: "anonymous",
  route: "diagnostics/version",
  handler: () => answerBuildVersion(),
});
