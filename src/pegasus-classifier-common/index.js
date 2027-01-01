import { readFileSync } from "node:fs";
import { mkdir, readFile, rename, writeFile } from "node:fs/promises";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

export function agentVersion(moduleUrl, packageName) {
  let directory = fileURLToPath(new URL(".", moduleUrl));
  for (;;) {
    try {
      const manifest = JSON.parse(readFileSync(join(directory, "package.json"), "utf8"));
      if (manifest.name === packageName && typeof manifest.version === "string") return manifest.version;
    } catch {
      // A missing or malformed manifest does not stop the upward walk.
    }
    const parent = dirname(directory);
    if (parent === directory) return "unknown";
    directory = parent;
  }
}

/**
 * A skill file's instructions: the text after its YAML frontmatter, which is an
 * agent's whole system prompt. Throws when the file is missing or holds none,
 * so a build or a start without instructions fails instead of running without
 * them. Line endings are read as LF wherever the file was checked out.
 */
export function readSkill(file) {
  const text = readFileSync(file, "utf8").replace(/\r\n/g, "\n");
  const body = /^---\n[\s\S]*?\n---\n\n?([\s\S]*?)\n?$/.exec(text)?.[1];
  if (!body?.trim()) {
    throw new Error(`${file instanceof URL ? fileURLToPath(file) : file} holds no instructions.`);
  }
  return body;
}

export async function readJson(path, fallback) {
  try {
    return JSON.parse(await readFile(path, "utf8"));
  } catch (error) {
    if (error?.code === "ENOENT") return fallback();
    throw error;
  }
}

export async function replaceJson(path, value, options) {
  if (options.createDirectory) await mkdir(dirname(path), { recursive: true });
  const temporary = `${path}.tmp`;
  await writeFile(temporary, JSON.stringify(value, null, options.indent) + options.suffix, "utf8");
  await rename(temporary, path);
}

export function cachedToken(token, now) {
  return token && token.expiresAt > now + 60_000 ? token.value : undefined;
}

/** How many times one request waits out a rate refusal before the refusal is given back. */
export const MaxRateLimitWaits = 3;
const MaxRetryAfterSeconds = 60;

/** One MCP request's time limit: the SDK's own minute, and room for every wait a rate refusal may ask for. */
export const RateLimitedRequestTimeoutMs = 60_000 + MaxRateLimitWaits * MaxRetryAfterSeconds * 1000;

/** The wait a 429 names in Retry-After, in milliseconds: a minute when it names none, and never more. */
export function retryAfterMs(response) {
  const seconds = Number(response.headers.get("Retry-After") ?? "");
  const wait = Number.isFinite(seconds) && seconds >= 1 ? Math.min(seconds, MaxRetryAfterSeconds) : MaxRetryAfterSeconds;
  return wait * 1000;
}

function canSendAgain(body) {
  return body === undefined || body === null || typeof body === "string" || body instanceof URLSearchParams;
}

/**
 * Sends a request and, while Pegasus refuses it for rate, sends it again after
 * the wait the refusal names. Pegasus refuses with 429 before the request
 * reaches a tool, so nothing ran and nothing is repeated.
 */
export async function sendWaitingOutRateLimit(send, body, wait = (milliseconds) => new Promise((resolve) => setTimeout(resolve, milliseconds))) {
  for (let waits = 0; ; waits++) {
    const response = await send();
    if (response.status !== 429 || waits >= MaxRateLimitWaits || !canSendAgain(body)) {
      return response;
    }
    await response.body?.cancel();
    await wait(retryAfterMs(response));
  }
}
