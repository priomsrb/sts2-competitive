# TODO

## Ways to cheat

Found in a sweep on 23 December 2026 (v0.115.0). What is blocked, and how each was tested: `docs/cheat-checklist.md`.

- [ ] **Decide what the other warnings do** before real players compete (`docs/cheat-checklist.md`).
- [ ] **Limits on the server in `server/`:** how often one account or address may ask, and one account's runs holding up
      everyone else's checks (`/queue` is oldest first).
- [ ] **A real potion used in the middle of something else:** an event option or a reward that rolls after an animation
      rolls from the latest seed. A changed game could see the outcome coming and use up a potion to change it. It costs a
      potion each time, and the replay may well go another way; look at each case.
- [ ] **Moves with a check but no test** (marked 🟡 in the checklist): add them to `tools/cheatcheck.py`.
- [ ] **Leaving a room with a forced choice still open** (a relic that makes you give up a card, say) isn't checked: first
      find out whether the game itself lets a player do it.

Known before: weak fights and each act's encounter pool are fixed at run start.

Accepted on 24 December 2026: a run left open for good never counts as a loss (see "Not trying to stop" in the checklist). If
records frozen that way ever crowd the top of the board, show there that a run is in progress and when it was last played.

## Checking runs

- [ ] **A tool for players to check a downloaded run** (`/download` on the server; `tools/checkruns.py` has the parts).
      Checking runs on our side is off until then, so a changed game can claim a win, or other settings than it was played
      with. Runs keep all that's needed to find that out later.

## Replay viewer

- [ ] **Test the Steam link** (`steam://run/2868840//--ranked-replay=RUN:FLOOR/`): Steam takes the option, and asks
      the player before it starts the game (25 December). Still to see: the replay starting after that, and what happens when the
      game is already open.
- [ ] Use the times in the server's log for the pace.
- [ ] Turn on "Watch in game" on the run page once the Steam link is tested: set `WATCH` in `tools/packmod.py`, raise the mod's
      version, and release it.
- [ ] A way in from the main menu.

## Testing

- [ ] **The verifier's game sometimes crashes on a room** (it passes on the retry, but leaves a warning on an honest run).
      One cause is fixed: the game could find its next job half written, and gave up. That was 3 of the 8 found in 935
      test verifications; the other 5 are unexplained. On 24 December a bot's own game crashed too (heap corruption, just
      after upgrading a card at a rest site), and another while closing after a won run (access violation; its last
      uploads went out at the next launch). On 25 December the logs of nearly all
      verifier crashes stopped where the game preloads a room's assets, many at `Invalid Task ID`
      (`worker_thread_pool.cpp:418`): Godot's threaded loading, see `FrameSleep` in `SkipWaits.cs`. About 1 room in 400 to 900.

- [ ] **Older events: test their other options.** The 56 events from before v0.115.0 have mostly been tested with one
      option each. Read every option's code; then run, with `tools/eventsweep.py EVENT:OPTION`, the ones that roll
      something, open a screen, start a fight, lead to more choices or do something unusual. Simple ones ("lose HP, gain
      gold", "leave") need only reading.

## Leaderboard site

- [ ] Raise the runs needed to be ranked by win rate (`MIN_RUNS` in `tools/seedserver.py` and `server/src/records.ts`, 10 for now) once enough people play.
- [ ] Open the leaderboard on Dread again (`BOARD` in `tools/leaderboard.html`; every ascension for now) once there are enough runs.
- [ ] Serve the Kreon font ourselves instead of from Google.
