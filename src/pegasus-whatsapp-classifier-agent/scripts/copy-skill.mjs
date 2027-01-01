// Puts the agent's instructions beside the compiled modules, where prompt.ts
// reads them. A skill file that is missing or holds no instructions stops here,
// so the build fails.
import { copyFileSync } from "node:fs";
import { resolve } from "node:path";
import { readSkill } from "@pegasus/classifier-common";

const skill = new URL("../skill/whatsapp-classifier/SKILL.md", import.meta.url);
readSkill(skill);
copyFileSync(skill, resolve(process.argv[2], "whatsapp-classifier.md"));
