# Working on this repo

Ranked play for Slay the Spire 2 without cheaters: win/loss records, longest Ascension 10 streak, longest Dread streak. A game
mod plays the run, a server gives it the randomness, and a website shows the records.

**The main idea:** the server gives a new seed for each thing the player does, only after they have committed to it. So nothing
about the future is on the player's PC to read, and a finished run can be checked by replaying it.

## Where things are

| Path | What |
| --- | --- |
| `mod/RankedSpire/` | the C# mod: ranked play, recording, replaying, the test bot (`README.md`) |
| `server/` | the live server, TypeScript on Cloudflare (`README.md`) |
| `tools/seedserver.py` | the older Python server: a backup, and what most tests run against. Its first lines describe the requests |
| `tools/leaderboard.html` | the website, used by both servers |
| `tools/run.html`, `tools/runfile.js` | the page of one run (`/run?run=SEED`), and what reads the run's recordings for it, in the browser |
| `tools/gamedata.py` | the names, texts and pictures that page needs from the game, made into `play/art` |
| `tools/` | tests, launcher, verifier. Each file's first lines say how to use it |
| `worker-test/` | a small test of Cloudflare, no longer needed |
| `docs/cheat-checklist.md` | every cheat considered, and how each was tested |
| `docs/game-update-checklist.md` | what to do and test when the game updates |
| `docs/spike-determinism.md` | long notes: how the game works and why things are built this way. Search it, don't read it through |
| `TODO.md` | what is left |

Not in git, only on the main PC: `game-ref/` (pinned copies of the game), `decompiled/` (its code, for reading), `play/` (the
owner's ranked profile, account key, server secrets and pictures from the game).

## Rules

- **Test games never touch Steam.** Always start them with `--force-steam=off` and their own `APPDATA`, as the tools do. A
  separate `APPDATA` alone isn't enough: a test bot's data once reached the owner's Steam Cloud. Never write to Steam's
  `userdata` folder.
- **Never commit** `game-ref/`, `decompiled/` or `play/`: they hold Mega Crit's code and art, and secrets. Never print the files
  `play/cloud/admin.txt`, `play/server/secret.txt` or any `account.pem`. Look for secrets before each commit.
- **Leave the owner's game alone.** They play from `game-ref/v0.115.0`. Don't stop it, and don't replace the mod while it is open.
  Ask before changing the game Steam installed.
- **Test games are silent, and headless where possible:** `--mute`, `--headless`. Stop only processes you started.
- **The live server holds real records.** Test against a local one. Remove any test run made there by its exact ID.
- **Both servers follow the same rules.** Change `tools/seedserver.py` and `server/src/` together; most tests run on both.
- **A mod change that alters how runs are played or judged** needs a new number in `InputSeeds.CurrentRules`, and older runs must
  still be judged by the rules they were played under.
- **Other agents may be working in this folder at the same time.** Commit only your own files, by name (`git commit FILE...`, never
  `-a`). Look at `git status` before updating the live server: `npm run deploy` sends whatever is in the folder, finished or not.
  If anything there isn't yours, deploy from a clean copy of the commit, with `play/art` copied in for the pictures.
- Commit each finished step and push it to `origin main`. Never force-push. The repo stays private.

## Commands

From the repo's root unless noted. The PC runs Windows.

```
dotnet build -c Release mod/RankedSpire            # build the mod
dotnet build -c Release mod/RankedSpire -p:InstallToGame=true   # and put it in game-ref/v0.115.0 (game closed)

python tools/seedserver_test.py                       # Python server, about 20 s
python tools/cloudserver_test.py -j 6                 # Cloudflare server, about 20 s (npm install in server/ first)
python tools/seedchain_test.py
node tools/runfile_test.mjs                           # the run page's reader, on the owner's runs
python tools/cheatcheck.py --game EXE --out DIR       # bots really cheat; each must be caught
python tools/eventsweep.py --game EXE --out DIR       # save and quit, and the randomness, in every event
python tools/botrun.py --game EXE --out DIR SEED      # one bot run

python tools/playranked.py                            # start the owner's ranked game
python tools/logview.py --appdata play/appdata        # watch its log

npm run check                                         # in server/: types
npm run deploy                                        # in server/: update the live server, after the tests pass
```

`EXE` should be a copy of the game made for testing, not the one the owner plays from. After a mod change run the tests it could
affect; after a change to seeds, saving or replaying run `cheatcheck.py` and `eventsweep.py` too.

## How things stand (24 December 2026)

- Live at https://sts2-ranked.priomsrb.workers.dev on Cloudflare's free plan. Game version v0.115.0, the public beta.
- **Nobody checks runs for now.** They count as soon as they finish, and anyone can download them. A tool for players to check a
  download is planned. `tools/checkruns.py` can check them by hand; a win that fails becomes a loss.
- Next for the server: one WebSocket per run instead of a request per seed (`server/README.md`, "Not yet").

## Already decided

Don't bring these up again unless something new changes them.

- No time limit on runs. One left open for good never counts as a loss. Abandoning one does.
- One ranked run at a time per account. An account is a key made on the PC, one per game profile, with no sign-up or login.
- Players go by their Steam name, which the mod sends; there is no way to pick another. Names can repeat. The account is what counts.
- Help from other people, and streak farming with several accounts, aren't worth preventing.
- As little friction for players as possible.
- The server gives out seeds, not finished random numbers. Unranked play stays as the game made it.
- No ranked daily runs: they are scored on Mega Crit's own board.

## Writing for the owner

Use plain, short sentences. Say what was tested and what wasn't.
