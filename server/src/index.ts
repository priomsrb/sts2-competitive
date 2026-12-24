// The ranked server on Cloudflare: accounts, runs, seeds, recordings, records and the website.
//
// It answers the same requests as tools/seedserver.py, whose description explains them and how accounts sign them. What is
// different: a run in progress lives in its own Durable Object (run.ts), and it doesn't check runs, as that takes the game:
// tools/checkruns.py fetches the finished ones, checks them and sends the verdicts.
//
//     GET  /download?run=RUN   a finished run's file: its log, secret and recordings (gzipped JSON)
//     GET  /about?run=RUN      whose run it is, how it went and when, for the run page
//     GET  /queue              finished runs without a verdict yet, oldest first
//     POST /verdict            {"run", "verdict"}      with X-Admin
//     POST /import             a run from another server, with X-Admin (tools/copyruns.py)
import { timingSafeEqual, randomInt } from "node:crypto";
import { archiveKey, cleanSettings, FIRST_VERSION, now, olderMod, Refused, RULES, sha256, type Answer, type Archive, type Body, type Registration } from "./common";
import { category, find, leaderboard, MIN_RUNS, profile, RANKED_MODES, type Board, type Names, type RunRow } from "./records";
export { Run } from "./run";

const SEED_CHARS = "0123456789ABCDEFGHJKLMNPQRSTUVWXYZ"; // the game's seed alphabet (SeedHelper)
const RUN = /^[0-9A-Za-z]{1,32}$/;
const NAME = /^[A-Za-z0-9_-][A-Za-z0-9 _-]{1,18}[A-Za-z0-9_-]$/;
const RUN_OPS = ["seed", "status", "finish", "abandon", "save", "segment"];
const MAX_BODY = 12 * 1024 * 1024; // a room's recording at its largest, in base64
const ROW = "run, fingerprint, version, settings, result, abandoned, finished_at, status, warnings, proven";

const json = (body: unknown, status = 200) => Response.json(body, { status, headers: { "cache-control": "no-store" } });

export default {
  async fetch(request, env): Promise<Response> {
    try {
      if (request.method === "POST") return await post(request, env);
      if (request.method === "GET" || request.method === "HEAD") return await get(request, env);
      return json({ error: "not found" }, 404);
    } catch (e) {
      if (e instanceof Refused) return json({ error: e.message }, e.code);
      console.error(e);
      return json({ error: "the server had a problem; try again" }, 503); // the game retries on a 5xx
    }
  },
} satisfies ExportedHandler<Env>;

// ---- Accounts ----

/** Checks that the account signed exactly these bytes: a P-256 key, SHA-256, a DER signature. Returns the key's fingerprint. */
async function checkSignature(account: string, signature: string, raw: Uint8Array): Promise<string> {
  try {
    const der = Buffer.from(account, "base64"), key = await crypto.subtle.importKey("spki", der, { name: "ECDSA", namedCurve: "P-256" }, true, ["verify"]);
    // One spelling per key, or one player could be several accounts.
    if (Buffer.from(await crypto.subtle.exportKey("spki", key) as ArrayBuffer).toString("base64") !== account) throw 0;
    if (!await crypto.subtle.verify({ name: "ECDSA", hash: "SHA-256" }, key, rawSignature(Buffer.from(signature, "base64")), raw)) throw 0;
    return sha256(der).slice(0, 12);
  } catch { throw new Refused(401, "bad signature"); }
}

/** A DER signature (a SEQUENCE of two INTEGERs) as the 64 bytes WebCrypto takes. */
function rawSignature(der: Buffer): Uint8Array {
  const out = new Uint8Array(64);
  if (der[0] !== 0x30 || der[1] !== der.length - 2) throw 0;
  let at = 2;
  for (const end of [32, 64]) {
    if (der[at] !== 2) throw 0;
    const size = der[at + 1];
    let value = der.subarray(at + 2, at + 2 + size);
    if (value.length !== size || !size) throw 0;
    while (value.length > 1 && value[0] === 0) value = value.subarray(1);
    if (value.length > 32) throw 0;
    out.set(value, end - value.length);
    at += 2 + size;
  }
  if (at !== der.length) throw 0;
  return out;
}

function isAdmin(request: Request, env: Env): boolean {
  const given = sha256(request.headers.get("x-admin") ?? ""), token = env.ADMIN_TOKEN;
  return Boolean(token) && timingSafeEqual(Buffer.from(given), Buffer.from(sha256(token)));
}

