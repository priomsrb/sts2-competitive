// A small test of the hosting plan: one Durable Object per run hands out seeds over a WebSocket that stays open while the
// object sleeps. It answers what Cloudflare's docs don't: how long seeds take, also after a sleep, from where people play.
import { DurableObject } from "cloudflare:workers";
import { createHash, createHmac, randomBytes } from "node:crypto";

const REGIONS = ["wnam", "enam", "sam", "weur", "eeur", "apac", "apac-ne", "apac-se", "oc", "afr", "me"];
const MAX_SEEDS = 1000, MAX_ROOMS = 100, MAX_MESSAGE = 64 * 1024, MAX_RESULTS = 5000;

/** Where a run stands. Kept on the connection after each seed, which survives sleep, and in the database after each room. */
type Progress = { k: number; head: string; rows: number };

export class TestRun extends DurableObject<Env> {
  private sql = this.ctx.storage.sql;
  /** New each time the object is loaded into memory, so the client can tell that it slept. */
  private boot = randomBytes(6).toString("hex");
  private secret = "";
  private colo = "";
  private at: Progress = { k: 0, head: "", rows: 0 };

  constructor(ctx: DurableObjectState, env: Env) {
    super(ctx, env);
    if (!this.tableExists()) return;
    const run = this.sql.exec<{ secret: string; colo: string; k: number; head: string; rows: number }>("SELECT * FROM run").toArray()[0];
    if (!run) return;
    this.secret = run.secret;
    this.colo = run.colo;
    this.at = { k: run.k, head: run.head, rows: run.rows };
    const room = this.sql.exec<Progress>("SELECT k, head, rows FROM rooms ORDER BY n DESC LIMIT 1").toArray()[0];
    if (room && room.k >= this.at.k) this.at = room;
    for (const ws of ctx.getWebSockets()) {
      const kept = ws.deserializeAttachment() as Progress | null;
      if (kept && kept.k >= this.at.k) this.at = kept;
    }
  }

  private tableExists() {
    return this.sql.exec("SELECT name FROM sqlite_master WHERE name = 'run'").toArray().length > 0;
  }

  private write(query: string, ...values: (string | number)[]) {
    this.at.rows += this.sql.exec(query, ...values).rowsWritten;
  }

  private save() {
    this.write("UPDATE run SET k = ?, head = ?, rows = ?", this.at.k, this.at.head, this.at.rows + 1);
  }

  async fetch(): Promise<Response> {
    if (!this.secret) {
      const colo = await where();
      // another connection may have set the run up during that request
      if (!this.secret) {
        this.colo = colo;
        this.secret = randomBytes(32).toString("hex");
        this.sql.exec("CREATE TABLE run (secret TEXT, colo TEXT, k INTEGER, head TEXT, rows INTEGER)");
        this.sql.exec("CREATE TABLE rooms (n INTEGER PRIMARY KEY, recording TEXT, k INTEGER, head TEXT, rows INTEGER)");
        this.write("INSERT INTO run VALUES (?, ?, 0, '', 0)", this.secret, this.colo);
      }
    }
    const { 0: client, 1: server } = new WebSocketPair();
    // one connection at a time: a new one takes over, as after the player's internet dropped
    for (const old of this.ctx.getWebSockets()) old.close(4000, "replaced by a newer connection");
    this.ctx.acceptWebSocket(server);
    server.serializeAttachment(this.at);
    server.send(JSON.stringify({ t: "hello", ...this.at, colo: this.colo, boot: this.boot }));
    return new Response(null, { status: 101, webSocket: client });
  }

  // Nothing here waits, so two messages can't mix.
  webSocketMessage(ws: WebSocket, message: string | ArrayBuffer) {
    if (typeof message !== "string" || message.length > MAX_MESSAGE) return ws.close(1009, "message too big");
    let m: { t?: unknown; k?: unknown; inputs?: unknown; n?: unknown; recording?: unknown };
    try { m = JSON.parse(message); } catch { return ws.close(1007, "not JSON"); }
    if (m === null || typeof m !== "object" || !this.secret) return ws.close(1008, "no such run");

    if (m.t === "seed" && typeof m.k === "number" && typeof m.inputs === "string") {
      const head = createHash("sha256").update(`${this.at.head}|${m.k}|${m.inputs}`).digest("hex");
      if (m.k !== this.at.k + 1 || m.k > MAX_SEEDS) return ws.close(1008, `expected seed ${this.at.k + 1}`);
      this.at = { ...this.at, k: m.k, head };
      ws.serializeAttachment(this.at);
      const seed = createHmac("sha256", this.secret).update(String(m.k)).digest("hex").slice(0, 16);
      return ws.send(JSON.stringify({ t: "seed", k: m.k, seed, head, boot: this.boot }));
    }
    if (m.t === "room" && Number.isInteger(m.n) && (m.n as number) > 0 && (m.n as number) <= MAX_ROOMS && typeof m.recording === "string") {
      // the progress goes in the same row as the recording, as rows written are what the free plan runs out of first
      this.write("INSERT OR REPLACE INTO rooms VALUES (?, ?, ?, ?, ?)", m.n as number, m.recording, this.at.k, this.at.head, this.at.rows + 1);
      ws.serializeAttachment(this.at);
      return ws.send(JSON.stringify({ t: "room", n: m.n, rows: this.at.rows }));
    }
    if (m.t === "finish") {
      const { rows, k } = this.at;
      ws.send(JSON.stringify({ t: "finish", k, rows }));
      ws.close(1000, "finished");
      this.secret = "";
      return this.ctx.storage.deleteAll();
    }
    ws.close(1008, "unknown message");
  }

