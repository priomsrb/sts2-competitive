import { DurableObject } from "cloudflare:workers";
import { createHmac, randomBytes } from "node:crypto";
import { archiveKey, now, Refused, sha256, type Answer, type Archive, type Body, type LogEntry, type Registration } from "./common";

const SEGMENT_NAME = /^\d{3}_(act\d_floor\d\d|end)\.mcr$/;
// An honest run has some 60 rooms, and one more for each quit. A run with more has lost.
const MAX_ROOMS = 300;
// The biggest real room and run were 4 MB each. The whole run is in memory at once at its end, and an object has 128 MB.
const MAX_SEGMENT_BYTES = 8 * 1024 * 1024, MAX_RUN_BYTES = 12 * 1024 * 1024;
const MAX_INPUT = 10_000;
const PART = 1_500_000; // a database row holds 2 MB at least
const WAIT_MS = 10_000;

type Meta = Registration & { secret: string; commitment: string; result: string | null; abandoned: number; finished_at: number | null };

/**
 * One run in progress. It holds the run's secret, gives out its seeds in order and keeps its save and recordings. When the
 * run ends, all of it goes to R2 as one file and the result to the database, and this empties itself.
 */
export class Run extends DurableObject<Env> {
  private sql = this.ctx.storage.sql;
  private meta: Meta | null = null;
  private next = 0;
  private waiting = new Set<() => void>();
  private settling: Promise<void> | null = null;

  constructor(ctx: DurableObjectState, env: Env) {
    super(ctx, env);
    if (!this.sql.exec("SELECT 1 FROM sqlite_master WHERE name = 'meta'").toArray().length) return;
    const row = this.sql.exec<{ json: string }>("SELECT json FROM meta").toArray()[0];
    if (!row) return;
    this.meta = JSON.parse(row.json);
    this.next = this.sql.exec<{ next: number }>("SELECT COALESCE(MAX(k) + 1, 0) next FROM seeds").one().next;
  }

  // ---- Called by the Worker ----

  /** Sets the run up. Doing it again changes nothing. Returns the commitment to its secret. */
  start(r: Registration, secret?: string): string {
    if (this.meta) return this.meta.commitment;
    secret ??= randomBytes(32).toString("hex");
    const meta: Meta = { ...r, secret, commitment: sha256(secret), result: null, abandoned: 0, finished_at: null };
    this.sql.exec("CREATE TABLE IF NOT EXISTS seeds (k INTEGER PRIMARY KEY, input TEXT NOT NULL, at REAL NOT NULL)");
    this.sql.exec("CREATE TABLE IF NOT EXISTS refused (n INTEGER PRIMARY KEY, k INTEGER NOT NULL, input TEXT NOT NULL, at REAL NOT NULL)");
    this.sql.exec("CREATE TABLE IF NOT EXISTS save (id INTEGER PRIMARY KEY, k INTEGER NOT NULL, save TEXT NOT NULL)");
    // a segment's files as one JSON text, cut into parts that fit a row
    this.sql.exec("CREATE TABLE IF NOT EXISTS segments (name TEXT, part INTEGER, text TEXT NOT NULL, bytes INTEGER NOT NULL, PRIMARY KEY (name, part)) WITHOUT ROWID");
    this.sql.exec("CREATE TABLE IF NOT EXISTS meta (id INTEGER PRIMARY KEY, json TEXT NOT NULL)");
    this.sql.exec("INSERT INTO meta VALUES (1, ?)", JSON.stringify(meta));
    this.meta = meta;
    return meta.commitment;
  }

  /** Where the run stands; null if it was never set up, or is over and put away. */
  state(): { next: number; finished: boolean } | null {
    return this.meta && { next: this.next, finished: this.meta.result !== null };
  }

  /** A signed request about this run. */
  async handle(op: string, account: string, run: string, raw: Uint8Array): Promise<Answer> {
    try {
      let body: Body;
      try { body = JSON.parse(new TextDecoder().decode(raw)); } catch { throw new Refused(400, "body must be JSON"); }
      if (body?.op !== op) throw new Refused(400, "the signed op doesn't match the address");
      if (op !== "load" && body.run !== run) throw new Refused(400, "the request names two runs");
      return { status: 200, body: JSON.stringify(await this.answer(op, account, run, body)) };
    } catch (e) {
      if (e instanceof Refused) return { status: e.code, body: JSON.stringify({ error: e.message }) };
      throw e;
    }
  }