// ---- What the game sends ----

async function post(request: Request, env: Env): Promise<Response> {
  const op = new URL(request.url).pathname.slice(1), tool = op === "verdict" || op === "import";
  if (tool && !isAdmin(request, env)) throw new Refused(403, "for the server's own tools");
  if (!tool && !(Number(request.headers.get("content-length") ?? NaN) <= MAX_BODY)) throw new Refused(413, "request too large");
  const raw = new Uint8Array(await request.arrayBuffer());
  if (tool) {
    const body = parse(raw);
    return json(op === "verdict" ? await takeVerdict(env, body) : await takeRun(env, body));
  }
  const account = request.headers.get("x-account") ?? "";
  const fingerprint = await checkSignature(account, request.headers.get("x-signature") ?? "", raw);
  if (RUN_OPS.includes(op)) {
    // Uploads can be megabytes: only the run's object reads them whole, and it checks that this is the run they name.
    const run = /"run"\s*:\s*"([^"\\]*)"/.exec(new TextDecoder().decode(raw))?.[1] ?? "";
    if (!RUN.test(run)) throw new Refused(404, "no such run");
    return answer(await env.RUNS.getByName(run).handle(op, account, run, raw));
  }
  const body = parse(raw);
  if (body.op !== op) throw new Refused(400, "the signed op doesn't match the address");
  if (op === "register") return json(await register(env, account, fingerprint, body));
  if (op === "name") return json(await rename(env, account, fingerprint, body));
  if (op === "load") {
    const active = await activeRun(env, account);
    if (!active) throw new Refused(404, "this account has no active run");
    const loaded = await env.RUNS.getByName(active.run).handle("load", account, active.run, raw);
    // Its end is here and just not in the database yet
    if (loaded.status === 409) throw new Refused(404, "this account has no active run");
    return answer(loaded);
  }
  throw new Refused(400, `unknown op ${op.slice(0, 20)}`);
}

const answer = (a: Answer) => new Response(a.body, { status: a.status, headers: { "content-type": "application/json", "cache-control": "no-store" } });

function parse(raw: Uint8Array): Body {
  try {
    const body = JSON.parse(new TextDecoder().decode(raw));
    if (body && typeof body === "object" && !Array.isArray(body)) return body;
  } catch { /* below */ }
  throw new Refused(400, "body must be JSON");
}

type ActiveRun = { run: string; nonce: string; rules: number; version: string; settings: string | null; registered_at: number };
const activeRun = (env: Env, account: string) => env.DB.prepare(
  "SELECT run, nonce, rules, version, settings, registered_at FROM runs WHERE account = ? AND result IS NULL").bind(account).first<ActiveRun>();

async function register(env: Env, account: string, fingerprint: string, body: Body): Promise<unknown> {
  const nonce = String(body.nonce ?? "");
  if (nonce.length < 16 || nonce.length > 100 || await env.DB.prepare("SELECT 1 FROM runs WHERE nonce = ?").bind(nonce).first())
    throw new Refused(409, "need a fresh nonce");
  if ((body.rules ?? 1) !== RULES) throw new Refused(426, `new runs use ranked rules ${RULES}: update the mod`);
  const oldest = String(env.MIN_MOD);
  if (oldest && olderMod(body.mod, oldest)) throw new Refused(426, `new runs need Ranked Spire ${oldest} or newer: update the mod`);
  const version = String(body.version ?? FIRST_VERSION), versions = String(env.GAME_VERSIONS).split(",").filter(v => v);
  if (versions.length ? !versions.includes(version) : version.length > 20)
    throw new Refused(426, `no ranked runs on game version ${version.slice(0, 20)}, only on ${versions.sort().join(", ")}`);
  const settings = cleanSettings(body.settings), { mode } = category(settings);
  if (!RANKED_MODES.includes(mode)) throw new Refused(400, "only standard and Dread runs can be ranked");
  if (mode === "dread" && settings.ascension !== 10) throw new Refused(400, "Dread is always played at ascension 10");

  const active = await activeRun(env, account);
  if (active) {
    const object = env.RUNS.getByName(active.run), state = await object.state();
    if (state?.finished) await object.settle(); // over, and just not in the database yet
    else if (!state?.next && active.settings === JSON.stringify(settings) && active.version === version) {
      // Its answer was lost on the way, or it was never played: no seed is out yet, so it can start now. Only for the same
      // settings: else a player could see a run's seed and then pick the character for it.
      const commitment = await object.start({ ...active, account, settings, at: active.registered_at });
      return { run: active.run, commitment, rules: active.rules };
    } else throw new Refused(409, `this account already has an active run (${active.run})`);
  }
  const run = Array.from({ length: 12 }, () => SEED_CHARS[randomInt(SEED_CHARS.length)]).join(""), at = now();
  try {
    await env.DB.prepare("INSERT INTO runs (run, account, fingerprint, nonce, rules, version, settings, registered_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?)")
      .bind(run, account, fingerprint, nonce, RULES, version, JSON.stringify(settings), at).run();
  } catch (e) {
    if (!/UNIQUE/.test(String(e))) throw e;
    const other = await activeRun(env, account); // two at once: the other one won
    throw new Refused(409, other ? `this account already has an active run (${other.run})` : "need a fresh nonce");
  }
  return { run, commitment: await env.RUNS.getByName(run).start({ run, account, nonce, rules: RULES, version, settings, at }), rules: RULES };
}

