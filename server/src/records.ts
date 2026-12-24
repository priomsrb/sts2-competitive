// Records, streaks and boards from finished runs. A win counts only once verified; every other finished run (a loss,
// abandoned, failed verification) is a loss. A claimed win still being verified counts for nothing yet; a claimed loss counts
// at once, as nothing the verifier finds could make it anything else.
import type { Settings } from "./common";

// Daily runs are Mega Crit's own competition: everyone plays the same seed, which ranked play would change.
export const RANKED_MODES = ["standard", "dread"];
export const MIN_RUNS = 10; // finished runs a player needs on a board to be ranked by win rate there
const FULL_BOARD = 10; // with fewer ranked players than this, players with fewer runs are listed below them

type Category = { character?: string; ascension?: number; mode: string; version?: string };
export type Board = Partial<Record<"character" | "ascension" | "mode" | "version", string>>;
type Outcome = { run: string; account: string; at: number; outcome: "win" | "loss"; verdict: string; warnings: string[]; category: Category | null };
export type RunRow = {
  run: string; fingerprint: string; version: string; settings: string | null; result: string | null; abandoned: number;
  finished_at: number | null; status: string | null; warnings: string | null; proven: string | null;
};
export type Names = Map<string, string>;

/** The board a run counts on. Standard runs with no modifiers are "standard"; custom games, or any with modifiers, "custom". */
export function category(s: Settings): Category {
  const mods = s.modifiers ?? [];
  let mode = String(s.gameMode ?? "").toLowerCase();
  if (s.custom || mode === "custom" || (mods.length && mode !== "daily")) mode = "custom" + (mods.length ? ":" + mods.join("+") : "");
  return { character: s.character, ascension: s.ascension, mode, version: s.version };
}

/** A run whose settings were never proven counts on every board (as a loss): hiding them can't help. */
function matches(c: Category | null, board: Partial<Record<keyof Category, unknown>>): boolean {
  if (!c) return true;
  return Object.entries(board).every(([k, v]) => v === undefined || v === null || v === "" || String(c[k as keyof Category]) === String(v));
}

const by = <T>(...keys: ((x: T) => number | string)[]) => (a: T, b: T) => {
  for (const key of keys) { const x = key(a), y = key(b); if (x < y) return -1; if (x > y) return 1; }
  return 0;
};

/** @param rows finished runs, in the order they were registered */
function outcomes(rows: RunRow[]): Outcome[] {
  const out: Outcome[] = [];
  for (const r of rows) {
    if (r.result === null) continue;
    const status = r.status ?? "pending";
    // Runs registered before settings were sent have only what the verifier proved, once it is done.
    const settings: Settings | null = r.settings ? { ...JSON.parse(r.settings), version: r.version } : r.proven ? JSON.parse(r.proven) : null;
    if (["pending", "verifying", "error"].includes(status) && (r.result === "win" || !r.settings)) continue;
    const warnings: { room: string | null; text: string }[] = r.warnings ? JSON.parse(r.warnings) : [];
    out.push({ run: r.run, account: r.fingerprint, at: r.finished_at ?? 0, outcome: status === "verified" && r.result === "win" ? "win" : "loss",
      verdict: status, warnings: warnings.map(w => `${w.room || "run"}: ${w.text}`), category: settings && category(settings) });
  }
  return out.sort(by(o => o.at));
}

/** The record of these runs, oldest first. bestStreakAt is when the longest streak got that long (the first time). */
function tally(runs: Outcome[]) {
  const wins = runs.filter(o => o.outcome === "win").length, played = new Map<string, number>();
  let best = 0, current = 0, at: number | null = null;
  for (const o of runs) {
    current = o.outcome === "win" ? current + 1 : 0;
    if (current > best) { best = current; at = o.at; }
    if (o.category) played.set(o.category.character!, (played.get(o.category.character!) ?? 0) + 1);
  }
  let character: string | null = null;
  for (const [c, n] of played) if (character === null || n > played.get(character)!) character = c;
  return { wins, losses: runs.length - wins, runs: runs.length, winRate: runs.length ? Math.round(wins / runs.length * 1e4) / 1e4 : null,
    bestStreak: best, bestStreakAt: at, currentStreak: current, character };
}

const clean = (board: Board) => Object.fromEntries(Object.entries(board).filter(([, v]) => v));

/**
 * The two rankings for one board: win rate among players with enough runs there, and longest streak. Of two equal win rates
 * the one over more runs is first; of two equal streaks, the one reached first. fewerRuns fills a short win rate ranking up
 * to FULL_BOARD with players who don't have enough runs yet; they have no rank.
 */
