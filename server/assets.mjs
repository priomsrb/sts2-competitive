// Puts the website together in public/: the page, and its pictures if tools/gameart.py has made them.
import { cpSync, existsSync, mkdirSync, rmSync } from "node:fs";
const at = p => new URL(p, import.meta.url);
rmSync(at("public"), { recursive: true, force: true });
mkdirSync(at("public"), { recursive: true });
cpSync(at("../tools/leaderboard.html"), at("public/index.html"));
if (existsSync(at("../play/art"))) cpSync(at("../play/art"), at("public/art"), { recursive: true });