async function rename(env: Env, account: string, fingerprint: string, body: Body): Promise<unknown> {
  const name = String(body.name ?? "").trim().split(/\s+/).join(" ");
  if (!NAME.test(name)) throw new Refused(400, "a name is 3 to 20 letters, digits, spaces, _ or -");
  try {
    await env.DB.prepare(`INSERT INTO players (account, fingerprint, name, name_key) VALUES (?1, ?2, ?3, ?4)
      ON CONFLICT (account) DO UPDATE SET name = ?3, name_key = ?4`).bind(account, fingerprint, name, name.toLowerCase()).run();
  } catch (e) {
    if (/UNIQUE/.test(String(e))) throw new Refused(409, "that name is taken");
    throw e;
  }
  return { name, account: fingerprint };
}

// ---- What the server's own tools send ----

async function takeVerdict(env: Env, body: Body): Promise<unknown> {
  const { run, verdict: v } = body as { run: string; verdict: { status: string; warnings?: unknown[]; settings?: unknown } };
  if (typeof v?.status !== "string") throw new Refused(400, "no verdict");
  const done = await env.DB.prepare("UPDATE runs SET status = ?, verdict = ?, warnings = ?, proven = ? WHERE run = ? AND result IS NOT NULL")
    .bind(v.status, JSON.stringify(v), v.warnings?.length ? JSON.stringify(v.warnings) : null, v.settings ? JSON.stringify(v.settings) : null, run).run();
  if (done.meta.changes !== 1) throw new Refused(404, "no such finished run");
  return { run, status: v.status };
}

/** {"names": [[account, name]]} or {"archive": <a run's file>, "verdict": <if it has one>} */
async function takeRun(env: Env, body: Body): Promise<unknown> {
  if (Array.isArray(body.names)) {
    for (const [account, name] of body.names as [string, string][]) await rename(env, account, sha256(Buffer.from(account, "base64")).slice(0, 12), { name });
    return { names: body.names.length };
  }
  const archive = body.archive as Archive, e = archive.log.find(e => e.type === "register") as unknown as Registration;
  const r: Registration = { run: e.run, account: e.account, nonce: e.nonce, rules: e.rules ?? 1, version: e.version ?? FIRST_VERSION, settings: e.settings ?? null, at: e.at ?? 0 };
  if (await env.DB.prepare("SELECT 1 FROM runs WHERE run = ?").bind(r.run).first()) throw new Refused(409, `${r.run} is already here`);
  await env.DB.prepare("INSERT INTO runs (run, account, fingerprint, nonce, rules, version, settings, registered_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?)")
    .bind(r.run, r.account, sha256(Buffer.from(r.account, "base64")).slice(0, 12), r.nonce, r.rules, r.version, r.settings && JSON.stringify(r.settings), r.at).run();
  await env.RUNS.getByName(r.run).take(r, archive);
  if (body.verdict) await takeVerdict(env, { run: r.run, verdict: body.verdict });
  return { run: r.run };
}

// ---- What anyone can look at ----

async function names(env: Env): Promise<Names> {
  const { results } = await env.DB.prepare("SELECT fingerprint, name FROM players").all<{ fingerprint: string; name: string }>();
  return new Map(results.map(r => [r.fingerprint, r.name]));
}

