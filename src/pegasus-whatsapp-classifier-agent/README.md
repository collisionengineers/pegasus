# Pegasus WhatsApp classifier

The production timer `classifyWhatsApp` in
[`functions.mjs`](../pegasus-classifier-agent/functions.mjs) runs this sweep
hourly with up to ten eligible windows. Both timers ship in `classifier.zip`,
share `CLASSIFIER_DRY_RUN` and use separate Automation clients. The timer
reads `WA_CLASSIFIER_CLIENT_ID` and `WA_CLASSIFIER_CLIENT_SECRET`, uses the
provisioned HTTPS MCP origin and stores progress in the `reviewed` table.
The [runbook](../../docs/runbook.md#release-deployment-inputs) covers setup.
The CLI below remains confined to the hosted test instance and loopback.

## Shared components

- `src/contract.ts` & `src/tools.ts`: `WhatsAppClassifierPegasus` port and seven-tool MCP allow-list (`list_eligible_windows`, `read_window`, `search_cases`, `read_case`, `link_case` without follow-ons, `mark_no_case`, `leave_messages`).
- `src/guardrails.ts`: deterministic hard guardrails (`Private`/`CE internal` exclusion, Lead Q3 `IneligibleMessageTypes`, Lead Q1 post-cutover vehicle-bearing `mark_no_case` refusal, unconditional cancellation-wording abstention across body/caption/quote/PDF/filename, stale-version and single-decision protection).
- `src/agent.ts` & `src/prompt.ts`: single shared model runner (`runModelAgent` via `@anthropic-ai/claude-agent-sdk`) shared by replay, the timer and the test CLI. The prompt is the skill file `skill/whatsapp-classifier/SKILL.md`, whole, which `scripts/copy-skill.mjs` copies into the build.
- `src/pegasus-mcp.ts`: live MCP Streamable HTTP client restricted to the configured origin with redirect blocking (`redirect: "manual"`), requesting `automation.whatsapp automation.cases` only, parsing exact C# MCP wire shapes (`WhatsAppThreadMessage`, `WhatsAppChatToolResult`, `CaseSearchToolResult`, `WhatsAppMediaToolResult` + PDF page blocks, `WhatsAppLinkToolResult`, `WhatsAppMarkToolResult`, `ClassifierRunRecordToolResult`), failing closed on unavailable headers/PDFs or unknown write outcomes, and sending `undecidedOnly: true`, `eligibleOnly: true`, `expectedVersions`, and `facts.source: "whatsapp"` with act `"marked"`.
- `src/run.ts` & `src/cli.ts`: bounded sweep runner with lossless resumable cursor and target-anchor pagination (`src/reviewed.ts`, dry-run isolated from live state), lost-response idempotent retry, aligned `ClassifierRunPolicy.OutcomeOf` outcomes (`success`, `nothing eligible`, `error_max_turns`, `error_max_budget_usd`), and open/close run recording (`pegasus_classifier_run_record`) plus optional local JSON run logs including failed/unavailable attempts.
- `src/fixture.ts`, `src/scoring.ts`, `src/replay.ts`: blind fixture double, separate `--key` loader with SHA-256 verification, and deterministic scoring separating `staffAdjudicated`, `proposedComparison` (not staff truth), `unadjudicated`, and `exclusions`.

## Rollout sequence (test instance only)

1. **Offline scripted harness check (CI):**
   ```bash
   npm ci --no-audit --no-fund
   npm run typecheck && npm run build && npm test
   ```
2. **Offline model replay on frozen blinded input + separately loaded key:**
   ```bash
   ANTHROPIC_API_KEY=... WA_CLASSIFIER_BATCH=10 \
     npm run replay -- <blinded-input.json> --key <key.json> \
     --mode model --max-budget-usd 2 --max-total-budget-usd 5 \
     --out <replay-record.json>
   ```
   Replay pages through all eligible windows in stable cursor order using the live sweep's `collectWindowBatch` and `WA_CLASSIFIER_BATCH` (or `--batch`, default `10`, max `50`), invoking one fresh bounded model call per batch and aggregating scores, turns, and USD cost across the full input. Large windows are paged by `read_window` (`page.hasMore` / `page.nextCursor`) so each serialized tool response stays within the bounded response limit while preserving all target/context content and full-window safety checks. `--max-budget-usd` (`WA_CLASSIFIER_MAX_BUDGET_USD`, default `$2`) bounds each batch call AND caps the whole run unless `--max-total-budget-usd` (`WA_CLASSIFIER_MAX_TOTAL_BUDGET_USD`) is supplied (pass `--max-total-budget-usd 5` for the $5 rerun envelope). When a batch reports completion, every eligible target in that batch (in both offline replay and live sweeps) must have an explicit `link_case`, `mark_no_case`, or `leave_messages` decision; any missing target fails the run while preserving confirmed decisions and prior error/refusal evidence, and exits non-zero. A nonempty model batch with zero explicit decisions fails regardless of completion signal; a zero-eligible run remains `"nothing eligible"`. `driverKind: "model_replay"` is reported distinctly from `driverKind: "scripted_harness_check"`, and analyst proposals (`staffAdjudicated: false`) are reported distinctly from staff-adjudicated truth. Note that any single model replay provides a variable estimate — model decisions and aggregate counts vary across runs even on nearly identical inputs.
3. **Test-instance dry run (default, records runs only):**
   Copy `.env.example` to `.env`, set the sole authorized hosted test instance's `PEGASUS_MCP_URL` / `PEGASUS_TOKEN_URL` (`https://cemattypc-1.tail432b53.ts.net/mcp` and `https://cemattypc-1.tail432b53.ts.net/connect/token`, or local loopback), the WhatsApp classifier client id and secret configured on the server as `AutomationMcp:WhatsAppClassifierClientId` and `AutomationMcp:WhatsAppClassifierClientSecret` (scopes `automation.whatsapp automation.cases`), and `ANTHROPIC_API_KEY`. Supply the classifier credentials as `PEGASUS_CLIENT_ID` and `PEGASUS_CLIENT_SECRET`; the general Automation client is not the classifier credential. Keep `WA_CLASSIFIER_DRY_RUN=true`:
   ```bash
   npm run build && npm start
   ```
   Reads live undecided windows, invokes the model, records open/close runs to `pegasus_classifier_run_record` (`source: "whatsapp"`, `dryRun: true`, `awaitingDecision: 0`), and writes a durable local JSON run log under `WA_CLASSIFIER_RUN_LOG_DIR` (defaults to `./run-logs`, including on disconnected/unavailable runs). Any failed or unavailable outcome exits with status `1`.
4. **Test-instance write mode (only after operator accepts replay + dry-run evidence):**
   Explicitly set BOTH `WA_CLASSIFIER_DRY_RUN=false` AND `WA_CLASSIFIER_ENABLE_TEST_WRITES=true`, keep `WA_CLASSIFIER_BATCH` bounded (default `10`), and run `npm start`. Repeating write sweeps persist their resumable scan cursor and reviewed fingerprints in `WA_CLASSIFIER_REVIEWED_FILE` (defaults to `./reviewed-whatsapp.json`; required for live writes).

## Stop / disable procedure

- For the test instance, stop the scheduled runner (cron/systemd timer) on the test host. For subsequent runs, set `WA_CLASSIFIER_DRY_RUN=true` and `WA_CLASSIFIER_ENABLE_TEST_WRITES=false` in `.env`. An Administrator can also use **Stop automation** on Administration › Automation & AI: this stops the WhatsApp classifier client and every other Automation Actor and connector call, and releases Automation leases ([automation](../../docs/product/automation.md#stopping-automation)).