  webSocketClose(ws: WebSocket) {
    // The connection's copy goes away with it, so keep the moves made since the last room.
    const kept = ws.deserializeAttachment() as Progress | null;
    if (this.secret && kept && kept.k === this.at.k) this.save();
  }
}

/** The Cloudflare data centre this code runs in. There's no API for it; this page is what the data centre says itself. */
async function where(): Promise<string> {
  try {
    const text = await (await fetch("https://www.cloudflare.com/cdn-cgi/trace", { signal: AbortSignal.timeout(3000) })).text();
    return /^colo=([A-Z]{3})$/m.exec(text)?.[1] ?? "?";
  } catch { return "?"; }
}

const FIELDS = ["edge", "warm", "warm95", "asleep", "slept", "naps", "connect"] as const;
type Result = Record<(typeof FIELDS)[number], number> & { region: string; colo: string; ok: number };

export class Results extends DurableObject<Env> {
  constructor(ctx: DurableObjectState, env: Env) {
    super(ctx, env);
    ctx.storage.sql.exec(`CREATE TABLE IF NOT EXISTS results (id INTEGER PRIMARY KEY, day TEXT, country TEXT, entry TEXT,
      region TEXT, colo TEXT, ok INTEGER, ${FIELDS.map(f => `${f} REAL`).join(", ")})`);
  }
  add(country: string, entry: string, r: Result): boolean {
    const sql = this.ctx.storage.sql;
    if (sql.exec<{ n: number }>("SELECT COUNT(*) n FROM results").one().n >= MAX_RESULTS) return false;
    sql.exec(`INSERT INTO results (day, country, entry, region, colo, ok, ${FIELDS.join(", ")}) VALUES (${Array(13).fill("?").join(", ")})`,
      new Date().toISOString().slice(0, 10), country, entry, r.region, r.colo, r.ok, ...FIELDS.map(f => r[f]));
    return true;
  }
  list() {
    return this.ctx.storage.sql.exec("SELECT * FROM results ORDER BY id DESC LIMIT 200").toArray();
  }
}

function readResult(b: unknown): Result | null {
  if (b === null || typeof b !== "object") return null;
  const r = b as Record<string, unknown>;
  if (!FIELDS.every(f => typeof r[f] === "number" && Number.isFinite(r[f]) && (r[f] as number) >= 0 && (r[f] as number) < 100_000)) return null;
  if (r.region !== "auto" && !REGIONS.includes(r.region as string)) return null;
  if (typeof r.colo !== "string" || !/^([A-Z]{3}|\?)$/.test(r.colo)) return null;
  return { ...(r as Result), ok: r.ok ? 1 : 0 };
}

export default {
  async fetch(request, env): Promise<Response> {
    const url = new URL(request.url);
    const entry = String(request.cf?.colo ?? "?"), country = String(request.cf?.country ?? "?");
    if (url.pathname === "/ping") return new Response(entry, { headers: { "cache-control": "no-store" } });
    if (url.pathname === "/results" && request.method === "GET") return Response.json(await env.RESULTS.getByName("all").list());

    const { success } = await env.LIMIT.limit({ key: request.headers.get("cf-connecting-ip") ?? "local" });
    if (!success) return new Response("Too many tests from here. Try again in a minute.", { status: 429 });

    if (url.pathname === "/results" && request.method === "POST") {
      const body = await request.text();
      let result: Result | null = null;
      if (body.length < 2000) try { result = readResult(JSON.parse(body)); } catch { /* not JSON */ }
      if (!result) return new Response("Bad result", { status: 400 });
      return await env.RESULTS.getByName("all").add(country, entry, result) ? new Response("Saved") : new Response("Full", { status: 507 });
    }
    if (url.pathname === "/run") {
      if (request.headers.get("upgrade") !== "websocket") return new Response("Expected a WebSocket", { status: 426 });
      const id = url.searchParams.get("id") ?? "", region = url.searchParams.get("region") ?? "auto";
      if (!/^[0-9a-f-]{36}$/.test(id) || (region !== "auto" && !REGIONS.includes(region))) return new Response("Bad request", { status: 400 });
      const options = region === "auto" ? {} : { locationHint: region as DurableObjectLocationHint };
      return env.RUNS.get(env.RUNS.idFromName(id), options).fetch(request);
    }
    return new Response("Not found", { status: 404 });
  },
} satisfies ExportedHandler<Env>;