async function about(env: Env, run: string): Promise<unknown> {
  const r = RUN.test(run) ? await env.DB.prepare(`SELECT r.fingerprint, p.name, r.version, r.settings, r.result, r.abandoned, r.registered_at, r.finished_at, r.status
    FROM runs r LEFT JOIN players p ON p.account = r.account WHERE r.run = ?`).bind(run).first<{ fingerprint: string; name: string | null; version: string;
      settings: string | null; result: string | null; abandoned: number; registered_at: number; finished_at: number | null; status: string | null }>() : null;
  if (!r) throw new Refused(404, "no such run");
  return { run, account: r.fingerprint, name: r.name, version: r.version, settings: r.settings && JSON.parse(r.settings), result: r.result ?? "active",
    abandoned: Boolean(r.abandoned), verdict: r.status ?? (r.result ? "pending" : "active"), startedAt: r.registered_at, finishedAt: r.finished_at };
}

async function archive(env: Env, run: string): Promise<Archive | null> {
  const file = await env.FILES.get(archiveKey(run));
  return file && new Response(file.body.pipeThrough(new DecompressionStream("gzip"))).json();
}

async function get(request: Request, env: Env): Promise<Response> {
  const url = new URL(request.url), q = (name: string) => url.searchParams.get(name) ?? "", run = q("run");
  const board: Board = { character: q("character"), ascension: q("ascension"), mode: q("mode"), version: q("version") };
  switch (url.pathname) {
    case "/leaderboard": {
      const least = q("min_runs") || String(MIN_RUNS);
      if (!/^\d{1,6}$/.test(least)) throw new Refused(400, "min_runs must be a number");
      const { results } = await env.DB.prepare(`SELECT ${ROW} FROM runs WHERE result IS NOT NULL ORDER BY n`).all<RunRow>();
      return json(leaderboard(results, await names(env), board, Number(least)));
    }
    case "/profile": {
      // everyone's finished runs, for the ranks, and all of this player's
      const { results } = await env.DB.prepare(`SELECT ${ROW} FROM runs WHERE result IS NOT NULL OR fingerprint = ? ORDER BY n`).bind(q("account")).all<RunRow>();
      return json(profile(results, await names(env), q("account"), board));
    }
    case "/players": {
      if (!q("q").trim()) return json([]);
      const { results } = await env.DB.prepare("SELECT DISTINCT fingerprint FROM runs").all<{ fingerprint: string }>();
      return json(find(await names(env), results.map(r => r.fingerprint), q("q")));
    }
    case "/runs": {
      const { results } = await env.DB.prepare(`SELECT ${ROW}, seeds FROM runs ORDER BY n`).all<RunRow & { seeds: number | null }>();
      return json(Object.fromEntries(results.map(r => [r.run, { account: r.fingerprint, seeds: r.seeds, result: r.result ?? "active",
        verdict: r.status ?? (r.result ? "pending" : "active"), ...(r.warnings ? { warnings: JSON.parse(r.warnings).length } : {}) }])));
    }
    case "/queue": {
      const { results } = await env.DB.prepare(`SELECT run, fingerprint AS account, version, status FROM runs
        WHERE result IS NOT NULL AND (status IS NULL OR status = 'verifying') ORDER BY finished_at`).all();
      return json(results);
    }
  }
  if (url.pathname === "/about") return json(await about(env, run));
  if (!["/verdict", "/log", "/secret", "/download"].includes(url.pathname)) throw new Refused(404, "not found");
  const row = RUN.test(run) ? await env.DB.prepare("SELECT result, verdict FROM runs WHERE run = ?").bind(run).first<{ result: string | null; verdict: string | null }>() : null;
  switch (url.pathname) {
    case "/verdict":
      return json(!row ? { status: "no such run" } : row.verdict ? JSON.parse(row.verdict) : { status: row.result ? "pending" : "active" });
    case "/log":
      return json(!row ? [] : row.result ? (await archive(env, run))!.log : await env.RUNS.getByName(run).log());
    case "/secret":
      if (!row) throw new Refused(404, "no such run");
      if (row.result) return json({ secret: (await archive(env, run))!.secret });
      if (!isAdmin(request, env)) throw new Refused(403, "the secret is revealed when the run is finished");
      return json({ secret: await env.RUNS.getByName(run).secret() });
    default: {
      if (!row) throw new Refused(404, "no such run");
      const file = row.result && await env.FILES.get(archiveKey(run));
      if (!file) throw new Refused(403, "a run can be downloaded once it is finished");
      return new Response(file.body, { headers: { "content-type": "application/gzip", "content-disposition": `attachment; filename="${run}.json.gz"` } });
    }
  }
}
