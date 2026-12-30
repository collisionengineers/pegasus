// The running build, answered at GET diagnostics/version like the Web App and
// the Worker: the release reads it back after it publishes the package.
// scripts/Build-ReleaseArtifacts.ps1 writes build-version.json beside this
// module; a local or test run has no such file and answers nulls.
import { readFile } from "node:fs/promises";

export interface BuildVersion { version: string | null; sourceSha: string | null }

const releaseFile = new URL("./build-version.json", import.meta.url);

export async function readBuildVersion(file: URL = releaseFile): Promise<BuildVersion> {
  try {
    const { version, sourceSha } = JSON.parse(await readFile(file, "utf8")) as Partial<BuildVersion>;
    return { version: version ?? null, sourceSha: sourceSha ?? null };
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code === "ENOENT") return { version: null, sourceSha: null };
    throw error;
  }
}

export async function answerBuildVersion(file?: URL): Promise<{ jsonBody: BuildVersion }> {
  return { jsonBody: await readBuildVersion(file) };
}
