// Checks runfile.js on real runs: reads every run recorded in a game profile, and compares it with the game's own history
// of that run (HP, gold, turns, deck, relics...).
//
//   node tools/runfile_test.mjs [PROFILE]     default: the owner's ranked profile
//
// Needs the game data of each version (tools/gamedata.py). Only reads the profile.
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { readRun } from "./runfile.js";

const root = fileURLToPath(new URL("..", import.meta.url));
const profile = process.argv[2] ?? join(root, "play/appdata/SlayTheSpire2/default/1/modded/profile1");
const json = (...path) => JSON.parse(readFileSync(join(...path), "utf8"));
const histories = new Map(readdirSync(join(profile, "saves/history")).filter(f => f.endsWith(".run"))
  .map(f => json(profile, "saves/history", f)).map(h => [h.seed, h]));
const archives = join(profile, "replays/archive");
let read = 0, wrong = 0;

/** The history has the version a run ended in. One given up after an update was played in the version before. */
function readAny(archive, version) {
  const data = (v) => json(root, "play/art", `game-${v}.json`);
  try { return readRun(archive, data(version)); } catch (e) {
    const played = /^recorded by (v[\d.]+),/.exec(e.message)?.[1];
    if (!played) throw e;
    return readRun(archive, data(played));
  }
}

for (const [seed, history] of histories) {
  const folder = join(archives, seed, "segments");
  if (!existsSync(folder)) continue;
  const segments = {};
  for (const f of readdirSync(folder))
    if (f.includes(".mcr")) (segments[f.split(".mcr")[0] + ".mcr"] ??= {})[f] = readFileSync(join(folder, f)).toString("base64");
  const bad = [], same = (what, ours, theirs) => { if (String(ours) !== String(theirs)) bad.push(`${what}: read ${ours}, the game says ${theirs}`); };
  const id = (x) => x.split(".")[1];
  try {
    const run = readAny({ segments }, history.build_id), player = history.players[0], floors = history.map_point_history.flat();
    same("floors", run.floors.length, floors.length);
    same("seconds", run.seconds, history.run_time);
    same("ascension", run.ascension, history.ascension);
    same("deck", run.deck.map(c => c.id + c.up), player.deck.map(c => id(c.id) + (c.current_upgrade_level ?? 0)));
    same("relics", run.relics.map(r => r.id), player.relics.map(r => id(r.id)));
    same("rooms that can't be read", run.unread, 0);
    run.floors.forEach((f, i) => {
      const s = floors[i]?.player_stats[0], turns = Math.max(...floors[i].rooms.map(r => r.turns_taken)), at = `floor ${f.n}, `;
      same(at + "HP", f.hp, s.current_hp);
      same(at + "gold", f.gold, s.current_gold);
      same(at + "cards", f.cards.map(c => c.id + c.picked), (s.card_choices ?? []).map(c => id(c.card.id) + c.was_picked));
      same(at + "a fight", Boolean(f.fight), turns > 0);
      if (!f.fight) return;
      same(at + "HP lost", f.fight.reduce((sum, t) => sum + t.lost, 0), s.damage_taken);
      if (i < floors.length - 1 || history.win) same(at + "turns", f.fight.at(-1).turn, turns); // the game doesn't count them in the fight a run ends in
    });
  } catch (e) { bad.push(e.stack); }
  read++;
  if (bad.length) wrong++;
  console.log(`${seed} (${history.build_id}, ${floors(history)} floors): ${bad.length ? "WRONG\n  " + bad.join("\n  ") : "as the game says"}`);
}
function floors(history) { return history.map_point_history.flat().length; }
console.log(`${read} runs read, ${wrong} wrong`);
process.exit(wrong || !read ? 1 : 0);
