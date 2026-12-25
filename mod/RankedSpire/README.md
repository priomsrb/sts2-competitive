# Ranked Spire

The mod for ranked play. It was called ReplayRecorder until 24 December 2026, so older notes, logs and builds use that name.

It began as a test of whether fights replay exactly. The game already records each combat as a replay but overwrites
`replays/latest.mcr` every time. This mod copies every written replay into an archive so we can later play
many real combats back and check for checksum divergences. It doesn't change gameplay
(`affects_gameplay: false`) and only runs in single-player.

## Build and install

```powershell
dotnet build -c Release -p:InstallToGame=true
```

It builds against the pinned copy of the game in `game-ref/v0.115.0` (pass `-p:GameDir="..."` for another one) and
copies `RankedSpire.dll` and `RankedSpire.json` to that copy's `mods\RankedSpire\`.

The build only runs on the game version it was built against. On any other, or if a hook doesn't fit, the mod takes
itself out: the game plays as if it weren't there and the main menu says ranked play is off (`Compatibility.cs`).
To move to a new game version, follow part 19 of `docs/spike-determinism.md`.

The first time the game sees a mod it shows a mods warning. Mods load only after you accept it and
restart the game.

## Releasing a version

1. Raise `version` in `RankedSpire.json` and build. The mod sends that number with each new ranked run.
2. `python tools/packmod.py` makes the zip and `latest.json` in `play/mod/`. Deploying the server puts them on the website.
3. Players on an older version see "Update available" on the character select screen, with a button to the Install page (`Updates.cs`).
4. Only if the update is major or fixes something important: set `MIN_MOD` in `server/wrangler.jsonc` (`--min-mod` for
   `tools/seedserver.py`). Older versions then can't start ranked runs. Runs in progress can always be finished.

Builds from before 25 December 2026 don't send a version or show the notice; any `MIN_MOD` turns them away.

## Names

Players go by their Steam name and can't pick another one (`SteamName.cs`; `--test-steam-name=NAME` to test it). The mod
sends it once each time the game starts, if the server has another one. Without Steam an account keeps its name, or is
called Test. Nearly anything goes in a name: the server only takes out what can't be shown (`cleanName` in
`server/src/common.ts`). Several players can have the same name; the account is what counts.

## Output

Under the game's profile folder (`%APPDATA%\SlayTheSpire2\<platform>\<user id>\profileN\replays\`):

- `archive\<seed>\NNN_actA_floorFF.mcr` — one replay per combat, plus partial ones written on quit.
- `archive\index.jsonl` — one JSON line per archived replay: file, SHA-256, seed, character, ascension,
  act, floor, HP, and whether combat was still in progress when it was written.

Check the game log (`%APPDATA%\SlayTheSpire2\logs\godot.log`) for lines starting with `[RankedSpire]`.

## Checking replays

Run a copy of the game (not the one you play from, whose `mods/` DLL is locked while it runs) with:

```
SlayTheSpire2.exe --headless --replay-check="C:\path\to\replays" [--replay-timescale=8]
```

Every `.mcr` under the folder is played back and each state checksum compared with the recorded one. Results go to
`replay-check-results.json` in that folder (`ok`, `diverged`, `incomplete` or `error` per fight), then the game
quits. All saves are blocked while the check runs.

Options:

- `--replay-fast=light` checks rooms without building any screen, about 10 times faster, and checks a room that doesn't
  pass again with the screens on (`LightCheck.cs`). `verify.py` uses this, unless given `--screens`.
- `--replay-fast=waits` builds the screens, but completes the game's timed waits at once (`off` is the default).
- `--replay-timescale=16` sets the engine time scale (default 8; little gain above 16).
- `--replay-watch="C:\inbox"` keeps the game open instead: each `*.job` file dropped in the folder names a replay
  folder to check, and is renamed to `*.done` afterwards. A file named `stop` ends the session.
- `--replay-cleanup=off` disables freeing leaked pooled nodes between fights.

In watch mode a job file may also name a single `.mcr` file; its results go next to the job as
`<job>.results.json`.

## Verifying many replays

`tools/verify.py` drives one long-lived verifier, sends it one fight at a time, and retries a fight once in a fresh
process if the game dies or hangs:

```
python tools/verify.py --game game-ref\v0.115.0\SlayTheSpire2.exe --out results.json C:\path\to\replays
```

## Whole-run segments

In single-player play the mod also writes one segment per room to `archive/<seed>/segments/` (turn off with
`--runlog=off`). Check them with:

    python tools/verify.py --game <exe> --out results.json --segments <archive>/<seed>

Each segment is replayed with its recorded inputs. Its result has `stateCheck`: `matches next segment` when the
game reaches exactly the next segment's starting state. The first segment also gets a `fresh-start` result, which
compares it with a brand-new run built from the same seed.

`tools/botrun.py` plays whole test runs with the game's AutoSlay bot (`--bot-run=SEED`), several at once
(`--jobs`), each in a private profile. The mod makes the bot play fights fairly so its runs replay.
`verify.py --only-failed results.json` re-checks just the replays that weren't ok last time.

The seed picks the character. Seeds known to give each one: Ironclad FULL-B, Silent FULL-C or BOTSEED-A, Defect
FULL-A or TAMPER-A, Regent RUN5-A, Necrobinder RUN6-B.

