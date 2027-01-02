import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { describe, it } from "node:test";
import { WhatsAppSystemPrompt } from "../src/prompt.js";

describe("the agent's instructions are the skill file, whole", () => {
  // What the agent is told. A deliberate change to
  // skill/whatsapp-classifier/SKILL.md updates this hash in the same commit.
  it("reads the skill file's instructions unchanged", () => {
    assert.equal(
      createHash("sha256").update(WhatsAppSystemPrompt, "utf8").digest("hex"),
      "31e1907a7a862e457aedc7eb6032230afafdb6538f8d0dcddf1275800d27a8bf",
    );
  });
});
