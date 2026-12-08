// One-shot bounded sweep against the hosted Pegasus test instance:
//   npm run build && npm start
//
// Defaults to dry-run mode (reads + run recording only; zero writes).
// Enabling test writes requires BOTH WA_CLASSIFIER_DRY_RUN=false AND
// WA_CLASSIFIER_ENABLE_TEST_WRITES=true against the sole authorized test origin.

import { runWhatsAppClassifier } from "./run.js";
import { exitCodeForOutcome } from "./runs.js";

try {
  const summary = await runWhatsAppClassifier({
    log: (message, properties) => {
      console.log(JSON.stringify({ message, ...properties }));
    },
  });
  console.log(JSON.stringify({ message: "run complete", ...summary }));
  const exitCode = exitCodeForOutcome(summary.outcome);
  if (exitCode !== 0) {
    process.exitCode = exitCode;
  }
} catch (error) {
  console.error(error);
  process.exitCode = 1;
}
