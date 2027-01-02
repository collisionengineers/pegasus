// The CLI is confined to the hosted test instance and loopback. Only the
// Functions timer supplies a provisioned HTTPS origin and its own credentials.

export const AuthorizedHostedTestOrigin = "https://cemattypc-1.tail432b53.ts.net";

export const DefaultModel = "claude-sonnet-5-5";
export const DefaultBatchWindows = 10;
export const MaximumBatchWindows = 50;
export const DefaultScanPages = 10;
export const MaximumScanPages = 50;
export const DefaultMaxBudgetUsd = 2;
export const DefaultReviewedFile = "./reviewed-whatsapp.json";
export const DefaultRunLogDir = "./run-logs";

export interface WhatsAppClassifierConfig {
  provisionedOrigin?: string;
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

const LoopbackHosts: ReadonlySet<string> = new Set([
  "localhost",
  "127.0.0.1",
  "::1",
  "[::1]",
]);

function endpoint(rawUrl: string, settingName: string, provisionedOrigin?: string): URL {
  let parsed: URL;
  try {
    parsed = new URL(rawUrl);
  } catch {
    throw new Error(`${settingName} is not a valid URL: '${rawUrl}'.`);
  }

  if (parsed.protocol !== "https:" && parsed.protocol !== "http:") {
    throw new Error(`${settingName} must use http or https (got '${parsed.protocol}').`);
  }

  if (parsed.username !== "" || parsed.password !== "") {
    throw new Error(`${settingName} must not embed credentials in the URL.`);
  }

  if (provisionedOrigin !== undefined) {
    if (parsed.protocol !== "https:" || parsed.port || parsed.origin !== provisionedOrigin) {
      throw new Error(`${settingName} must use the provisioned HTTPS origin.`);
    }
    return parsed;
  }

  const host = parsed.hostname.toLowerCase();
  if (LoopbackHosts.has(host)) {
    return parsed;
  }

  if (parsed.origin.toLowerCase() === AuthorizedHostedTestOrigin) {
    return parsed;
  }

  throw new Error(
    `${settingName} origin '${parsed.origin}' is forbidden. The WhatsApp classifier is restricted to the sole authorized hosted test origin (${AuthorizedHostedTestOrigin}) or local loopback.`,
  );
}

export function assertSameOrigin(mcpUrl: string, tokenUrl: string, provisionedOrigin?: string): { mcp: URL; token: URL } {
  const mcp = endpoint(mcpUrl, "PEGASUS_MCP_URL", provisionedOrigin);
  const token = endpoint(tokenUrl, "PEGASUS_TOKEN_URL", provisionedOrigin);
  if (mcp.origin.toLowerCase() !== token.origin.toLowerCase()) {
    throw new Error(
      `PEGASUS_MCP_URL (${mcp.origin}) and PEGASUS_TOKEN_URL (${token.origin}) must share the same authorized test origin.`,
    );
  }
  return { mcp, token };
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
  const mcpUrl = required(env, "PEGASUS_MCP_URL");
  const tokenUrl = required(env, "PEGASUS_TOKEN_URL");
  assertSameOrigin(mcpUrl, tokenUrl);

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
    reviewedFile: env.WA_CLASSIFIER_REVIEWED_FILE?.trim() || DefaultReviewedFile,
    runLogDir: env.WA_CLASSIFIER_RUN_LOG_DIR?.trim() || DefaultRunLogDir,
  };
}

export function readTimerConfig(env: Readonly<Record<string, string | undefined>>): WhatsAppClassifierConfig {
  const mcpUrl = required(env, "PEGASUS_MCP_URL");
  const tokenUrl = required(env, "PEGASUS_TOKEN_URL");
  const provisionedOrigin = new URL(mcpUrl).origin;
  assertSameOrigin(mcpUrl, tokenUrl, provisionedOrigin);
  const dryRun = required(env, "CLASSIFIER_DRY_RUN").toLowerCase();
  if (dryRun !== "true" && dryRun !== "false") {
    throw new Error("CLASSIFIER_DRY_RUN must be true or false.");
  }
  const clientId = required(env, "WA_CLASSIFIER_CLIENT_ID");
  const clientSecret = required(env, "WA_CLASSIFIER_CLIENT_SECRET");
  if (clientId.toLowerCase() === env.PEGASUS_CLIENT_ID?.trim().toLowerCase() || clientSecret === env.PEGASUS_CLIENT_SECRET?.trim()) {
    throw new Error("WhatsApp requires its own Automation client and secret.");
  }
  return {
    provisionedOrigin, mcpUrl, tokenUrl, clientId, clientSecret,
    anthropicApiKey: required(env, "ANTHROPIC_API_KEY"),
    dryRun: dryRun === "true",
    model: env.CLASSIFIER_MODEL?.trim() || DefaultModel,
    batch: DefaultBatchWindows,
    scanPages: DefaultScanPages,
    maxBudgetUsd: DefaultMaxBudgetUsd,
  };
}
