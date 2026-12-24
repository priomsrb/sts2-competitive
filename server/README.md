# Ranked server

The ranked server for Cloudflare. It answers the same requests as `tools/seedserver.py`, whose first lines describe them, so the
mod works with either.

| Part | What it does | Where |
| --- | --- | --- |
| Worker | checks each request's signature, passes it on, and serves the records | `src/index.ts`, `src/records.ts` |
| Durable Object, one per run | the run's secret, seeds, save and recordings while it is played | `src/run.ts` |
| D1 | players, and every run's settings, result and verdict | `migrations/` |
| R2 | each finished run as one file | |
| Website | `tools/leaderboard.html` and `tools/run.html`, put together with their pictures by `assets.mjs` | `public/` (made, not kept in git) |

When a run ends, its object writes the file to R2, then the result to D1, and only then deletes its own copy. If any of that
fails, an alarm tries again until it works.

**Nobody checks runs for now** (since 24 December 2026). A run counts as soon as it is finished, as what the player's game said it
was, and anyone can download it from the player's page. The file holds all that's needed to check it later. The plan is a tool
players can run on a downloaded file.

Checking takes the game. `tools/checkruns.py` does it on a PC with a pinned copy: it fetches the finished runs without a verdict,
checks them and sends the verdicts with the admin token. A win that fails becomes a loss.

## On this PC

    npm install
    echo ADMIN_TOKEN=something> .dev.vars
    npm run dev                                 # http://127.0.0.1:8771, data in .wrangler/
    npm run check                               # types
    python ../tools/cloudserver_test.py         # its tests, some shared with seedserver.py

Other tools for it: `tools/copyruns.py` copies the runs of a `seedserver.py`, then compares both servers' pages.
`tools/badnetwork.py` stands in front of it with lag, lost seeds and outages. `tools/cheatcheck.py` and `tools/eventsweep.py` take
`--server`.

## On Cloudflare

Live since 24 December 2026 at https://sts2-ranked.priomsrb.workers.dev, on the free plan. To update it, run the tests, then:

    npm exec -c "wrangler d1 migrations apply DB --remote"      # only after adding a migration
    npm run deploy

The admin token is `play/cloud/admin.txt` on the PC that deployed it (not in git). To check every finished run so far:

    python tools/checkruns.py https://sts2-ranked.priomsrb.workers.dev --admin-token-file play/cloud/admin.txt --game game-ref/v0.115.0/SlayTheSpire2.exe --once

A new seed takes 48 ms (95% under 60 ms); 15 ms of that is saving it. For its first minutes a new address
sometimes answers with Cloudflare's own 404 page ("error code: 1042"); the mod tries again.

## Not yet

- **Seeds are one web request and one database row each.** That is about 1,000 rows a run, so the free plan's 100,000 a day last
  for about 100 runs. One WebSocket per run, with the inputs written once per room, brings it to about 60.
- **Boards read every finished run** each time. Fine for thousands; keep running totals, or cache, before there are many more.
- **The free plan may count every message as a request**, not 20 as one. If so, one WebSocket per run still means only about
  120 runs a day there; on the paid plan it doesn't matter.
- **No limits on how often someone may ask**, and no backups outside Cloudflare.
