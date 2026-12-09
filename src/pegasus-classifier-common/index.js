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
