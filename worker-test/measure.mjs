// node measure.mjs URL                      the short test, with the object wherever Cloudflare puts it
// node measure.mjs URL oc,apac-ne,weur ...  the same with the object in each of these regions
// node measure.mjs URL --hour [--minutes N] a whole run's worth of seeds at a player's pace; then compare the dashboard's usage
import { Run, shortTest, wait, median, quantile } from "./public/run.js";

const [base, ...rest] = process.argv.slice(2);
if (!base) { console.error("Usage: node measure.mjs URL [regions | --hour [--minutes N]]"); process.exit(2); }

if (rest.includes("--hour")) {
  const at = rest.indexOf("--minutes"), minutes = at < 0 ? 60 : Number(rest[at + 1]);
  const seeds = 800, rooms = 50, gap = minutes * 60_000 / seeds, run = new Run(base), times = [];
  await run.connect();
  const from = performance.now();
  for (let i = 1; i <= seeds; i++) {
    // uneven, like play: mostly quick moves, now and then a long think
    await wait(gap * (i % 10 === 0 ? 5.5 : 0.5));
    times.push((await run.seed()).ms);
    if (i % (seeds / rooms) === 0) await run.room(i / (seeds / rooms));
  }
  const end = await run.finish();
  console.log(`${seeds} seeds in ${((performance.now() - from) / 60_000).toFixed(1)} min from ${run.colo}: median ${median(times).toFixed(0)} ms, ` +
    `95% under ${quantile(times, 0.95).toFixed(0)} ms, loaded again ${run.slept} times, ${end.rows} rows written`);
  console.log(run.problems.length ? `PROBLEMS: ${run.problems.join("; ")}` : "Every move was kept.");
  process.exit(run.problems.length ? 1 : 0);
}

const regions = rest[0]?.split(",") ?? ["auto"];
const started = performance.now(), stage = {};
const results = await Promise.allSettled(regions.map(r => shortTest(base, r, text => { stage[r] = text; })
  .catch(e => { throw new Error(`${e.message} after ${((performance.now() - started) / 1000).toFixed(1)} s, at "${stage[r] ?? "the first request"}"`); })));
console.log("region    object  to edge  seed  95%  after sleep  slept  rows  moves kept");
let bad = false;
results.forEach((r, i) => {
  if (r.status === "rejected") { bad = true; return console.log(`${regions[i].padEnd(9)} FAILED: ${r.reason.message}`); }
  const v = r.value; bad ||= !v.ok;
  console.log(`${v.region.padEnd(9)} ${v.colo.padEnd(6)} ${String(v.edge).padStart(6)} ${String(v.warm).padStart(6)} ${String(v.warm95).padStart(5)} ${String(v.slept ? v.asleep : "-").padStart(9)} ${`${v.slept}/${v.naps}`.padStart(8)} ${String(v.rows).padStart(5)}  ${v.ok ? "yes" : v.problems.join("; ")}`);
});
process.exit(bad ? 1 : 0);
