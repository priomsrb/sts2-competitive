// Plays a pretend run against the Worker and times it. Used by the page and by measure.mjs.
export const wait = ms => new Promise(r => setTimeout(r, ms));
export const quantile = (list, q) => { const s = [...list].sort((a, b) => a - b); return s.length ? s[Math.min(s.length - 1, Math.floor(q * s.length))] : 0; };
export const median = list => quantile(list, 0.5);
const round = n => Math.round(n * 10) / 10;

async function sha256(text) {
  const bytes = new Uint8Array(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text)));
  return [...bytes].map(b => b.toString(16).padStart(2, "0")).join("");
}

export class Run {
  constructor(base, region = "auto", id = crypto.randomUUID()) {
    Object.assign(this, { base, region, id, k: 0, head: "", boot: "", slept: 0, problems: [] });
  }
  async connect() {
    const from = performance.now();
    const url = new URL(`run?id=${this.id}&region=${this.region}`, this.base);
    url.protocol = url.protocol.replace("http", "ws");
    this.ws = new WebSocket(url);
    const hello = await this.next(true);
    if (hello.k !== this.k || hello.head !== this.head) this.problems.push(`it came back at seed ${hello.k}, not ${this.k}`);
    this.colo = hello.colo;
    this.boot = hello.boot;
    return performance.now() - from;
  }
  next() {
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => done(reject, new Error("no answer for 30 seconds")), 30_000);
      const message = e => done(resolve, JSON.parse(e.data));
      const close = e => done(reject, new Error(`connection closed (${e.code}) ${e.reason}`));
      const done = (f, v) => { clearTimeout(timer); this.ws.removeEventListener("message", message); this.ws.removeEventListener("close", close); f(v); };
      this.ws.addEventListener("message", message);
      this.ws.addEventListener("close", close);
    });
  }
  ask(m) { const answer = this.next(); this.ws.send(JSON.stringify(m)); return answer; }
  /** Asks for the next seed: how long it took, and whether the object had to be loaded again first. */
  async seed() {
    const k = this.k + 1, inputs = `play card ${k} on enemy 1`;
    const head = await sha256(`${this.head}|${k}|${inputs}`);
    const from = performance.now();
    const a = await this.ask({ t: "seed", k, inputs });
    const ms = performance.now() - from, woke = a.boot !== this.boot;
    if (a.k !== k || a.head !== head) this.problems.push(`its record of the moves is wrong at seed ${k}`);
    Object.assign(this, { k, head, boot: a.boot });
    if (woke) this.slept++;
    return { ms, woke };
  }
  room(n, size = 13_000) { return this.ask({ t: "room", n, recording: "x".repeat(size) }); }
  finish() { return this.ask({ t: "finish" }); }
  async close() {
    const closed = new Promise(r => this.ws.addEventListener("close", r, { once: true }));
    this.ws.close(1000);
    await Promise.race([closed, wait(3000)]);
  }
}

/** The short test, about a minute and a half: seeds in a row, seeds after quiet spells, then a quit and a resume. */
export async function shortTest(base, region = "auto", say = () => {}, naps = 4) {
  const edges = [];
  for (let i = 0; i < 6; i++) { const from = performance.now(); await (await fetch(new URL("ping", base), { cache: "no-store" })).text(); edges.push(performance.now() - from); }
  const run = new Run(base, region), warm = [], asleep = [];
  say("Starting a run", 0.03);
  const connect = await run.connect();
  for (let i = 0; i < 30; i++) { warm.push((await run.seed()).ms); say("Asking for seeds", 0.03 + i / 300); await wait(250); }
  await run.room(1);
  for (let i = 0; i < naps; i++) {
    for (let s = 0; s < 15; s++) { say(`Letting it fall asleep (${i + 1} of ${naps})`, 0.14 + 0.8 * (i + s / 15) / naps); await wait(1000); }
    const { ms, woke } = await run.seed();
    if (woke) asleep.push(ms);
  }
  say("Quitting and resuming", 0.96);
  const slept = run.slept;
  await run.close();
  await run.connect();
  await run.seed();
  const end = await run.finish();
  return { region, colo: run.colo, edge: round(median(edges.slice(1))), warm: round(median(warm)), warm95: round(quantile(warm, 0.95)),
    asleep: round(median(asleep)), slept, naps, connect: round(connect), ok: run.problems.length === 0, problems: run.problems, rows: end.rows };
}
