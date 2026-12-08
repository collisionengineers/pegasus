// One-shot bounded sweep against the hosted Pegasus test instance:
//   npm run build && npm start
//
// Defaults to dry-run mode (reads + run recording only; zero writes).
// Enabling test writes requires BOTH WA_CLASSIFIER_DRY_RUN=false AND
// WA_CLASSIFIER_ENABLE_TEST_WRITES=true against a non-production test URL.

import { runWhatsAppClassifier } from "./run.js";

try {
  const summary = await runWhatsAppClassifier({
    log: (message, properties) => {
      console.log(JSON.stringify({ message, ...properties }));
    },
  });
  console.log(JSON.stringify({ message: "run complete", ...summary }));
  if (summary.outcome.startsWith("failed:")) {
    process.exitCode = 1;
  }
} catch (error) {
  console.error(error);
  process.exitCode = 1;
}
