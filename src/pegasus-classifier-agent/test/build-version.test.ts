import assert from "node:assert/strict";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { describe, it } from "node:test";
import { pathToFileURL } from "node:url";
import { answerBuildVersion } from "../src/build-version.js";

describe("build version", () => {
  it("answers the version and commit the release build wrote", async () => {
    const directory = await mkdtemp(join(tmpdir(), "build-version-"));
    try {
      const file = join(directory, "build-version.json");
      const written = { version: "1.2.3", sourceSha: "0123456789abcdef0123456789abcdef01234567" };
      await writeFile(file, JSON.stringify(written));
      assert.deepEqual(await answerBuildVersion(pathToFileURL(file)), { jsonBody: written });
    } finally {
      await rm(directory, { recursive: true, force: true });
    }
  });

  it("answers nulls where no release build wrote the file", async () => {
    assert.deepEqual(await answerBuildVersion(), { jsonBody: { version: null, sourceSha: null } });
  });
});