function rank(all: Outcome[], names: Names, board: Board, minRuns: number, limit: number) {
  const accounts = new Map<string, Outcome[]>();
  for (const o of all) if (matches(o.category, board)) accounts.set(o.account, [...accounts.get(o.account) ?? [], o]);
  const rows = [...accounts].map(([account, runs]) => ({ account, name: names.get(account) ?? null, ...tally(runs) }));
  const byRate = [...rows].sort(by(r => -r.wins / r.runs, r => -r.runs));
  const winRate = byRate.filter(r => r.runs >= minRuns);
  const fewerRuns = byRate.filter(r => r.runs < minRuns).slice(0, Math.max(0, FULL_BOARD - winRate.length));
  const bestStreak = rows.filter(r => r.bestStreak > 0).sort(by(r => -r.bestStreak, r => r.bestStreakAt!));
  return { board: clean(board), minRuns, players: rows.length, runs: rows.reduce((n, r) => n + r.runs, 0),
    versions: [...new Set(all.map(o => o.category?.version).filter(v => v))].sort(),
    winRate: winRate.slice(0, limit), fewerRuns: fewerRuns.slice(0, limit), bestStreak: bestStreak.slice(0, limit) };
}

export const leaderboard = (rows: RunRow[], names: Names, board: Board, minRuns: number) => rank(outcomes(rows), names, board, minRuns, 100);

/** One player on one board: their record and ranks there, and the same split by character and by level. */
function view(account: string, board: Board, all: Outcome[], names: Names) {
  const ranking = rank(all, names, board, MIN_RUNS, all.length), mine = all.filter(o => o.account === account);
  const split = (free: (keyof Category)[], name: (c: Category) => string) => {
    const rest = Object.fromEntries(Object.entries(board).filter(([k]) => !free.includes(k as keyof Category)));
    const found = new Map<string, object>();
    for (const o of mine) if (o.category && matches(o.category, rest)) found.set(name(o.category), Object.fromEntries(free.map(k => [k, o.category![k]])));
    return Object.fromEntries([...found].sort(by(([n]) => n)).map(([n, c]) => [n, tally(mine.filter(o => matches(o.category, { ...rest, ...c })))]));
  };
  const place = (rows: { account: string }[]) => { const i = rows.findIndex(r => r.account === account); return i < 0 ? null : i + 1; };
  const here = mine.filter(o => matches(o.category, board));
  return { board: clean(board), minRuns: ranking.minRuns, versions: ranking.versions, record: tally(here),
    rank: { winRate: place(ranking.winRate), bestStreak: place(ranking.bestStreak) },
    byCharacter: split(["character"], c => String(c.character)),
    byLevel: split(["ascension", "mode"], c => c.mode === "standard" ? String(c.ascension) : c.mode),
    runs: here.map(o => o.run).reverse() };
}

/** @param rows every run, in the order they were registered */
export function profile(rows: RunRow[], names: Names, account: string, board: Board) {
  const all = outcomes(rows), runs = all.filter(o => o.account === account), mine = rows.filter(r => r.fingerprint === account);
  const counted = new Set(runs.map(o => o.run)), finished = mine.filter(r => r.result !== null);
  // Each board the account has played on, counting its runs there the same way the leaderboard does (unproven runs count as
  // losses on all of them).
  const boards = new Map(runs.filter(o => o.category).map(({ category: c }) => [`${c!.character} A${c!.ascension} ${c!.mode} ${c!.version}`, c!]));
  const ascensions = [...new Set(runs.filter(o => o.category?.mode === "standard").map(o => o.category!.ascension!))].sort((a, b) => a - b);
  let last: string | null = null;
  if (finished.length) {
    const r = finished.reduce((a, b) => by<RunRow>(x => x.finished_at ?? 0, x => x.run)(a, b) >= 0 ? a : b), status = r.status ?? "pending";
    last = r.abandoned ? "abandoned" : ["pending", "verifying"].includes(status) ? "checking" : status === "error" ? "error"
      : r.result === "loss" && status === "verified" ? "loss" : status === "verified" ? "win" : "failed";
  }
  return { account, name: names.get(account) ?? null, overall: tally(runs), last,
    byAscension: Object.fromEntries(ascensions.map(a => [a, tally(runs.filter(o => matches(o.category, { ascension: a, mode: "standard" })))])),
    dread: runs.some(o => o.category?.mode === "dread") ? tally(runs.filter(o => matches(o.category, { mode: "dread" }))) : null,
    boards: Object.fromEntries([...boards].sort(by(([n]) => n)).map(([n, c]) => [n, tally(runs.filter(o => matches(o.category, c)))])),
    view: view(account, board, all, names), inProgress: mine.filter(r => r.result === null).map(r => r.run),
    beingVerified: finished.filter(r => !counted.has(r.run)).map(r => r.run),
    history: runs.map(o => ({ ...o, log: `/log?run=${o.run}`, secret: `/secret?run=${o.run}`, verdictUrl: `/verdict?run=${o.run}` })).reverse() };
}

/** Players whose name contains the text, or whose fingerprint starts with it. */
export function find(names: Names, accounts: string[], text: string) {
  text = text.trim().toLowerCase();
  if (!text) return [];
  const found = [...names].map(([account, name]) => ({ account, name: name as string | null, key: name.toLowerCase() })).filter(f => f.key.includes(text))
    .sort(by(f => f.key === text ? 0 : 1, f => f.key.startsWith(text) ? 0 : 1, f => f.key, f => f.account));
  const had = new Set(found.map(f => f.account));
  for (const account of [...new Set(accounts)].sort()) if (account.startsWith(text) && !had.has(account)) found.push({ account, name: names.get(account) ?? null, key: "" });
  return found.slice(0, 8).map(({ account, name }) => ({ account, name }));
}