  log(): LogEntry[] {
    const m = this.meta;
    if (!m) return [];
    const { run } = m;
    const entries: LogEntry[] = [
      ...this.sql.exec<{ k: number; input: string; at: number }>("SELECT k, input, at FROM seeds ORDER BY k").toArray().map(e => ({ type: "seed", run, ...e })),
      ...this.sql.exec<{ k: number; input: string; at: number }>("SELECT k, input, at FROM refused ORDER BY n").toArray().map(e => ({ type: "refused", run, ...e })),
    ];
    entries.sort((a, b) => a.at - b.at);
    entries.unshift({ type: "register", run, account: m.account, nonce: m.nonce, rules: m.rules, version: m.version,
      ...(m.settings ? { settings: m.settings } : {}), commitment: m.commitment, at: m.at });
    if (m.result) entries.push({ type: "finish", run, result: m.result, ...(m.abandoned ? { abandoned: true } : {}), seeds: this.next, at: m.finished_at! });
    return entries;
  }

  secret(): string | null { return this.meta?.secret ?? null; }

  /** Takes over a run from another server, as its file would be. */
  async take(r: Registration, a: Archive): Promise<void> {
    if (this.meta) throw new Error("this run is already here");
    this.start(r, a.secret);
    for (const e of a.log) {
      if (e.type === "seed") this.sql.exec("INSERT INTO seeds VALUES (?, ?, ?)", e.k as number, (e.input as string) ?? "", e.at ?? 0);
      if (e.type === "refused") this.sql.exec("INSERT INTO refused (k, input, at) VALUES (?, ?, ?)", e.k as number, e.input as string, e.at ?? 0);
      if (e.type === "seed") this.next = Math.max(this.next, (e.k as number) + 1);
    }
    for (const [name, files] of Object.entries(a.segments)) this.keepSegment(name, files, 0);
    if (a.save) this.sql.exec("INSERT INTO save VALUES (1, ?, ?)", a.save.k, a.save.save);
    const end = a.log.find(e => e.type === "finish");
    if (end) {
      this.finish(end.result as string, Boolean(end.abandoned), end.at ?? 0);
      await this.settle();
    }
  }

  // ---- The run's requests ----

  /** Nothing may wait between checking the run's state and changing it: other requests come in meanwhile. */
  private async answer(op: string, account: string, run: string, body: Body): Promise<unknown> {
    if (op === "status") {
      const m = this.meta;
      if (!m) {
        const past = await this.past(run);
        if (!past || past.account !== account) throw new Refused(404, "no such run for this account");
        return { next: past.seeds, active: false, rules: past.rules };
      }
      if (m.account !== account) throw new Refused(404, "no such run for this account");
      return { next: this.next, active: m.result === null, rules: m.rules };
    }
    if (!this.meta) {
      const past = await this.past(run);
      if (!past) throw new Refused(404, "no such run");
      if (past.account !== account) throw new Refused(403, "this run belongs to another account");
      throw new Refused(409, "this run is finished");
    }
    const m = this.own(account);
    switch (op) {
      case "load": return this.load(m);
      case "seed": return this.seed(account, body);
      case "save": return this.save(body);
      case "segment": return this.segment(body);
      case "abandon":
        this.finish("loss", true);
        await this.settleSoon();
        return { secret: m.secret };
      case "finish": {
        await this.turn(body.k);
        this.own(account);
        if (body.result !== "win" && body.result !== "loss") throw new Refused(400, "result must be win or loss");
        this.finish(body.result, false);
        await this.settleSoon();
        return { secret: m.secret };
      }
    }
    throw new Refused(400, `unknown op ${op}`);
  }

  private own(account: string): Meta {
    if (!this.meta) throw new Refused(409, "this run is finished");
    if (this.meta.account !== account) throw new Refused(403, "this run belongs to another account");
    if (this.meta.result !== null) throw new Refused(409, "this run is finished");
    return this.meta;
  }

  /** A run that is over and was put away. */
  private past(run: string) {
    return this.env.DB.prepare("SELECT account, seeds, rules, result FROM runs WHERE run = ? AND result IS NOT NULL").bind(run)
      .first<{ account: string; seeds: number; rules: number; result: string }>();
  }

  /** Seed k: HMAC-SHA256(secret, "RUN|k"), the first 8 bytes read little-endian (InputSeeds.Derive in the mod). */
  private derive(k: number): string {
    return createHmac("sha256", this.meta!.secret).update(`${this.meta!.run}|${k}`).digest().readBigUInt64LE(0).toString(16).padStart(16, "0");
  }

