// Test-instance-only runtime configuration for pegasus-whatsapp-classifier-agent.
//
// Safety invariants (plans/06-classifier-runtime.md & #2382):
// - Defaults to dryRun = true (reads + run recording only; zero Pegasus writes).
// - Enabling test writes requires explicit double opt-in:
//     WA_CLASSIFIER_DRY_RUN=false AND WA_CLASSIFIER_ENABLE_TEST_WRITES=true
// - Rejects any production / Azure App Service target URL unconditionally.

export const DefaultModel = "claude-sonnet-5-5";
export const DefaultBatchWindows = 10;
export const MaximumBatchWindows = 50;
export const DefaultScanPages = 10;
export const MaximumScanPages = 50;
export const DefaultMaxBudgetUsd = 2;

export interface WhatsAppClassifierConfig {
  anthropicApiKey: string;
  mcpUrl: string;
  tokenUrl: string;
  clientId: string;
  clientSecret: string;
  model: string;
  dryRun: boolean;
  batch: number;
  scanPages: number;
  maxBudgetUsd: number;
  reviewedFile?: string;
  runLogDir?: string;
}

const ForbiddenProductionHostFragments: readonly string[] = [
  "azurewebsites.net",
  "collisionengineers.co.uk",
  "collisionengineers.com",
  "pegasus-prod",
  "prod.pegasus",
];

/**
 * Rejects accidental production target URLs. Only local hosts, Tailscale
 * test-instance hosts (*.ts.net), *.local, *.test, or an explicitly named
 * non-production WA_CLASSIFIER_ALLOWED_TEST_HOST are accepted.
 */
export function assertTestEndpointUrl(
  rawUrl: string,
  settingName: string,
  allowedTestHost?: string,
): URL {
  let parsed: URL;
  try {
    parsed = new URL(rawUrl);
  } catch {
    throw new Error(`${settingName} is not a valid URL: '${rawUrl}'.`);
  }

  if (parsed.protocol !== "https:" && parsed.protocol !== "http:") {
    throw new Error(`${settingName} must use http or https (got '${parsed.protocol}').`);
  }

  const host = parsed.hostname.toLowerCase();
  for (const forbidden of ForbiddenProductionHostFragments) {
    if (host === forbidden || host.endsWith(`.${forbidden}`) || host.includes(forbidden)) {
      throw new Error(
        `${settingName} points at forbidden production/hosted domain '${host}'. The WhatsApp classifier is test-instance-only (#2382).`,
      );
    }
  }

  const normalizedAllowed = allowedTestHost?.trim().toLowerCase();
  const isAllowedLocalOrTest =
    host === "localhost"
    || host === "127.0.0.1"
    || host === "::1"
    || host === "[::1]"
    || host.endsWith(".ts.net")
    || host.endsWith(".local")
    || host.endsWith(".test")
    || (normalizedAllowed !== undefined && normalizedAllowed.length > 0 && host === normalizedAllowed);

  if (!isAllowedLocalOrTest) {
    throw new Error(
      `${settingName} host '${host}' is not a recognised test-instance host (localhost, *.ts.net, *.local, *.test, or WA_CLASSIFIER_ALLOWED_TEST_HOST).`,
    );
  }

  return parsed;
}

function required(env: Readonly<Record<string, string | undefined>>, name: string): string {
  const value = env[name]?.trim();
  if (!value) {
    throw new Error(`${name} is not set.`);
  }
  return value;
}

function boundedPositive(
  env: Readonly<Record<string, string | undefined>>,
  name: string,
  fallback: number,
  max: number,
): number {
  const raw = env[name]?.trim();
  if (!raw) {
    return fallback;
  }
  const value = Number(raw);
  if (!Number.isFinite(value) || value <= 0) {
    throw new Error(`${name} must be a positive number.`);
  }
  if (value > max) {
    throw new Error(`${name} must be at most ${max}.`);
  }
  return value;
}

export function readWhatsAppConfig(
  env: Readonly<Record<string, string | undefined>> = process.env,
): WhatsAppClassifierConfig {
  const allowedTestHost = env.WA_CLASSIFIER_ALLOWED_TEST_HOST?.trim() || undefined;
  const mcpUrl = required(env, "PEGASUS_MCP_URL");
  const tokenUrl = required(env, "PEGASUS_TOKEN_URL");
  assertTestEndpointUrl(mcpUrl, "PEGASUS_MCP_URL", allowedTestHost);
  assertTestEndpointUrl(tokenUrl, "PEGASUS_TOKEN_URL", allowedTestHost);

  const rawDryRun = env.WA_CLASSIFIER_DRY_RUN?.trim().toLowerCase();
  const wantsWrites = rawDryRun === "false";
  const explicitWriteOptIn = env.WA_CLASSIFIER_ENABLE_TEST_WRITES?.trim().toLowerCase() === "true";

  if (wantsWrites && !explicitWriteOptIn) {
    throw new Error(
      "WA_CLASSIFIER_DRY_RUN=false requires WA_CLASSIFIER_ENABLE_TEST_WRITES=true (explicit opt-in after replay and dry-run acceptance).",
    );
  }

  const dryRun = !wantsWrites;

  return {
    anthropicApiKey: required(env, "ANTHROPIC_API_KEY"),
    mcpUrl,
    tokenUrl,
    clientId: required(env, "PEGASUS_CLIENT_ID"),
    clientSecret: required(env, "PEGASUS_CLIENT_SECRET"),
    model: env.WA_CLASSIFIER_MODEL?.trim() || DefaultModel,
    dryRun,
    batch: Math.floor(boundedPositive(env, "WA_CLASSIFIER_BATCH", DefaultBatchWindows, MaximumBatchWindows)),
    scanPages: Math.floor(boundedPositive(env, "WA_CLASSIFIER_SCAN_PAGES", DefaultScanPages, MaximumScanPages)),
    maxBudgetUsd: boundedPositive(env, "WA_CLASSIFIER_MAX_BUDGET_USD", DefaultMaxBudgetUsd, 25),
    reviewedFile: env.WA_CLASSIFIER_REVIEWED_FILE?.trim() || undefined,
    runLogDir: env.WA_CLASSIFIER_RUN_LOG_DIR?.trim() || undefined,
  };
}
