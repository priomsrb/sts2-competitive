// Puts the website together in public/: the pages, and their pictures if tools/gameart.py and tools/gamedata.py have made them.
import { cpSync, existsSync, mkdirSync, rmSync } from "node:fs";
const at = p => new URL(p, import.meta.url);
rmSync(at("public"), { recursive: true, force: true });
mkdirSync(at("public"), { recursive: true });
cpSync(at("../tools/leaderboard.html"), at("public/index.html"));
for (const f of ["run.html", "runfile.js"]) cpSync(at("../tools/" + f), at("public/" + f)); // the page of one run, at /run
if (existsSync(at("../play/mod"))) cpSync(at("../play/mod"), at("public/mod"), { recursive: true }); // tools/packmod.py
if (existsSync(at("../play/art"))) cpSync(at("../play/art"), at("public/art"), { recursive: true });
