// System prompt shared by offline model replay (replay.ts --mode model) and
// the test-instance WhatsApp classifier runtime (run.ts): the skill file
// skill/whatsapp-classifier/SKILL.md, whole. The build copies it beside this
// module (scripts/copy-skill.mjs), and a start without it fails here.
import { readSkill } from "@pegasus/classifier-common";

export const WhatsAppSystemPrompt = readSkill(new URL("./whatsapp-classifier.md", import.meta.url));