  /** Requests numbered ahead of the next k wait for the earlier ones, which are on their way. */
  private async turn(k: unknown): Promise<void> {
    if (!Number.isInteger(k) || (k as number) < this.next) throw new Refused(409, `k ${k} is not next (next is ${this.next}): already used`);
    const until = Date.now() + WAIT_MS;
    while (this.next < (k as number)) {
      const left = until - Date.now();
      if (left <= 0) throw new Refused(503, `k ${k} is not next (next is ${this.next}) and the earlier ones haven't come yet`);
      await new Promise<void>(resolve => {
        const wake = () => { clearTimeout(timer); this.waiting.delete(wake); resolve(); };
        const timer = setTimeout(wake, left);
        this.waiting.add(wake);
      });
    }
  }

  private wake() { for (const w of [...this.waiting]) w(); }

  private async seed(account: string, body: Body): Promise<unknown> {
    const k = body.k as number, input = String(body.input ?? "");
    if (Number.isInteger(k) && k >= 0 && k < this.next) {
      // A retry: the client asked for this seed before but never got the answer. The same input gets the same seed again;
      // it learns nothing it wasn't already given. A different input for a used k is refused: its seed is out.
      const [before] = this.sql.exec<{ input: string }>("SELECT input FROM seeds WHERE k = ?", k).toArray();
      if (before?.input !== input) {
        if (this.sql.exec<{ n: number }>("SELECT COUNT(*) n FROM refused").one().n < 10) // worth a look: a changed game, or a bug in ours
          this.sql.exec("INSERT INTO refused (k, input, at) VALUES (?, ?, ?)", k, input.slice(0, 200), now());
        throw new Refused(409, `k ${k} was already used, for another input`);
      }
      return { k, seed: this.derive(k) };
    }
    if (input.length > MAX_INPUT) throw new Refused(413, "input too large");
    await this.turn(k);
    this.own(account);
    if (k !== this.next) throw new Refused(409, `k ${k} is not next (next is ${this.next}): already used`);
    this.sql.exec("INSERT INTO seeds VALUES (?, ?, ?)", k, input, now());
    this.next = k + 1;
    this.wake();
    return { k, seed: this.derive(k) };
  }

  private save(body: Body): unknown {
    const k = body.k as number, save = String(body.save ?? "");
    if (!Number.isInteger(k) || k > this.next) throw new Refused(409, `a save at seed ${k} is ahead of the run (next is ${this.next})`);
    if (save.length > PART) throw new Refused(413, "save too large");
    const [kept] = this.sql.exec<{ k: number }>("SELECT k FROM save").toArray();
    if (kept && kept.k > k) throw new Refused(409, "an older save than the one kept");
    this.sql.exec("INSERT OR REPLACE INTO save VALUES (1, ?, ?)", k, save);
    return { kept: k };
  }

  private load(m: Meta): unknown {
    const [kept] = this.sql.exec<{ k: number; save: string }>("SELECT k, save FROM save").toArray();
    if (!kept) throw new Refused(404, "no save for the active run yet");
    // The seed in effect when the save was written (the client was given it then): Continue resumes from it, so the room is
    // entered exactly as before; every later input still gets a new seed. And every seed handed out since the save, with
    // the inputs it was logged for: Continue during a fight plays those again, so it resumes exactly where the player quit.
    const at = kept.k - 1;
    const since = this.sql.exec<{ k: number; input: string }>("SELECT k, input FROM seeds WHERE k > ? ORDER BY k", at).toArray()
      .map(e => ({ k: e.k, seed: this.derive(e.k), input: e.input }));
    // The room the player quit in, as last sent, for a Continue on a machine without its own copy.
    const [last] = this.sql.exec<{ name: string }>("SELECT name FROM segments WHERE name NOT LIKE '%~_end.mcr' ESCAPE '~' ORDER BY name DESC LIMIT 1").toArray();
    const files = last && Object.entries(this.segmentFiles(last.name)).filter(([f]) => f === last.name || f === `${last.name}.inputs.json`);
    return { run: m.run, rules: m.rules, ...kept, seedAtSave: at >= 0 ? this.derive(at) : null, since,
      ...(last ? { lastSegment: { name: last.name, files: Object.fromEntries(files!) } } : {}) };
  }

