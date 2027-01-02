// The agent's instructions are the skill file skill/mail-classifier/SKILL.md,
// whole. The build copies it beside this module (scripts/copy-skill.mjs), and a
// start without it fails here. Its header names the documents that own the
// rules it restates.
import { readSkill } from "@pegasus/classifier-common";

// The codes the tools accept, as the instructions list them under "Types (use
// the code)"; a test keeps the two in step.
export const MailCategoryCodes = [
  "new-instruction",
  "triage-request",
  "cancellation",
  "pre-pegasus-case",
] as const;

export const CorrespondenceCode = "correspondence";

export const WorkTypes = ["Inspection", "Audit", "InspectionAndAudit"] as const;

export const SystemPrompt = readSkill(new URL("./mail-classifier.md", import.meta.url));
