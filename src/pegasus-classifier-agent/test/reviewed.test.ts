import assert from "node:assert/strict";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { describe, it } from "node:test";
import { FileReviewedStore, isClosedAt, reviewedAt } from "../src/reviewed.js";

describe("FileReviewedStore", () => {
  it("keeps a reviewed message and the hidden ticks from one process's run to the next", async () => {
    const folder = await mkdtemp(join(tmpdir(), "reviewed-"));
    try {
      const path = join(folder, "reviewed.json");
      const first = new FileReviewedStore(path);
      assert.equal(await first.get("m1"), undefined);
      assert.equal(await first.hiddenTicks(), 0);
      await first.set("m1", reviewedAt("Classified|new-instruction|"));
      await first.setHiddenTicks(2);

      const next = new FileReviewedStore(path);
      assert.ok(isClosedAt(await next.get("m1"), "Classified|new-instruction|"));
      assert.ok(!isClosedAt(await next.get("m1"), "Unclassified||"));
      assert.equal(await next.hiddenTicks(), 2);
    } finally {
      await rm(folder, { recursive: true, force: true });
    }
  });
  it("preserves compact files, refuses malformed JSON, and does not create a parent", async () => {
    const folder = await mkdtemp(join(tmpdir(), "reviewed-format-"));
    try {
      const path = join(folder, "reviewed.json");
      await writeFile(path, '{"mail":{},"hiddenTicks":1}', "utf8");
      const store = new FileReviewedStore(path);
      await store.set("m1", reviewedAt("same"));
      const saved = await readFile(path, "utf8");
      assert.equal(saved.includes("\n"), false);
      assert.equal((JSON.parse(saved) as { hiddenTicks: number }).hiddenTicks, 1);
      await writeFile(path, "{", "utf8");
      await assert.rejects(() => store.get("m1"), SyntaxError);
      await assert.rejects(() => new FileReviewedStore(join(folder, "missing", "file.json")).set("m1", reviewedAt("x")), { code: "ENOENT" });
    } finally {
      await rm(folder, { recursive: true, force: true });
    }
  });

});