Bot options (pass with `botrun.py --game-arg=...`): `--bot-survive` queues `block 999` each turn as a recorded
action so runs reach acts 2–3; `--bot-direct-console=gold_77` runs a console command directly at fight 2, the
unrecorded single-player way, as a tamper test the verifier must catch. `--bot-save-quit=fight@F,rewards@F,map@F` saves
and quits at those points on floor F and continues the run; `--bot-edit-save=N` adds N gold to the save before
continuing (another tamper test). A quit segment passes when the continued run starts from exactly the last save it
made.

`--bot-relics=A,B` gives the bot relics after the first room, and `--bot-save-quit=chosen:N` or `asking:N` quits right after,
or during, its Nth card choice in a fight.

`--bot-ascension=N` plays the run at ascension N; `--bot-mode=dread` (or `blitz`) picks the mode; `botrun.py --profile=FOLDER` starts from a copy of an APPDATA folder
(on a blank profile the bosses come in the game's fixed new-player order).

`--bot-switch-profile=F` and `--bot-delete-profile=F` test ranked accounts per game profile after floor F (part 18).

`tools/eventsweep.py` tests save and quit after every input of each event, and lists which seed each of its random
numbers came from (`rolls.txt`). `EVENT:OPTION` picks the option taken. `SHOP`, `REST:OPTION` and `ANCIENT:RELIC` do the same for
shops, rest site options and Ancients' relics.

`tools/cheatcheck.py` plays runs that cheat and one that doesn't, and checks that only the cheats fail; it also
sends a server forged and damaged files. `tools/oddities.py FOLDER` lists what is odd about recordings without being wrong. `--test-cheat=NAME` makes a bot play one move the game doesn't offer (`BotCheats.cs`).

Recordings of `--bot-survive` runs and event sweeps need `verify.py --allow-bot` (for a server,
`--verify-arg=--replay-allow-bot`): their console commands and jumps across the map are cheating for anyone else.

The live server's address is built into the mod (`RankedServer` in the `.csproj`), so players need no launch option.
`--ranked-server=URL` picks another one. A game started with `--force-steam=off`, a bot or the verifier never uses the
built-in one: without `--ranked-server` it has no server.

Ranked randomness prototype: `--ranked-secret=S` (on the bot and on the verifier) makes every player decision draw a
fresh seed, `HMAC(S, runSeed|k)` for a per-run counter `k`, and reseeds the game's RNG streams from it. Segments record
which `k` each input drew; checking with any other secret goes off course at the first input. With `--ranked-server=URL` instead, the game gets each seed from
`tools/seedserver.py` and never holds the secret; `verify.py --seed-log` then checks that every seed the server handed
out was used. The server also registers each ranked run (it picks the seed) for an account key the mod makes
on first launch, and reveals the run's secret when it ends; `verify.py --seed-server URL` fetches the secrets. See
parts 8, 9 and 11 of `docs/spike-determinism.md`.

Both tools start the game with `--force-steam=off`, and the mod blocks Steam Cloud writes and Steam stat updates
while a check or bot run is active, so test games never touch the player's Steam account.

## Watching a replay

`ReplayViewer.cs` plays a finished run back on screen at a normal pace, with pause, speed (0.5x to 8x), restart, next room and jumps to a turn:

    python tools/watchreplay.py --game EXE RUN:FLOOR

It is the option `--ranked-replay=RUN:FLOOR`, meant for a link on the website. The mod gets the run from the ranked server and
plays the room with the verifier's playback, without its short cuts. The game stays in check mode until it closes, so nothing is
saved or sent. Playback's time limits go by the game's time (`ReplayViewer.Now`), so a pause doesn't trip them.

A drawn cursor makes each move (`ReplayCursor.cs`): it picks up cards, aims, presses buttons, and opens the map at the end.
Choices are made on the game's own screens (`ReplayChoices.cs`), which a replay normally leaves out. Both are only for show: the
move and the answer come from the recording, also when the cursor can't find its place. The log then says `nothing to point at`
or `couldn't show`.

The bar has a button for each turn of a fight, and one for its end; Left and Right go a turn back or on. A jump plays the room
unseen as fast as it goes (`ReplayViewer.Seeking`), about 0.1 s a move, and going back first starts the room again. Every checksum
still has to match on the way. `--test-viewer-jumps` jumps about in each fight.

The run page has the same as a Steam link, `steam://run/2868840//--ranked-replay=RUN:FLOOR/`: "Watch in game", and "Watch this
floor" on each floor. The buttons show only for runs on the game version of the mod's latest release, and only if that release
says `"watch": true` (`WATCH` in `tools/packmod.py`).

The pace is made up: it isn't how long the player really took.
A run can only be watched on the game version it was played on. `--test-viewer-rooms=N` plays N rooms and closes the game; the log
says for each whether its checksums were right.

## Live log viewer

    python tools/logview.py

then open http://127.0.0.1:8765 while you play. The left side lists the rooms recorded for your newest run (how each
ended, events, checksums, HP, recorded inputs); the right side follows the recorder's lines in the game's log, plus
rewards, run starts and errors. It only reads files and only this PC can open it.
