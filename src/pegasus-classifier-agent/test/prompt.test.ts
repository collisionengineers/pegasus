import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { describe, it } from "node:test";
import { pathToFileURL } from "node:url";
import { readSkill } from "@pegasus/classifier-common";
import { CorrespondenceCode, MailCategoryCodes, SystemPrompt, WorkTypes } from "../src/prompt.js";

describe("the agent's instructions are the skill file, whole", () => {
  // What the live agent is told. A deliberate change to
  // skill/mail-classifier/SKILL.md updates this hash in the same commit.
  it("reads the skill file's instructions unchanged", () => {
    assert.equal(
      createHash("sha256").update(SystemPrompt, "utf8").digest("hex"),
      "f606e2c22e3bd1f9b3c3b431c64d560ce972fbc6bf315eb0e32b9b9214ade651",
    );
  });

  it("lists under Types every code the tools accept", () => {
    const start = SystemPrompt.indexOf("Types (use the code):");
    assert.ok(start >= 0);
    const types = SystemPrompt.slice(start, SystemPrompt.indexOf("\n\n", start));
    for (const code of [CorrespondenceCode, ...MailCategoryCodes]) {
      assert.match(types, new RegExp(`^- ${code}: `, "m"), `the instructions have no line for ${code}`);
    }
    for (const workType of WorkTypes) {
      assert.match(types, new RegExp(`^  - ${workType}: `, "m"), `the instructions have no line for ${workType}`);
    }
  });

  it("refuses a skill file that is missing, has no frontmatter or holds no instructions", () => {
    const directory = mkdtempSync(join(tmpdir(), "pegasus-skill-"));
    try {
      const file = (name: string, text: string) => {
        const path = join(directory, name);
        writeFileSync(path, text, "utf8");
        return pathToFileURL(path);
      };
      assert.throws(() => readSkill(pathToFileURL(join(directory, "missing.md"))), /ENOENT/);
      assert.throws(() => readSkill(file("bare.md", "Sort the e-mail.\n")), /holds no instructions/);
      assert.throws(() => readSkill(file("empty.md", "---\nname: empty\n---\n")), /holds no instructions/);
      assert.throws(() => readSkill(file("blank.md", "---\nname: blank\n---\n\n  \n")), /holds no instructions/);
      assert.equal(readSkill(file("whole.md", "---\nname: whole\n---\n\nFirst.\n\nLast.\n")), "First.\n\nLast.");
      assert.equal(readSkill(file("windows.md", "---\r\nname: whole\r\n---\r\n\r\nFirst.\r\n\r\nLast.\r\n")), "First.\n\nLast.");
    } finally {
      rmSync(directory, { recursive: true, force: true });
    }
  });
});
