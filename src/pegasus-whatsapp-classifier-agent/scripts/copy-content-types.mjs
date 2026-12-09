import { copyFileSync } from "node:fs";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";

const source = fileURLToPath(new URL("../../Pegasus.Core/WhatsApp/non-content-types.json", import.meta.url));
copyFileSync(source, resolve(process.argv[2], "non-content-types.json"));
