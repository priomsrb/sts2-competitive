import { createHash } from "node:crypto";

export const FIRST_VERSION = "v0.111.1"; // the game version of runs registered before clients sent theirs
/**
 * A player's name (from Steam, so nearly anything) as it is shown: without invisible characters and ones that turn the text
 * around, with at most 3 marks on a letter, and cut to 32 characters. Empty if nothing is left to see. tools/seedserver.py
 * does the same.
 */
export function cleanName(raw: unknown): string {
  const text = String(raw ?? "").slice(0, 400).normalize("NFC")
    .replace(/[\t-\r\x85\xa0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000]/g, " ")
    .replace(/[\p{Cc}\p{Cf}\p{Cs}\p{Co}\u034f\u115f\u1160\u2800\u3164\uffa0]/gu, "")
    .replace(/(\p{M}{3})\p{M}+/gu, "$1").replace(/ +/g, " ").replace(/^[ \p{M}]+/u, "");
  return [...text].slice(0, 32).join("").trimEnd();
}
/** Whether a mod's version ("0.10.2") comes before another. One that isn't a version, or wasn't sent, comes before all. */
export function olderMod(mod: unknown, than: string): boolean {
  const parts = (v: string) => v.split(".").map(Number);
  if (typeof mod !== "string" || !/^\d{1,6}(\.\d{1,6}){1,3}$/.test(mod)) return true;
  const a = parts(mod), b = parts(than);
  for (let i = 0; i < 4; i++) if ((a[i] ?? 0) !== (b[i] ?? 0)) return (a[i] ?? 0) < (b[i] ?? 0);
  return false;
}
export const RULES = 6; // the ranked rules new runs are played under (InputSeeds.CurrentRules in the mod)

/** An error with the status code the client gets. */
export class Refused extends Error {
  constructor(readonly code: number, message: string) { super(message); }
}
/** An answer for the client, its body already JSON. */
export type Answer = { status: number; body: string };

export const sha256 = (data: string | Uint8Array) => createHash("sha256").update(data).digest("hex");
export const now = () => Date.now() / 1000;

export type Settings = {
  character: string; ascension: number; gameMode: string; custom: boolean; rotating: boolean; modifiers: string[];
  seed?: string; version?: string;
};
export type Body = Record<string, unknown>;

/** What a run was registered as. */
export type Registration = {
  run: string; account: string; nonce: string; rules: number; version: string; settings: Settings | null; at: number;
};

export type LogEntry = Record<string, unknown> & { type: string; run: string; at: number };

/** A finished run's file in R2 (gzipped JSON): all anyone needs to check it. */
export type Archive = {
  run: string; secret: string; log: LogEntry[];
  /** each room's recording and the end state: file name -> base64, by the name of the replay */
  segments: Record<string, Record<string, string>>;
  save: { k: number; save: string } | null;
};
export const archiveKey = (run: string) => `runs/${run}.json.gz`;

const WORD = /^[A-Za-z0-9_]{1,64}$/;

/** What a run is registered as; it decides the boards the run counts on, whatever happens to it later. */
export function cleanSettings(s: unknown): Settings {
  if (s === undefined || s === null) throw new Refused(426, "a run is registered with its settings: update the mod");
  const kinds = { character: "string", ascension: "number", gameMode: "string", custom: "boolean", rotating: "boolean", modifiers: "object" };
  const bad = () => new Refused(400, "bad settings");
  if (typeof s !== "object" || Array.isArray(s)) throw bad();
  const v = s as Settings;
  if (Object.keys(s).length !== 6 || Object.entries(kinds).some(([k, t]) => typeof (s as Body)[k] !== t)) throw bad();
  if (!Number.isInteger(v.ascension) || v.ascension < 0 || v.ascension > 100 || !WORD.test(v.character) || !WORD.test(v.gameMode)) throw bad();
  if (!Array.isArray(v.modifiers) || v.modifiers.length > 50 || !v.modifiers.every(m => typeof m === "string" && WORD.test(m))) throw bad();
  return { character: v.character, ascension: v.ascension, gameMode: v.gameMode, custom: v.custom, rotating: v.rotating,
    modifiers: [...v.modifiers].sort() };
}