  private segment(body: Body): unknown {
    const name = String(body.name ?? ""), files = body.files as Record<string, string>;
    if (!SEGMENT_NAME.test(name)) throw new Refused(400, "not a segment name");
    if (typeof files !== "object" || files === null || Array.isArray(files) || !Object.hasOwn(files, name)) throw new Refused(400, "files must hold the segment's replay");
    const allowed = [name, `${name}.inputs.json`, `${name}.events.json`];
    if (!Object.keys(files).every(f => allowed.includes(f))) throw new Refused(400, `only ${allowed.join(", ")}`);
    let bytes = 0;
    for (const data of Object.values(files)) {
      if (typeof data !== "string" || data.length % 4 !== 0 || !/^[A-Za-z0-9+/]*={0,2}$/.test(data)) throw new Refused(400, "files must be base64");
      bytes += data.length / 4 * 3;
    }
    if (bytes > MAX_SEGMENT_BYTES) throw new Refused(413, "segment too large");
    if (this.sql.exec("SELECT 1 FROM segments WHERE name = ?", name).toArray().length) throw new Refused(409, `${name} was already sent`);
    // The end is always taken: it is what makes the run a loss.
    if (!name.endsWith("_end.mcr")) {
      const had = this.sql.exec<{ rooms: number; bytes: number }>("SELECT COUNT(*) rooms, COALESCE(SUM(bytes), 0) bytes FROM segments WHERE part = 0").one();
      if (had.rooms > MAX_ROOMS) throw new Refused(413, `a run has at most ${MAX_ROOMS} rooms`); // and won't verify
      if (had.bytes + bytes > MAX_RUN_BYTES) throw new Refused(413, "the run's recordings are too large");
    }
    this.keepSegment(name, files, bytes);
    return { kept: name };
  }

  /** @param bytes the segment's size, kept with its first part */
  private keepSegment(name: string, files: Record<string, string>, bytes: number) {
    const text = JSON.stringify(files);
    for (let part = 0; part * PART < text.length; part++)
      this.sql.exec("INSERT INTO segments VALUES (?, ?, ?, ?)", name, part, text.slice(part * PART, (part + 1) * PART), part ? 0 : bytes);
  }

  private segmentFiles(name: string): Record<string, string> {
    return JSON.parse(this.sql.exec<{ text: string }>("SELECT text FROM segments WHERE name = ? ORDER BY part", name).toArray().map(p => p.text).join(""));
  }

  // ---- The end ----

  private finish(result: string, abandoned: boolean, at = now()) {
    // In one go with the alarm, so that a run that is over always gets put away, whatever breaks from here on.
    this.ctx.storage.setAlarm(Date.now() + 30_000);
    this.meta = { ...this.meta!, result, abandoned: abandoned ? 1 : 0, finished_at: at };
    this.sql.exec("UPDATE meta SET json = ?", JSON.stringify(this.meta));
    this.wake();
  }

  private async settleSoon() {
    try { await this.settle(); } catch (e) { console.error("couldn't put the run away yet; the alarm tries again", e); }
  }

  /** Puts a finished run away: its file to R2, then its result to the database, and only then is it deleted here. */
  settle(): Promise<void> {
    return this.settling ??= this.putAway().finally(() => { this.settling = null; });
  }

  private async putAway() {
    const m = this.meta;
    if (!m || m.result === null) return;
    const names = this.sql.exec<{ name: string }>("SELECT name FROM segments WHERE part = 0 ORDER BY name").toArray().map(r => r.name);
    const [save] = this.sql.exec<{ k: number; save: string }>("SELECT k, save FROM save").toArray();
    const archive: Archive = { run: m.run, secret: m.secret, log: this.log(), segments: Object.fromEntries(names.map(n => [n, this.segmentFiles(n)])), save: save ?? null };
    const zipped = await new Response(new Blob([JSON.stringify(archive)]).stream().pipeThrough(new CompressionStream("gzip"))).arrayBuffer();
    await this.env.FILES.put(archiveKey(m.run), zipped, { httpMetadata: { contentType: "application/gzip" } });
    const done = await this.env.DB.prepare("UPDATE runs SET result = ?, abandoned = ?, seeds = ?, finished_at = ? WHERE run = ?")
      .bind(m.result, m.abandoned, this.next, m.finished_at, m.run).run();
    if (done.meta.changes !== 1) throw new Error(`run ${m.run} isn't in the database`);
    await this.ctx.storage.deleteAlarm();
    await this.ctx.storage.deleteAll();
    this.meta = null;
    this.next = 0;
  }

  async alarm() {
    try { await this.settle(); } catch (e) {
      console.error("couldn't put the run away; trying again in a minute", e);
      await this.ctx.storage.setAlarm(Date.now() + 60_000);
    }
  }
}
