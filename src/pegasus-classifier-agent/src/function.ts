// Timer and HTTP execute in separate Flex Consumption function groups.
import { timingSafeEqual } from "node:crypto";
import { app, type InvocationContext } from "@azure/functions";
import { runClassifier } from "./run.js";
import { acquireSweepLease, BlobLeaseTransport } from "./sweep-lock.js";

async function guardedSweep(context: InvocationContext, manual: boolean): Promise<number> {
  const log = (message: string, properties?: Record<string, unknown>) => context.log(message, properties ?? {});
  const account = process.env.CLASSIFIER_STORAGE_ACCOUNT;
  let lease;
  try {
    if (!account) throw new Error("CLASSIFIER_STORAGE_ACCOUNT missing");
    lease = await acquireSweepLease(new BlobLeaseTransport(account), log);
  } catch (error) {
    log("classifier sweep lock unavailable", { error: String(error), manual });
    if (manual) return 503;
    await runClassifier(log);
    return 200;
  }
  if (!lease) {
    log("classifier sweep already running", { manual });
    return 409;
  }
  try {
    const summary = await runClassifier(log, lease);
    log("run complete", { ...summary });
    return summary.outcome === "pegasus unavailable" ? 503 : 200;
  } finally {
    await lease.release();
  }
}

app.timer("classify", {
  schedule: "%CLASSIFIER_CRON%",
  handler: async (_timer, context) => { await guardedSweep(context, false); },
});

app.http("manual-classify", {
  methods: ["POST"],
  authLevel: "anonymous",
  handler: async (request, context) => {
    const secret = process.env.CLASSIFIER_MANUAL_TRIGGER_SECRET;
    const supplied = request.headers.get("authorization") ?? "";
    const expected = secret ? Buffer.from(`Bearer ${secret}`) : Buffer.alloc(0);
    const actual = Buffer.from(supplied);
    if (!secret || actual.length !== expected.length || !timingSafeEqual(actual, expected)) return { status: 401 };
    try { return { status: await guardedSweep(context, true) }; }
    catch (error) { context.error("manual classifier sweep failed", error); return { status: 500 }; }
  },
});
