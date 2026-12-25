# Spike: determinism and replay — findings, part 1

Game build examined: v0.111.1 (commit `cc1f9462`, `main_assembly_hash` 28247836).
Decompiled with `ilspycmd` 11.3 into `decompiled/sts2/` (gitignored, never commit).

## Summary

The game already has most of what the ranked design needs:

- All gameplay randomness goes through `Rng` objects with explicit seeds, split into named streams.
- Combat is recorded as a replayable event log (`CombatReplay`), with full-state checksums, and the game
  can play a replay back and flag the first divergence.
- Mods are first-class: a folder with a JSON manifest and a DLL; Harmony patches are applied automatically.
- The game runs under Godot's `--headless` display driver (several code paths check for it).

The biggest design-relevant finding: **all acts' rooms are generated when the run starts** (`UpFront` stream),
so a memory reader sees every encounter and event in the run from floor 1. This confirms the lazy-rolling
work in the design doc is required, not optional.

## RNG

- `MegaCrit.Sts2.Core.Random/Rng.cs` — wraps `MegaRandom`; counts calls (`_counter`) and serializes its
  state into saves (`SerializableRng`).
- `Rng.Chaotic` — seeded from wall-clock time, for cosmetic randomness only. Uses found outside UI:
  card-add animation timing, monster skins, screen shake, flavour lines, `Trial`'s entrant number, `YummyCookie`'s
  displayed character. All cosmetic, but `MonsterModel.Rng` falls back to `Chaotic` when the model is not
  mutable — worth a test to make sure that path never runs during real combat.
- `MegaCrit.Sts2.Core.Runs/RunRngSet.cs` — one `Rng` per `RunRngType`, all derived from the run seed by name:

  | Stream | Uses | Ranked-mode concern |
  | --- | --- | --- |
  | `UpFront` | 9 | Generates rooms for **every act**, ancients, double boss, relic grab bags at run start → must become lazy |
  | `Shuffle` | 10 | Draw-pile order fixed at shuffle → bag model |
  | `UnknownMapPoint` | 0 via this accessor | Find where `?` rooms are resolved (maybe `GetRng` directly) → roll on entry |
  | `CombatCardGeneration` | 35 | Rolled when shown; per-input seed is enough |
  | `CombatPotionGeneration` | 5 | Same |
  | `CombatCardSelection` | 16 | Same |
  | `CombatEnergyCosts` | 3 | Same (Confusion, Snecko-like effects) |
  | `CombatTargets` | 17 | Same |
  | `MonsterAi` | 3 | Check whether moves are rolled before the intent is shown |
  | `Niche` | 18 | Audit individually |
  | `CombatOrbs` | 2 | Same as card generation |
  | `TreasureRoomRelics` | 1 | Co-op only |

- `PlayerRngSet` — per-player `Rewards`, `Shops`, `Transformations` streams.
- **Ad-hoc RNGs:** `new Rng(player, modelId, mixin)` builds a content-specific RNG from the run seed + player slot +
  content ID. 32 `new Rng(` call sites in total (some cosmetic/UI). Every gameplay one must be routed to the
  per-input seed in ranked mode.

### Ranked-mode hook point

All streams are created in two constructors (`RunRngSet`, `PlayerRngSet`) and reached through
`GetRng(type)`. A Harmony patch on `Rng`'s `Next*` methods (or on `GetRng`) can swap in values derived from the
server's per-input seed without touching individual call sites. The `UpFront` room generation and
grab-bag population need separate patches to defer them.

## Combat replays and checksums

- `MegaCrit.Sts2.Core.Multiplayer.Replay/CombatReplay.cs` — a replay holds: game version + git commit,
  a model ID hash, the run state at combat start (`SerializableRun`), ID counters, and an ordered event list.
- Event types (`CombatReplayEventType`): `GameAction` (play card, use/discard potion, end turn, …),
  `HookAction`, `ResumeAction` (resume after a choice) and `PlayerChoice`.
- `CombatReplayWriter` subscribes to the action queue, choice synchronizer and checksum tracker, and records
  **only while a combat is in progress**.
- `ChecksumTracker` checksums the full combat state after actions (also "after events, and after rest sites"),
  and during playback compares against the recorded checksums (`LoadReplayChecksums` /
  `CheckAgainstReplayChecksum`).
- Playback: `NMultiplayerTest.RunReplay` (debug screen) → `RunManager.SetUpReplay` with a
  `NetReplayGameService`, then re-enqueues each event. This is the model for our server verifier.
- `SerializableRun` has a `NumReloads` counter: the game itself counts save-and-reloads.

### Gaps for our use

1. Combat-only: map moves, rewards, shop, events and rest sites are not in `CombatReplay`. Several are already
   `INetAction`s (`NetMoveToMapCoordAction`, `NetPickRelicAction`, votes) and rewards go through
   `RewardsSetSynchronizer`, so a whole-run log is plausible by hooking the same synchronizers.
2. Playback needs the scene tree (`NRun.Create`) — run the real game with `--headless`, not a bare DLL load.
3. `AutoSlay` (automated play) is disabled in release builds (`!IsReleaseGame()`), so it can't be our runner
   as-is, but it shows the game can be driven without input.

## Mod loading

- `MegaCrit.Sts2.Core.Modding/ModManager.cs` — scans `<game dir>/mods/`, `mods_STEAMTEST/` and Steam Workshop items.
- A mod = folder with `<id>.json` manifest (`ModManifest`: `id`, `name`, `author`, `version`, `has_dll`,
  `has_pck`, `dependencies`, `affects_gameplay`, `min_game_version`), plus `<id>.dll` and/or `<id>.pck`.
- Entry point: a class with `[ModInitializer]`, or, without one, `Harmony.PatchAll` on the assembly.
- `nomods` command-line argument skips mod loading.
- `affects_gameplay` feeds `GetGameplayRelevantModNameList()` (used to match mods in co-op).

## Part 2: recording and headless playback

**Result: both recorded fights replay headless with every state checksum matching** (25/25 and 26/26, seed
`W7ZHNPEVQPRD`, Ironclad A0, v0.111.1), about 5 seconds per fight at `Engine.TimeScale` 8.

**Then a full winning run:** all 20 combats of an Ironclad A0 win (seed `5ECGLD27Q7GA`, floors 2 to 48, Act 3
boss included) replay with every checksum matching: 22 of 22 fights and 653 checksums in total, no cancelled
actions. Checking took 2 to 54 seconds per fight (about 7 minutes in all) at time scale 8.

**Then a Necrobinder win** (seed `ZJAE163DM4AQ`, 26 combats): 25 fights match every checksum (1,531 checksums), the
whole check took 189 s including game start-up (171 s of playback). The run itself took 62 minutes to play. The
first run's check took about 7.5 minutes because the player's own game was running on the same machine. One fight
(floor 38) was started by an event; the checker loads the run into the event room, so the fight never starts and
its 27 actions are cancelled. That is a harness gap, not a divergence: zero mismatches across both runs.

### What was built

- `mod/RankedSpire` records: after every single-player combat it archives the game's own `replays/latest.mcr`
  to `replays/archive/<seed>/NNN_actA_floorFF.mcr` with an `index.jsonl` line (sha256, character, ascension,
  act, floor, HP).
- The same mod verifies: `--replay-check=<folder>` (and optional `--replay-timescale=<n>`) plays every `.mcr`
  under the folder from the main menu, compares each checksum the game generates against the recorded one,
  writes `replay-check-results.json` and quits. Run with `--headless`.

### Findings

- **The game's own replay loop (`NMultiplayerTest.RunReplay`) stalls after turn 2.** It queues the next turn's
  card plays as soon as `EndPlayerTurnAction` finishes, but the end of turn runs in later phases, during which the
  action queue cancels player actions (`isCancellingPlayerDrivenCombatActions`). Those plays and the next end
  turn are cancelled, so playback stops. `ReplayRunner` copies the loop and, before queuing a play-phase action
  after an end turn, waits until the round number has advanced, it is the player's side again and the queue is
  no longer cancelling. With that, nothing is cancelled and all checksums are reached.
- **Modded play has its own save folder** (`steam/<id>/modded/`, seeded once from the unmodded saves). A ranked mod
  would give players separate saves and unlocks; the design's player-experience section should say so.
- **The verifier needs its own pinned game copy** (`game-ref/<version>/`), because a running game locks the DLL in
  its `mods/` folder. Running the exe directly also needs `steam_appid.txt` (2868840); without it Steam init fails
  and a blocking popup appears before mods load.
- **Verifier runs still touch the player's Steam save folder.** The mod blocks every save during a check (run,
  profile, prefs, progress, settings, run history and the replay write), and the main saves stay byte-identical.
  But Steam cloud sync at startup refreshes `prefs.save.backup` / `progress.save.backup` and can recreate
  `modded/profile.save`. A real verifier must run under its own OS user or a Steam-less build so it has no player
  profile at all. (A `modded/profile.save` written during an early test reached Steam Cloud and now comes back at
  every launch; it only records `last_profile_id: 1`, identical to the unmodded file.)

## Part 3: making the check fast

Both winning runs (46 fights, 3,184 checksums) were timed on one PC with the player's game open in the
background. Times include game start-up (about 12 s per process).

| Setup | Run 1 (Ironclad, 20 fights) | Run 2 (Necrobinder, 26 fights) | Both |
| --- | --- | --- | --- |
| Original: 8x time scale, new process per run | 416 s | 188 s | 604 s |
| + hit-stop fix | 105 s | 173 s | 278 s |
| + skip timed waits (approach 1) | 59 s | 70 s | 129 s |
| + one process for both runs (approach 3) | 46 s | 55 s | 114 s |
| + 16x time scale (approach 2) | 41 s | 47 s | 100 s |
| + 64x time scale | 39 s | 45 s | 96 s |
| + 128x time scale | 39 s | 44 s | 95 s |

Every setup gave the same results: all fights match except the event-started fight (below).

### Findings

- **Hit-stop reset the speed-up.** `NHitStop` (the freeze on big hits) sets `Engine.TimeScale` itself and ends at 1,
  so after the first big hit the check ran at 1x for the rest of the process. The fix skips hit-stop during a check
  (it is visual only) and reapplies the time scale before each fight.
- **Timed waits** (`Cmd.Wait`, `Cmd.CustomScaledWait`) only pace the game for a human. Completing them at once
  changes no checksum.
- **The game's own `NonInteractiveMode`** (used by AutoSlay and tests) does not work for replays. Every fight
  diverges after the first checksum because it changes how actions are executed. Not usable.
- **Pooled card nodes leak**: about 18 `NCard`s per fight are never returned to `NodePool`. The checker frees
  out-of-tree pooled nodes after each fight. This keeps orphan nodes flat, but was not what made long sessions slow
  (that was hit-stop).
- **Above 16x the gain is small.** What's left is frame-bound: about 7 ms per frame and a fixed number of frames per
  action, not timers.
- **Rare engine crash on one boss fight.** Run 2's final boss twice killed the process (once silently at 8x, once
  out of memory at 32x, where an engine array grew to a billion entries). It's visual-side, not a divergence. A
  production verifier must retry a crashed fight in a fresh process.
- **Event-started fights** (run 2, floor 38) can't play back yet: the checker loads the run into the event room,
  so the fight never begins. It now gives up after 5 s idle instead of 20 s.

- **The 7 ms per frame was Godot sleeping** (found 25 December 2026). With no window to draw to, the engine sleeps until
  each frame has taken 6.9 ms (`OS.LowProcessorUsageModeSleepUsec`), whatever `Engine.MaxFps` says. The check now sets it
  to 0 (`FrameSleep` in `SkipWaits.cs`), and a frame takes about 0.5 ms. Each checking game then uses a whole core.
- **Not while a room's assets load.** The game asks Godot after every loading file on every frame, and Godot sometimes
  crashes on that (`Invalid Task ID`). Asking 15 times as often, the verifier's game crashed 8 times in about 1,010 room
  checks. With the normal pace while loading: 2 in 763. The old verifier, the same day: 1 in about 920.
- **Waits that count frames got 15 times shorter with it.** After a move to the next act, playback waited 10 frames for the
  act to be made; that was now too short, and honest runs were called illegal. It waits for the act itself now. Any
  new wait should be for a condition, not a number of frames.
- **Every won run lost 30 s** waiting for the act number to change after the last act, which it never does. Fixed too.
- All together, on three won runs (155 rooms), four times each with old and new side by side: 2,186 s became 1,594 s with
  start-up, about 28% less, with the same verdict on every room.

### Without screens: 10 times faster (25 December 2026)

Nearly all of a check went into things nobody sees: the run's screens, their pictures, the main menu between rooms. The
game has a test mode (`TestMode.IsOn`) that leaves them out. `LightCheck.cs` turns it on inside the normal headless game.

- **Three won runs, 155 checks, side by side on the same PC:** 325 s with screens (the version above), 33.5 s without, or
  29 s when one game checks all three. All with start-up. Every field compared of every result was the same.
- **Test mode changes some rules**, and those are put back: potion prices in shops, Calling Bell and Cauldron rewards,
  leaving a shop, the end of a lost run, the run history's numbers, bundles, tutorial rooms, which acts a run gets.
- **Some rules live in screens**, and are done without them: rewards after a fight, opening a chest and getting its relic,
  the Crystal Sphere, event pictures and titles.
- **What can't be done the real way needs screens:** Rolling Boulder (its ball hits enemies one by one), a Foul Potion
  thrown at a merchant, giving up in the Trial. Such a room can't pass without them.
- **A room that doesn't pass, for any reason, is checked again with the screens on.** So a mistake here costs time and
  doesn't fail an honest run. The other way round is the danger: a rule left in its test form would let a cheat by that
  rule pass. `cheatcheck.py` and `game-update-checklist.md` are the guards.
- `verify.py` also hands over the next room before the last is done: each hand-over took about 40 ms.
- Left: about 3 s for the game to start, and 20 to 500 ms a room, which is the game's own rules and our comparing.

### Rough cost

At about 45 s for a full run, one core checked roughly 80 runs an hour (before the part above; now about 10 s a run). Ordinary cloud machines run several
verifiers at once, and runs need no ordering, so checking scales by adding machines.

## Part 4: event fights, crashes, isolation, hidden randomness

**Result:** all 46 fights of both winning runs pass in a private profile, through the supervisor, in 111 s with one
game start. That includes the event-started fight.

### Event-started fights

The game's replay starts at room entry and doesn't record event option choices. Five events start fights (Battleworn
Dummy, Dense Vegetation, Fake Merchant, Punch Off, The Lantern Key), and in replays of those the fight never began.
The recorder now hooks `EventSynchronizer.ChooseLocalOption` and saves the choices made since the snapshot in a sidecar
(`<replay>.mcr.events.json`). The checker makes the same choices, matched by option text key, before playing the fight.
The Battleworn Dummy fight passes (36/36) with a sidecar built from run history. The live recording hook is untested
until a player picks one of these events with the mod on.

### Crash and hang handling

`tools/verify.py` keeps one verifier open, sends it one fight at a time, and kills and restarts it if it exits or a
fight runs past a time limit. A failed fight is retried once in a fresh process; a second failure is reported as
`crashed`. Tested with a simulated crash, and on a real hang (below). Real crashes seen so far: 2 on one boss fight
(engine out of memory), in about 300 fight checks.

### Isolation from player saves

- Godot finds its user folder through `APPDATA`. The supervisor points it at a private folder seeded only with the
  machine's `settings.save`, which records that the mods warning was accepted. Without it, mods don't load.
- Check mode turns on when the mod loads, before the main menu. Every save is blocked from then on, and the start-up
  Steam Cloud sync is skipped. That sync copies cloud saves locally and deletes stale run saves through the
  cloud-backed store, so it could touch a player's cloud files.
- A private profile has seen no tutorials. The combat-rules tutorial at a boss fight threw with no screen and killed
  the turn loop, which hung the fight. Check mode now treats every tutorial as seen.
- Result: nothing under the player's save folder changes during a check.

### Hidden randomness

- `Rng.Chaotic` (clock-seeded) is used for visuals: skins, screen shake, card-add timing, Dense Vegetation's
  layout. It is also used for the Trial event's displayed entrant number, `LocString` variants, new-run seed generation
  (our server supplies seeds) and `MonsterModel.Rng` on non-mutable monster models.
- `--replay-chaotic-seed=N` reseeds it. All 46 fights match under two different seeds, and `MonsterModel.Rng` never
  fell back to it during combat.
- Not yet covered: events and non-combat rooms, which aren't replayed yet.

### Whole-run logging: what it would take

| Part of a run | How it reaches game state | In today's combat replay? |
| --- | --- | --- |
| Card plays, potions, end turn | `GameAction`s through the action queue | Yes |
| Card choices inside effects (discover, etc.) | `PlayerChoiceSynchronizer` | Yes |
| Map moves | `MoveToMapCoordAction` (a `GameAction`) | Only if recording spans rooms |
| Treasure relic pick | `PickRelicAction` | Same |
| Potion use/discard out of combat | `UsePotionAction` / `DiscardPotionGameAction` | Same |
| Next act | `VoteToMoveToNextActAction` | Same |
| Console commands | `ConsoleCmdGameAction` | Same; would make console use visible in the log |
| Event options | `EventSynchronizer` messages | No; recorder sidecar now covers the fight case |
| Combat rewards (cards, gold, potions, relics) | `RewardsSetSynchronizer` / `RewardSynchronizer` messages | No |
| Rest site choices | `RestSiteSynchronizer` messages | No |
| Shop purchases, card removal | `OneOffSynchronizer`, `MerchantCardRemovalMessage` | No |

Checksums are already taken after every action and when leaving event and rest rooms, so a whole-run log would get
state checks between rooms too. The approach that fits what exists:
1. Take one snapshot at run start, and keep the action and choice stream running across rooms.
2. Record the local entry point of each message-based synchronizer (as done for event options).
3. On playback, call those entry points in order.

The per-input server seed in the design slots in at the same points: each recorded input is where the server would
release the next seed.

## Part 5: whole-run log

### Design

The game already snapshots the run (the same state a save file holds) every time it enters a map point, Neow's room
included. Its combat recording just stops between fights. The mod now keeps that recording running for the whole room
and archives one **segment per room** in `archive/<seed>/segments/`:

- `NNN_actA_floorFF.mcr`: the snapshot at room entry plus every action, hook, resume and player choice until the next
  room's snapshot. Potions, map moves and card-reward picks are all ordinary actions or choices, so they are captured as is.
- `NNN_….mcr.inputs.json`: the local inputs that bypass the action queue, each tagged with its position in the
  event stream. These are event options, reward picks and skips, rest-site options, treasure relic picks and shop purchases.
- `segments.jsonl`: one line per segment (hash, floor, HP, event and input counts, why it ended).

Segments chain. The verifier replays a segment, lets the game walk into the next room, and compares the state it
reaches with the next segment's snapshot, field by field (only timestamps are ignored). The first segment (Neow) is
also checked against a **fresh run**: a new run is built from the recorded seed, character, ascension, acts,
modifiers and unlocks, and its first-room state must equal the recording's. Together these say the whole run follows
from the seed and the recorded inputs. Neither an edited save nor a replayed fight can slip in between rooms.

### Gaps and caveats

- A save-and-quit ends a segment ("cleanup"); the continued run starts a new one from the save. The server must
  check that the continued snapshot equals the state the previous segment would have reached. That is the same
  next-room comparison, but the playback has to stop at the quit point.
- Shop purchases bypass every synchronizer, so the mod hooks `MerchantEntry.OnTryPurchaseWrapper` directly.
  Anything else that changes state through a local-only path would be missed in the same way. Any such gap shows up
  as a next-room state mismatch, not as a silent pass.
- The unlock state comes from the player's profile and shapes card and relic pools. A competitive server should
  require a fixed unlock state (everything unlocked), and the fresh-start check enforces whatever it is given.
- Card-reward picks wait for a UI click even in replay mode; during checks the mod treats the player as remote while
  a card reward opens, so the recorded choice is used.

### Test runs from the game's bot

The game ships its AutoSlay bot (disabled in release builds). `--bot-run=SEED` starts it from the main menu and
`tools/botrun.py` plays several runs at once, each in its own private profile. Out of the box the bot can't be
replayed:

- **Fights:** it gives itself 999 Plating, 999 Regen and 200 Strength, and plays cards with a direct command
  instead of actions. The mod replaces its fight handlers with a fair one: random playable cards through the normal
  play path, then end turn. It dies in act 1, which is fine for testing.
- **Card choices:** it answers them through a test selector that skips the choice sync. The mod installs that
  selector as local-only (the game still reserves a choice id) and syncs each answer as a real player choice.

### Results

Six bot runs (3 Regent, 2 Necrobinder, 1 Ironclad; all act 1 deaths), recorded in parallel in 88 s:

| Check | Count | Result |
|---|---|---|
| Fresh start: new run from the seed equals the recorded start | 6 | all match |
| Room boundary: replayed room reaches the next room's recorded state | 54 | all match |
| Run end: the last fight reaches the recorded final state | 6 | all match |
| Fight and room checksums | all | all match |
| Inputs replayed | 106 | rewards 71, shop 12, event 10, rest 5, chest 4, treasure relic 4 |

The verifier took 123 s for all 66 checks in one game process. With the clock-seeded RNG reseeded
(`--replay-chaotic-seed=987654321`) it is still 66/66, with no monster falling back to it. All named RNG streams
(`Niche` included) are part of the state compared at each room boundary, so none of them drifts.

Fixes needed along the way:

- **Out-of-fight checksums** (leaving event and rest rooms) are now recorded too. A live run keeps the last fight's
  turn number, energy and stars on the player until the next fight; a snapshot-loaded run has them cleared. Such a
  checksum counts as matched only if those are the sole differences (14 times in these runs).
- **Ignored when comparing states:** timestamps, map pen marks, the compendium's "discovered" lists and the text
  variables in the run-history log. A headless replay fills these differently and none affects play.
- **Opening a treasure chest** gives gold through a local-only path, so it is recorded as a `chest` input.
- **Runs without Neow** start on the map. The fresh-start check makes the same first map move before comparing.
- **The end of a run** (`RunManager.OnEnded`) closes the last segment and writes the final state as `NNN_end.mcr`.

Crystal Sphere and runs into acts 2–3 are covered in part 6. Save and quit is covered in part 7.

## Part 6: full runs, bosses, victory and tampering

### How the runs were made

The fair bot dies in act 1, so `--bot-survive` lets it reach the later acts. Each turn it queues the console command
`block 999` as a **recorded action** (`ConsoleCmdGameAction`, the path multiplayer uses), so the replay applies the
same block and the run stays checkable. Four survive runs were recorded:

- Ironclad: a victory through act 3, 48 rooms, The Architect included;
- Defect and Silent: deaths at the act 2 boss, 33 rooms each, so both passed the act 1 boss. The Silent run includes
  the Crystal Sphere event and was re-recorded after that input was added;
- Regent: stopped by the 10-minute watchdog after 27 rooms in act 2, which leaves an open-ended last room.

**Console commands in single-player are not recorded.** `DevConsole.ProcessCommand` runs them directly; only
multiplayer turns them into actions. So `--bot-direct-console=gold_77` makes the bot run `gold 77` directly at the
start of its second fight, the way a cheater with the console would.

### Results

The four full runs, the tamper run and the six act-1 runs from part 5, checked together in one game process in
490 s:

| Check | Count | Result |
|---|---|---|
| Fresh start: new run from the seed equals the recorded start | 11 | all match |
| Room boundary: replayed room reaches the next room's recorded state | 196 | all match, act changes after bosses included |
| Run end: the last room reaches the recorded final state | 10 | all match, the victory included |
| Open-ended last room (watchdog stop) | 1 | checksums match, nothing to compare after it |
| Fight and room checksums | 5,603 | all match on the honest runs (63 with only the leftover fight fields) |
| Inputs replayed | 395 | rewards 264, events 43, shop 29, rest 27, chest 13, treasure relic 13, Crystal Sphere 6 |
| **Tamper run: `gold 77` typed into the console** | 1 | **caught** |

The tamper shows up at the first checksum after the command: the recording has 193 gold where the replay has 116,
exactly 77 apart, and every later checksum and the next room's state differ the same way. A player who uses the
console in single-player can't hide it: the change isn't in the log, so the replay can't reproduce it.

### Fixes needed along the way

- **Act change after a boss.** `VoteToMoveToNextActAction` starts the act change, which runs on its own. The replay
  fired the next act's first map move before that finished, so the run never reached the next room. The replay now
  waits for the act index to change and the queue to drain.
- **The victory state.** A win (`RunManager.WinRun`) ends the run, then kills the player for the death screen,
  which rewrites the last history entry's HP to 0. The captured state shared that object with the live run, so it
  changed after capture. Captured states are now deep copies; `win_time` joins the ignored timestamps.
- **Crystal Sphere.** The minigame's tool choice and cell clicks are local-only and are now recorded
  (`sphereTool`, `sphereCell`) and replayed on the minigame itself.
- **Events with repeated option keys.** "The Future of Potions" offers one option per potion, all with the same text
  key. The replay picked the first match; it now uses the recorded index when its key agrees.
- **A run's open-ended last room.** When the next room is a fight, playback leaves that fight starting. Going back to
  the menu then threw in the half-built combat screen and broke every check after it. The checker now drops a fight
  in progress before leaving each run.

### Keeping tests away from the player's Steam account

The bot and verifier ran with Steam on, in a private user folder. That kept local saves apart, but not Steam Cloud:
the game wrote the private profile's progress, prefs and run histories to the player's cloud slot for modded saves,
and added to a Steam stat (The Architect damage). Both tools now start the game with `--force-steam=off`, and the
mod drops every Steam Cloud write and stat update while a check or bot run is active. Runs since then leave the
cloud folder untouched.

## Part 7: save and quit

### What the game saves

The run is saved at three points: on entering a room, after a won fight (with the room marked finished, so its
rewards come back on Continue), and after a finished event. Nothing else saves. Quitting writes nothing; Continue
loads the last save and re-enters that room. So:

- **Quit mid-fight:** the fight restarts from the room-entry save, with the same RNG state, so the same draws and
  enemy moves. This is the save-scum the design's per-input server seeds exist for.
- **Quit after a won fight, rewards taken or not:** the rewards are offered again, but whatever was claimed after the
  save is undone (gold and cards included). A revert, not a duplicate.
- **Quit after a shop, treasure room or most events:** these are saved only on entry, so the room starts over and
  purchases or picks made there are undone.

### Recording and checking

- **Recording:** a quit ends the segment ("cleanup"). On Continue, the new segment's starting snapshot is the save the
  game loaded, finished-room rewards included. The verifier already starts a segment the way Continue does, so the
  continued segment replays like any other.
- **Checking a quit segment:** replay it and note every run save the game makes on the way. The last one, or the
  room-entry state if there was none, must equal the continued segment's snapshot. Everything after that save (a
  half-played fight, rewards claimed) is dropped, exactly as the game drops it.
- **Fix needed:** the verifier's guard that skips save writes during checks ran before the capture. The capture now
  runs first. Map points' `can_modify` flag isn't in the game's packet format, so replay files never carry it while
  save files do; the comparison ignores it.

### Test runs

`--bot-save-quit=fight@F,rewards@F,map@F` makes the bot quit at those points on floor F and continue the way the
main menu does. The bot's own loop holds the run's state object, which a continue replaces, so with this option the
mod runs a copy of that loop that re-reads the run each room. `--bot-edit-save=N` adds N gold to the save between
quitting and continuing: a hand-edited save file.

Two runs quit 29 times: 7 mid-fight, 6 on the rewards screen and 16 after a finished room. All 29 continued runs
match the save their quit segment left: 16 from a save made in the room, 13 from the room-entry save. Every other
room in those runs passes the usual checks.

The edited save is caught: the continued run starts with 218 gold where the quit segment's last save had 118.

Everything together (the act-1 runs, the full runs, the save-and-quit runs and both tamper runs): 323 checks in 743 s.
All 321 honest checks pass and both tampers are caught. The game crashed once along the way; the supervisor restarted
it and the retried room passed.

For ranked play the log shows every quit and what it threw away, so the server can count them, or refuse a run
that quit mid-fight.

## Real run 3: a Defect victory

48 rooms, all verified except the act 3 shop. There the player bought a card and also used the card-removal
service, but the recording had only the purchase: the removal entry has its own purchase method, which the recorder
didn't patch. The replay therefore ended with one more card and 37 more gold. The recorder now logs removals too, and
playback finds the removal entry by type; the card picked comes from the choice already recorded with the room's
events. With the missing input added by hand to a copy of the run, all 49 checks pass.

## Part 8: fresh randomness after every input (ranked-mode prototype)

### What it does

With `--ranked-secret=S`, the mod makes each player decision draw a new seed from a stand-in for the server:
seed number `k` is `HMAC(S, runSeed|k)`, and `k` is a per-run counter that only goes up. It doesn't go back when the
player quits and continues. Then:

- every run stream (`UpFront`, `Shuffle`, `MonsterAi`, `Niche` and the rest) and every per-player stream (`Rewards`,
  `Shops`, `Transformations`) is reseeded from that seed and its own name. Only the generator state changes, so saves,
  snapshots and checksums carry it as usual;
- the RNGs the game builds from the run seed while that input runs (each monster's AI, each event, each encounter's
  monster roll) have the seed mixed in.

A choice inside an action (pick a card to exhaust or discard, discover one of three, choose a relic) draws one too.
The game signals the end of a choice once the answer is known, both live (from the screen) and in a replay (from the
log), and before the answer is used. The mod draws there, in the three choice contexts that do the work (blocking,
action and hook; the branching one only passes the call on). The options shown come from the seed before the choice;
whatever the answer then leads to comes from a seed drawn after it.

A decision is a recordable action the player chose (card plays, potions, End Turn, map votes, console commands in
multiplayer form), one of the local inputs the recorder logs (event options, rewards, rest sites, treasure, shop, Crystal
Sphere), or a Continue. The game's automatic follow-ups are left out: `ReadyToBeginEnemyTurnAction` after End Turn
and `MoveToMapCoordAction` after a vote. Their timing relative to the game's own work differs between live play and a
replay; the first try included them, and one end-of-turn checksum in two boss fights differed because of it.

The draw pile has no hidden order either. The game shuffles once and then draws from the top, so after a shuffle a
memory reader would know every coming draw. In ranked mode, each input also re-randomizes the draw pile from its
fresh seed, before the input takes effect. Nothing happens between an input and the draws it causes, so this is as
good as picking each card at random when it is drawn. Cards whose place the player knows keep it: innate cards and
others an effect put on top, cards an enchantment sends to the bottom at the start of a fight, and a Perfect Fit card
on top after a shuffle. One rule change: a card added "to the bottom" by other effects joins the unknown part of the
pile instead of staying at the bottom.

What the game rolls at run start and doesn't show is decided only when it's used. The game lays out each act's
events, normal fights and elites as lists at run start and takes them in order. In ranked mode, just before the next
one is taken, a random one of those not yet used is swapped into its place, using the seed of the input that led
there (usually the map move). The game's own rules still hold. An act's first fights come from its weak fights. A
fight isn't picked right after one sharing a tag with it, if another is left. An event is picked only from those the
game would allow now and hasn't shown yet. Relics come from pre-shuffled bags; the bag is shuffled again before
every pull. A Continue draws a seed too, so continuing into an unfinished fight can bring a different fight.

Each segment records the seed numbers its inputs drew, the one current when it started, and whether that one was a
fresh draw (a Continue). The verifier knows S, so it re-derives each seed at the same input and replays the same
randomness. A client without S can't: nothing it holds says what the next input will bring.

### Results

- **Right secret:** four ranked bot runs (Ironclad except RK-C, a Necrobinder; RK-A victory at 49 rooms, RK-C 34, RK-D 28, RK-E 35; RK-D and RK-E quit
  and continued 10 times: mid-fight, on the rewards screen and after the room). The verifier was given the same secret.
  148 checks in 398 s, all ok: 4 fresh starts, 130 rooms matching the next room, 2 matching the end of the run, 10
  continued runs matching their saves. Every segment used exactly the seeds it recorded.
- **Every character:** eight more ranked runs: Defect ×3, Silent ×2 (one a victory), Regent ×2, Necrobinder ×1.
  Five of them quit and continued 11 times between them. 300 checks in 670 s, all ok: 8 fresh starts, 273 rooms
  matching the next room, 8 run ends, 11 continued runs matching their saves. These runs cover a lot of random
  targeting: lightning orbs (176 Zap, Dualcast, Tesla Coil and similar plays, plus every end-of-turn lightning hit)
  and Bouncing Flask (32 plays). All of it comes from `CombatTargets`, which each input reseeds, so which enemy gets
  hit is fixed only once the input that causes it is committed.
- **Choices:** four more ranked runs (Silent ×2, Defect, Necrobinder; 8 quit-and-continues) drew 82 seeds at
  choices: 68 inside actions, 13 inside hooks, 1 blocking. 144 checks in 316 s, all ok.
- **Draw order:** before each End Turn the bot logged the top five draw-pile cards, which is what a memory reader
  would predict for the next hand. Unranked, that prediction was the exact next hand on 69 of 73 turns. Ranked, it
  was right on 2 of 228 turns (three runs); the partial overlap is chance, since starter decks are mostly duplicates.
  The three ranked runs (Silent and Defect with 7 quit-and-continues, and an Ironclad victory) pass all 123 checks.
  One check first failed because the replay runner could check a room too early. When the End Turn itself won the
  fight (Defect's orbs fire at the end of the turn), an idle action executor reported "finished" before it had
  picked up the End Turn. The runner now waits for that action to start. 162 unranked checks still pass with the
  fixed runner.
- **Up-front rolls:** four ranked runs (Ironclad victory, Silent, Defect, Regent; 8 quit-and-continues) made 209
  lazy picks. The pre-rolled answer was kept for 24 of 71 fights (pools of 3 to 5 weak fights make that chance),
  3 of 9 elites, 0 of 18 events and 2 of 48 relic pulls.
  All 158 checks pass with the secret. The first version asked every remaining event whether it was allowed even
  outside ranked mode. Some of those checks look at the relic bag, and looking at it drops disallowed relics (Lasting
  Candy on an Ironclad first run), which broke two unranked checks. It now does nothing outside ranked mode, and all
  211 unranked checks pass, including real run 3.
  One check exposed an old gap. A fight that ends with extra rewards (here from a relic) stores them under the
  player's id, but replay snapshots anonymize player ids and leave those keys alone. A save-and-quit after such a
  fight then failed to compare, and the continued room failed to load. The verifier now re-keys them to the run's
  one player and treats the two ids as equal in comparisons.
- **Wrong secret:** RK-C checked with another secret goes off course at the first checksum after the first input, in
  every segment tried (6 game starts before I stopped it; each off-course replay waits out its idle timer).
- **Save-scumming no longer rerolls into the same fight.** Unranked, quitting mid-fight on floor 1 gives the same
  opening hand again. Ranked, each of the 5 mid-fight quits in RK-D and RK-E gave a different opening hand
  (the Continue is an input, so it draws a new seed). The player can't pick a better one by retrying: every retry
  is logged and the counter only goes up.
- **Same game seed, different runs:** ranked and unranked RK-A share the seed but draw a different floor 1 hand.
- **Ranked mode off:** 128 earlier unranked checks (bot-replays8, bot-sq2) still pass, so the patches do nothing
  without the flag.
- **Cost:** one HMAC and 15 generator reseeds per input; RK-A's 946 inputs add nothing visible to run or check time.

### What this doesn't cover yet

- **What run start still fixes:** act 1's map, boss and Ancient, which the player sees at once. (Acts 2 and 3 were
  fixed at run start too until part 17.) Each act's set of events and fights is also still chosen at run start;
  only their order is decided as you go. A memory reader can see which fights remain in an act, but not which one
  is next.
- **The seed server** is a local prototype (part 9): no accounts, no network security, no rate limits.

## Part 9: a seed server

`tools/seedserver.py` holds the secret and a counter per run. With `--ranked-server=URL` (and no secret), the game
asks it for each seed as the input is committed: `POST /seed {run, input}` returns `k` and the seed. The server
logs every seed it hands out, with the input it was for, and keeps its counters in that log across restarts. The
verifier is given the secret, so it derives the same seeds; the game process never sees it.

**Seed audit.** `verify.py --seed-log seeds.jsonl` compares the server's log with the recordings. Every seed handed
out must be used: drawn by an input in some room, or the seed a room starts from (the first map move, each
Continue). A seed handed out and never used means the client asked for randomness and threw it away, which is how
someone would fish for good outcomes. A seed the recording uses that the server never handed out can't come from
honest play either.

**Results.** Two ranked bot runs got all their seeds from the server (Silent with 3 quit-and-continues, Necrobinder;
1,769 seeds, nothing on their command lines but the address) and pass all 71 checks with the secret. The server's
seeds match the .NET derivation bit for bit. The audit accounts for every seed: 5 that no room drew were the first
map moves and the Continues. One extra seed requested by hand for RUN6-B, and never used, is flagged and fails
the check.

**Seed requests don't freeze the game.** The request goes out as the input is committed, off the main thread, and
the seed is applied once it is needed:
- A player action (about 90% of inputs) holds until its seed arrives. The game keeps running frames and the action
  queue waits for it as it would for any slow action. Any other action that starts meanwhile waits too.
- A choice inside an action: the game awaits the choice's end signal, which now also awaits the seed.
- Other inputs (rewards, shop, rest, events, chests): the seed is applied the first time anything needs it: a number
  drawn from one of the seeded streams, a lazy pick, a card draw, a checksum, a save, or the room's segment
  boundary. Only then, if the answer hasn't arrived, does the main thread wait. Cosmetic randomness (screen shake,
  VFX, sound pitch, shop chatter) uses other generators and doesn't wait.

`seedserver.py --delay-ms 150` stands in for a slow network. Three ranked bot runs (Silent with 3 quit-and-continues,
Necrobinder, Defect) used 2,605 seeds. 2,587 were applied while an action or choice held, with the game still
running. The main thread waited 15 times, 2.2 s in all:
- 3 Continues, which happen during loading anyway.
- 7 chest openings, which roll their rewards at the click.
- 5 events whose next roll or save came right after the click.

All 105 checks pass, and the audit accounts for every seed across both rounds of test runs (4,315).

**Accounts and registration** came next (part 11).

## Part 10: the Crystal Sphere has no hidden layout

The Crystal Sphere minigame places every prize (relic, potions, card rewards, gold, the curse) when it starts, and
clicks only uncover cells, so a memory reader would know where everything is. Its own generator, which rolls what
the prizes give, was never reseeded either. In ranked mode now (`SphereLayout.cs`), before each click takes effect,
with that click's seed:
- Every prize with no uncovered cell moves to a random spot among the still-hidden cells, biggest first. A prize the
  player has seen part of stays put. If they can't all fit, they stay where they were.
- A card prize shows its rarity only on its top row (the banner; the frame is the same for every rarity). The
  rarities of card prizes whose top row is still hidden are shuffled among them, so a card prize's rarity is decided
  when its top is first uncovered, even partly.
- The minigame's generator is reseeded, so what the prizes give is rolled from the last click's seed.
- The prize pictures under the fog move with their prizes, and card banners are repainted.

**Results.** A test option, `--test-prefer-event=CRYSTAL_SPHERE`, makes ranked lazy event picks take the event
whenever the game allows it (the verifier needs it too, to pick the same event). Two ranked bot runs, one with the
local secret and one with the seed server at 150 ms of latency, re-laid the grid at all 6 clicks. All 68 rooms pass,
and the replays rebuild the same layouts. Every picture ended up at its prize's cell.

## Part 11: accounts and run registration

Following the design doc, the prototype server (`tools/seedserver.py`) now knows who is playing.
- **Accounts:** on first launch the mod makes an ECDSA P-256 key pair in the game's user folder
  (`RankedAccount.cs`); no login. The public key is the account. Every request is signed with the private key, and
  the server accepts a request about a run only from the account that registered it, so nobody can add runs or
  losses to someone else's record.
- **Registration:** a ranked single-player run registers as it begins. The server picks the run's seed (so nobody
  can choose a seed whose map they already know), derives the run's own secret from its master secret, and
  publishes the secret's hash. An account has at most one active run.
- **Seed requests** carry their number. The server serves only the next one, so a captured request can't be sent
  again; one that arrives ahead of an earlier one (the game asks without waiting) waits for it.
- **Continue** asks the server where the run's count stands. **The run's end** is reported with its result, and the
  server answers with the run's secret, which is then public: anyone can check it against the published hash and
  re-derive every seed.
- **The verifier** (`verify.py --seed-server URL`) fetches each run's secret, checks it against the hash, passes the
  secrets to the game (`--ranked-secrets=FILE`), and audits the server's log for the run. Secrets of runs still in
  progress need the server's admin token.

**Results.** `tools/seedserver_test.py` (9 tests) checks the server's rules: an honest run's secret matches its
hash and re-derives its seeds; forged signatures, edited bodies, another account's run, replayed requests and
registrations, and a second active run are refused; requests out of order wait; the server keeps everything across
a restart. Two ranked bot runs with 150 ms of latency (Silent with 2 quit-and-continues, Necrobinder) registered,
played the server's seeds (1,912 in all), and reported their losses. Both secrets match their hashes, all 70 rooms
pass, and the audit accounts for every seed.

**Still a prototype.** No display names, Steam verification, key backup or multi-device yet; registration and
Continue wait for the server (they are loads anyway); and the server is a single local process with a log file.

## Part 12: the server holds each input and the save

**Inputs in full.** Seeds don't depend on the input, so if the server logs only an input's kind ("a card was
played"), a cheater could ask for seeds with throwaway moves, search offline for the best moves against those seeds,
and submit that recording; every seed would still be used. So each seed request now commits the input in full: a
player action as the game sends it over the network (which card, which target), a local input with its index and
key, and the results of any choices made since the previous input. The verifier passes the server's log to the game
(`--ranked-inputs`), and the replay must make exactly the logged input with each seed.

Two details made live play and replay agree: a replay delivers choice results ahead of time, so a choice is noted
when the game takes its result (live: when it's synced; replay: when its wait ends); and choices that draw no seed
of their own (the card to upgrade at a rest site) go with the next input, counted from the start of each room.

**Saves on the server.** The game uploads every run save as it writes it (signed, in order, tagged with the seed
count), and Continue loads the account's active run from the server. The local save is only a cache: a save file
edited on disk is noticed and ignored. A finished run can't be continued. (Editing the loaded save in memory is not
stopped by this; the verifier catches it, as before.)

**Elites and fights follow the game's grab bag.** The game deals each act's elite list, weak fights and regular
fights from grab bags (every encounter once before any repeats). The lazy picks now draw only from what is left of
the current deal, plus the existing rule against the same or a tag-sharing encounter twice in a row.

**Results.** Three ranked runs (one with 4 quit-and-continues) pass all 105 rooms with every input checked against
the server's log. Changing one logged card play makes its room fail, naming the seed and both inputs. A run whose save
file was edited (+500 gold) before each Continue played on from the server's copy and passes all 53 rooms (and won);
a run whose loaded save was edited in memory is flagged at all 4 Continues. `seedserver_test.py`: 10 tests pass.

## Part 13: the server verifies runs itself

The game uploads each room's recording to the server as it archives it (the replay and its sidecars, in order with
the seed requests and saves), and the end state when the run ends; the run's finish is sent only after them. A room
can't be replaced once sent, and nothing is accepted after the finish.

With `--verify-game`, the server verifies each finished run in the background, one at a time, with `verify.py` and
the pinned game: every room must replay, every input must match the server's log, every seed handed out must be
used, and the claimed result must match the recorded end state (checked first, without the game). The outcome is at
`GET /verdict?run=` and in `GET /runs`: active, pending, verifying, verified or failed (with the rooms that failed).
Runs that finished before a restart and have no verdict are queued again.

**Results.** An honest run with 4 save-and-quits: verified (37 rooms, 1,295 seeds, 109 s). A run whose loaded save
got +500 gold at each Continue: failed, naming the 2 rooms and the gold difference. `seedserver_test.py`: 11 tests
pass, covering segment uploads (no replacing, no foreign accounts, no odd names, nothing after the finish), a run
with no end state, and a false win claim.

**Upload retries.** Uploads (rooms, saves, the result) go through an outbox on disk (`ranked/outbox` next to the
account key), one file each, sent strictly in order. A failure to reach the server, or a server error, is retried with
backoff (0.5 s doubling to 10 s) and holds back everything after it; a refusal (4xx) is final. A newer save replaces
the run's queued older ones. What's left at a quit or crash goes out on the next launch: registering a new run and
Continue both wait (up to 15 s) for the outbox to empty, and don't go ahead if it won't. Tested with the server's
`--fail-uploads P` switch: with 40% of uploads failing, a run with 4 save-and-quits retried 50 times and was verified.
With every upload failing, a winning run closed with 52 uploads left on disk; the next launch sent them before
registering its own run, and all three runs were verified.

**Main menu.** The menu no longer waits on the server: it comes up at once and asks in the background whether the
saved run can be continued, holding Continue and Abandon Run greyed out with "Checking the ranked server…". If the
server can't be reached it says so (and how many uploads are waiting on disk), with a Retry button; once the server
answers, Continue works as usual. If the server has no active run (the save is from a finished run), Continue is
hidden and a new run can start. Tested windowed with the server down, then brought up and Retry pressed (test
switches `--test-menu-screenshots`, `--test-press-retry`, `--test-quit-after`).

**Muted.** `--mute` forces the game's volume to zero; `verify.py` and `botrun.py` always pass it, since the game plays
sound even with `--headless`.

**Abandoned runs.** Abandoning a ranked run, from the pause menu or from Abandon Run on the main menu, sends
`POST /abandon`: the server records a loss marked as abandoned, and doesn't verify it (a loss can only hurt the
player's record; and a run abandoned mid-run has a death no input caused, which a replay can't reproduce). Tested
with the bot abandoning through the pause menu on floor 4, and with the main menu's Abandon Run on a run cut off
mid-way: both show on the server as a loss, verdict "abandoned", and the local save is gone.

## Part 14: records and leaderboards

**A run's board is proven, not claimed.** The fresh-start check rebuilds the run from the recorded character,
ascension, acts and modifiers and requires the same start, so it now reports those settings (and the game version),
and the server takes each run's board from there. Verification also fails a run whose first room is missing or whose
recording is of another seed than the one registered. An abandoned run isn't replayed in full, but its first room is
still checked for its settings: otherwise a run registered as A5 and played as A10 could be abandoned whenever it went
badly, keeping the A10 streak. An abandoned run whose start was never sent counts as a loss on every board.

**Rules.** A win counts once verified. Every other finished run is a loss: a loss, an abandoned run, a failed
verification. A run being verified counts for nothing yet. Boards are split by character, ascension, mode (standard;
daily; custom with its modifiers) and version; any of them can be left open (all characters at A10, say).

- `GET /leaderboard?ascension=10&mode=standard[&character=&version=&min_runs=10]`: the highest win rates among accounts
  with at least `min_runs` runs on that board (`MIN_RUNS` in `seedserver.py`, 10 for now: raise it as more people play),
  and the longest streaks. With fewer than 10 players ranked by win rate, `fewerRuns` fills the list up to 10 with
  players who have fewer runs; the page shows them below the ranked ones, without a number. Until 24 December win rates were ranked by a 95% lower bound instead.
- `GET /profile?account=FP`: overall record, record and streaks per board, runs in progress or being verified, and
  the full history with links to each run's log, secret and verdict.

Dread mode arrived with v0.115.0 and is another mode on the same boards (part 19).

**Results.** `seedserver_test.py`: 13 tests, including the record rules (a failed win is a loss; an unproven abandon
breaks streaks on every board; runs being verified don't count). End to
end: a verified Defect win and a Necrobinder run abandoned on floor 4 (settings proven from its first room) show as
1 win and 1 loss, on their own boards.

## Part 15: names and the leaderboard page

(Since 25 December 2026 names can repeat, and new accounts get the Steam name.)
**Names.** `POST /name` (signed) sets an account's display name: 3 to 20 letters, digits, spaces, _ or -, unique
ignoring case, changeable. Boards and profiles show it next to the fingerprint, the part nobody can fake. In ranked
mode the main menu has a small panel at the bottom left: the name (filled in from the server), Save, the account's
fingerprint, and a Leaderboard button that opens the player's profile page in the browser. A refused name says why
("that name is taken").

**Only standard and Dread runs are ranked (24 December).** Before, a daily run or custom game started with the ranked
switch on was registered too, and played on the server's seed. A daily must keep the seed everyone else plays, as its
score goes to Mega Crit's leaderboard; a custom game may have a seed the player typed in. The mod now starts both
unranked (`RankedStart.CanBeRanked`), which leaves every roll to the game, and the server refuses to register them.
`--bot-start=daily|custom` makes the bot start one from its own screen.

**Page (rebuilt 24 December).** Portraits pick a character, buttons an ascension or Dread (the first view), which counts
as a level of its own. A player's page has the same filters, with their record and ranks for that choice and the split by character and by
ascension. A streak counts only the runs the filters match, so losing with Ironclad doesn't end a Silent streak. The
address holds the choice, so a view can be linked. The art comes from the game through `tools/gameart.py` into `play/art`
and is never committed (Mega Crit's copyright: ask before hosting it publicly); without it, letters stand in.
`tools/demoboard.py` makes up players to see the page full. The first version, below, had plain tables.

**First page.** The server serves `tools/leaderboard.html` at `/`: filters for ascension (A10 by default), character, mode,
version and the minimum runs; the win-rate board (with the confidence-adjusted rate it ranks by) and the streak board
side by side; and each player's profile (record, current and best streak, per-board breakdown, full run history with
links to each run's verdict, log and revealed secret). Player text only goes into the page as text.

**Tested** with made-up demo data (7 players, 180 runs) in the browser, and in the game: a taken name was refused
with its reason, a free one saved and showed on the server. `seedserver_test.py`: 14 tests.

**Playing a ranked run yourself.** `tools/playranked.py` starts the pinned game copy with a private profile in
`play/` (gitignored): Steam off, seeded once with copies of your settings and modded progress, and its own ranked
account key. Start the server first with `--secret-file play/server/secret.txt --log play/server/seeds.jsonl
--verify-game game-ref/v0.111.1/SlayTheSpire2.exe`, and the log viewer with `--appdata play/appdata`.

**Watching the rolls.** With `--log-rolls` (the launcher passes it) the mod writes every gameplay random number to
`logs/rolls.jsonl`: the stream (CombatTargets, Shuffle, Rewards…, or "own" for a monster's, event's or the mod's own
generator), the call and its result, the game method that asked (past shuffle and grab-bag helpers), and the seed
number and input it came from. It patches the nine `Rng` primitives with read-only postfixes; cosmetic `Rng.Chaotic`
is left out and screen-only callers (map drawing, effects, backgrounds, music) are tagged. The log viewer has a
"Random results" panel grouped by seed, with a filter and a toggle for screen effects, and links to the server's seed
log and verdict for the run. The verifier never passes the flag.

**First human ranked run** (Silent A0, a win, server answering 100 ms late): verified, 48 rooms, 1,009 seeds all
used. Only 8 seeds made the game wait (event and chest choices, about 0.1 s each, 0.7 s in all); the player didn't
notice them. It also found a bug: a server started with a relative --log path sent room paths the verifier's game
(running from its own folder) couldn't open, failing every room. Paths are now absolute.

**Seeds on demand.** In combat the game takes a consistency check after every action, and that check reads the
random state, so holding each card play until its seed arrives was what made a Strike wait. Now card plays, potions
and choices inside them don't ask for a seed: their input joins a batch, and the batch is committed (sent as one seed
request, the inputs joined with " | ") the first time anything needs fresh randomness: a random number from a seeded
stream, a draw, a pick, a new monster or event generator. Checks and saves read the state as it is. End turn, map
moves, rewards, events, shops, chests and Continue nearly always use randomness, so they commit at once and hold
until the seed is back, as before. The verifier commits at the same points, so it checks each batch against the
server's log. Inputs left in a batch when a room's recording ends (a quit right after a Strike) had no random outcome;
both sides drop them. Recordings made before this change need the build they were made with.

Measured on bot runs with 300 ms of lag (2 runs each, 66 floors): seed requests per floor fell from 26.5 to 13.8.
Actions held before running fell from 1,743 to 702 (the rest are end turn, map moves, rewards and the bot's own
per-turn console command). Card plays no longer wait, except when one needs randomness partway (a Lightning target,
a draw): 207 such freezes of about 0.3 s, roughly one card play in four. Three bot runs (Necrobinder, Defect, Silent)
were verified by the server, and swapping two card plays inside one logged batch failed that room.

**Continue keeps the room.** The game saves when a map node is picked, before the next room's content is chosen,
and Continue used to draw a seed of its own, so re-entering the room chose again: a player could quit until an easy
fight came up (found in a human run: Ruby Raiders, then Overgrowth Crawlers, then Nibbits on one floor). Now the
server returns, with the save, the seed in effect when it was written (one the client was already given), and
Continue resumes from it without a new draw: the same fight, event or treasure and the same opening hand. Every input
after Continue still gets a new seed, so a restarted fight goes differently from the first try from the first action
that uses randomness. A bot run with five save-and-quits (three mid-fight, one on rewards, one on the map) kept every
room and was verified.

**Continue resumes a fight where it was quit.** Keeping the room still let a player restart a fight: quit after a bad
draw, continue, and every move from then on got a new seed. Now Continue plays the fight back to where it stood.
The server's answer to Continue also carries every seed it handed out since the save (with the inputs it logged for
each; the client had all of them already) and the room as last uploaded (for a machine without its own copy). If the
continued room starts from exactly the quit room's starting state (the save is that room's entry, nothing was saved
inside it), the game makes the recorded moves again in order, answers the recorded choices instead of showing them,
and gives each batch of inputs the seed it took the first time, as long as its inputs match what the server logged.
The player's own clicks wait until it is done (it runs at four times speed). The new recording holds the whole fight
from the room's start, as if it had never been quit.

The verifier holds a continued fight to this: when a room quit mid-fight is continued from its start, the next room
recording must use the quit room's seeds first, in the same order (`RoomResume.Resumable` picks out such rooms). A client that starts the fight over
instead fails that room. Runs recorded before this change that quit mid-fight fail the check too.

Tested with bot runs against a local server (300 ms lag): Silent, Defect and Necrobinder runs with seven mid-fight
quits between them each came back with the same HP, enemies, hand, draw pile and discard pile as at the quit, reused
the old seeds (2 or 3 each) and went on with new ones; quits on the rewards screen and the map were left as before.
All three runs were verified. A client made to start the fight over instead (`--test-skip-resume`) failed
verification on the quit room ("seeds before the quit [16,17], after continuing [18,...]").

**Continue resumes any room where it was quit.** The game saves only on entering a room, after a won fight and after
a finished Ancient, so quitting partway through an event, a rest site, a shop or a treasure room also put the player
back at the room's start, where every input got a new seed: pick an event option, see a bad outcome, quit, and pick
again (or another option); reveal Crystal Sphere tiles, quit, and reveal them again. The fight resume now covers every
room (`RoomResume.cs`): the quit room's recorded inputs (event options, rest options, purchases, chest, relic picks,
Crystal Sphere tools and tiles, rewards) and moves are made again in their recorded order, each with its old seed,
behind a "Resuming where you left off…" cover that keeps clicks off the room. Rest options and the chest go through
their buttons, so the screen updates as after a click (the button for a taken rest option would otherwise stay
clickable, and the chest could be opened twice). The verifier's rule is the same as for fights, for any room quit
before it was left: the continued room must use the quit room's seeds first.

This also fixed the save point after Continue. Saves were tagged with the next seed number, but right after Continue
the game saves again while the seeds drawn in the quit room are still ahead of the save's own; the server took that
as a newer save point, and a second quit in the same room came back to a room rolled from a different seed (an event
with other options). Saves now carry the seed in effect, as the offline mode's did already.

Tested with bot runs against a local server (300 ms lag) and a new quit point, `room@F[:N]` (quit after the Nth input
of a room that isn't a fight), plus `--bot-rich` (a recorded `gold` from act 2 on, so the Crystal Sphere can come
up): a Silent run with 11 quits (events, shops, rest sites, treasure rooms; one Ancient, saved as finished, correctly
left alone) and a Defect run with 12 (the same kinds, a fight, and the Crystal Sphere twice: after its option, and
again three tiles into the grid) were both verified, every quit room resuming where it was. A client that starts
quit rooms over (`--test-skip-resume`) failed on all four of its quit rooms.

Event sweep: `tools/eventsweep.py` runs one bot run per event (57 of the 59; War Historian Repy never appears),
steered there (`--bot-sweep-event=ID@ACT`: a recorded act jump, "?"-seeking map moves, `--test-prefer-event`), and
quits after the first input of the event and once in any fight it starts (after every input since part 19); each run is then verified. On the old build, 47
passed. On the build with the fixes below, 49 passed: Punch Off crashes the headless game, and 6 events never came
up for the bot (Unrest Site, Trash Heap, Colorful Philosophers, Zen Weaver, Reflections, Relic Trader).

Then all 7 passed. Punch Off's brawl loops forever on skipped waits, which froze headless verifiers; verifiers and bots
now skip it (and the transform preview's card cycling, the one other loop like it). Three events are locked behind
timeline epochs a fresh profile lacks (Trash Heap, Reflections, Colorful Philosophers), so sweep runs reveal them;
Unrest Site (70% HP or less) and Relic Trader (5 tradable relics) get recorded console commands at a fight's start;
Zen Weaver's earlier miss was a bot failure; and the test option now also takes an event the game had passed over.

## Part 16: holes found while testing quits and picks

- **Picks drew no seed of their own.** Relic and event screens (New Leaf's transform, an event's card pick) don't
  send the choice context's end signal that picks inside cards do, so what came after the pick was rolled from a seed
  the client already held while the screen was open; a memory reader could try every option. Every synced pick is
  now an input (`choice:pick`), waiting in the batch until something random needs a seed.
- **Events and monsters rolled from streams seeded once.** 42 events (Crystal Sphere, Morphic Grove, Neow...) and
  one monster roll from their own `Rng`, which the mod mixed the seed into only when it was built: everything such an
  event rolled followed from the seed in effect when its room was entered. These streams are now remixed with every
  seed and a draw from one waits for a pending seed, like the run's own streams.
- **Continue gave rewards twice.** Replaying taken rewards on Continue took them directly, so the rewards screen
  still showed them and they could be taken again. They are now taken through their buttons (as rest options and the
  chest already were). Continue also replays a quit room with only that room's own seeds: the seeds drawn since the
  save included those of a room quit earlier (after the fight's save) that wasn't resumed. Bot quit point
  `taken@F:N` tests this.

Less waiting:
- **Rest sites open at once.** A map move into a rest site and rest options wait in the batch like card plays. Every
  other room rolls as it's built (chest rooms pull their relic from the bag), so a move there still asks at once. The
  inputs left in the batch are dropped as the next room is built, live and in the verifier alike; a roll in such a
  room before any input asks for a seed is logged as a warning (none in testing).
- **Card plays ask at once without being held.** The card plays while the answer travels; the seed applies at the
  next point that needs it (a random number, a draw, the next action, a save), and checksums no longer apply it, so a
  Strike doesn't wait at its checkpoint. Offline play, resumed rooms and the verifier queue their seeds the same way,
  so every mode applies each seed at the same point. Bot runs at 300 ms: frozen time per card fell from 62 to 49 ms
  (bots play far faster than people, who give the answer more time to arrive).

Verifier fixes: a quit room's replay may run past the quit (an option that starts a fight reaches the turn start
only in the replay), so checkpoints after the last recorded one are ignored there; an input is played only once the
replayed actions before it have run (a bot's console command queued during the enemy turn took the next input's
seed); nothing pending carries over between rooms.

Tested against a local server (300 ms): full runs on each step (all verified), two runs quitting after taking
rewards on six floors (verified), two quitting in every non-fight room (23 quits, 7 in rest sites; one verified, the
other failed only on an Ancient quit right after its option, where the bot answers the card prompt synchronously
through the game's test selector and the Ancient saves before its choice is recorded; a player's answer comes from
the screen, as in the verifier), and the event sweep above.

**Ranked play on screen** (replaces the account panel and the giving-up after two minutes described above)
- **Outages never lose a run.** Seed requests retry until they get through. After 5 s a popup says the run is paused
  and safe, with Try now and Save and quit. If a card needs its seed partway through, the main thread waits, but the
  window stays alive with the same message, and closing it keeps the run. A card played while the connection is
  failing is held before it starts, so that is rare.
- **Quitting with seeds on their way.** The room's recording lists the inputs still waiting (`unsent`); Continue sends
  the ones the server never got before anything else. Without that, a number already in the recording went to another
  input, and quitting on the rewards screen during an outage failed the run's check.
- **Closing the window** writes the room's recording first, as Save and Quit does. A crash still loses it: the room
  starts over and the run fails its check.
- **Top bar:** a trophy; hover or focus says it is an online ranked run. "Waiting for server" appears after 1 s. In an
  unranked run it is faded with a red line.
- **Character select** has a Ranked switch that remembers its setting. If a ranked run can't be registered the player
  picks Try again or Play unranked; it no longer starts an uncounted run silently.
- **Abandoning** a ranked run says it is a loss and which streak it ends.
- **Main menu card:** name, record, streak and last run; the name box and account code show only while editing.

Testing: `--test-ui-steps=SEC:STEP,...` and `--test-ui-screenshots=FOLDER` walk through the screens; the server's
`--outage-at K:SECONDS[:logged]` goes silent at seed K; the bot's quit point `waiting:N` quits while a seed is overdue.
Four bot runs with 8 to 9 planned outages each and 14 quits during them all verified. The verifier now lets a card
played just before a quit run before it counts unused seeds.

## Part 17: later acts are decided on entering them

The game fixes acts 2 and 3 at run start: each act's boss (both, in a double boss act) and Ancient are picked then, and each act's map
is built from the run seed and the act's number. The client knows the run seed from the start, so a memory reader or
a map tool could plan the whole run in act 1. Now (`ActRolls.cs`):

- **Boss and Ancient** are rolled when the player enters the act, from the seed of the input that led there. The
  values from run start stay in memory but mean nothing.
- **Maps** of acts 2 and 3 are built from that seed too, as is a map rebuilt or changed later in those acts. Act 1
  keeps the game's own rolls: the player sees them at once.
- **Odds** are the game's. It shares some Ancients out among acts 2 and 3 at run start and doesn't save the deal, so
  the deal is made again until it agrees with the Ancients already met. A simulation of 300,000 runs found no
  difference from dealing once. New players still meet each unseen boss first, the game's own rule, so for them the
  next boss can still be known ahead.
- **The first seed given out for entering an act decides it.** The game's last save is after the boss fight, so
  quitting on the new act's map goes back to the boss's rewards and enters the act again with a new seed. A bot run
  got another Ancient that way (Pael, then Tezcatara), so a player could have quit until they liked the act. The game
  finds the first seed in the server's list of seeds since the save; the verifier finds it from the recordings and the
  server's log. Saving on act entry instead was tried and dropped: a quit during the fade-in still beat the save, and
  the verifier couldn't tell which side of it a quit fell on.

**Rules version.** A run keeps the rules it was registered under, so runs under way don't change. The server records
the version (1 when missing, 2 from here on), gives it to the client with every Continue, and refuses to register a
client that doesn't send the current one. The verifier takes it from the server's log, not from the recording.

**The Architect.** The scene after a win picks its lines by the profile's win count, which the verifier doesn't know,
and some versions have one more line to click. An Ironclad win on a profile with an earlier win failed its check on
that last room. The verifier now shows a version with as many lines as were clicked.

**A fight won while a turn starts.** Hellraiser plays a Strike as it is drawn, so a boss can die before the turn has
finished starting. The verifier then made the next map move too early and the room failed (found at an Ascension 10
double boss; older builds do the same). It now waits until the fight is over and saved.

Tested with bot runs that save and quit around both act changes: two wins and an Ascension 10 loss, all verified,
with every re-entered act the same as the first time. The run above that got a second Ancient now fails at that room.
A real win from before this change still verifies under rules 1, and fails if the server's log calls it rules 2.

Still fixed at run start: which three easy fights each act can open with, and which fights are in its pool; only their
order is decided late.

## Part 18: each game profile has its own ranked account

The account key, the upload queue, the ranked switch and the note that a saved run is unranked used to be shared by the
game's three profiles. So a ranked run left on profile 1 could be continued as unranked after an unranked run on
profile 2, and continuing it on another profile numbered its recordings from 1 again. Now each profile is an account
of its own, in `ranked/<platform>/<player>/profileN`, with its own name, record, streak and run in progress.

- **An existing account** moves to the profile in use when the update first runs. The others start new ones.
- **Deleting a profile** doesn't touch its account: a new profile in the same slot keeps the name, record and run, so
  the game offers no quick way to drop a bad record. A ranked run whose save is gone (a deleted profile, or an unranked
  run that took its place) is fetched from the server when the menu opens, and its recordings go on from the server's
  last number.
- **Switching** drops what the menu knew, ignores answers still on their way for the other account, and keeps sending
  each account's queued uploads with its own key.

Tested with `--bot-switch-profile=F` (quit a ranked run, play unranked and then ranked on profile 2, come back and
finish) and `--bot-delete-profile=F` (delete the profile mid-run, then continue), also with 60% of uploads failing.

## Part 19: game version v0.115.0 (public beta) and moving to the next one

The mod is now built for the beta, v0.115.0 (commit 5b7e59a8). Earlier parts describe v0.111.1; commit `ad02ea8` is the
last build for it.

**What the update broke.** The build found the renamed code; starting the game found one hook whose method now returns
something else (`RunManager.OnEnded`). Test runs found that the game's bot now takes shop items without going through
the shop, so its purchases weren't recorded. A player's clicks were; they are now logged where the purchase happens,
because the game can refuse a click. Custom games are now a flag on another mode, no longer a mode.

**Randomness.** Every changed or new use was read (`tools/gamediff.py`). All of it draws from streams that are reseeded
on every input, the new `NonCombatGeneration` included, and nothing new is rolled before the player could act on it.
Dread's dominions are not random: they follow the act's boss, which we roll on entering the act.

**Dread** is a mode of its own on the boards and in the menu's record (always Ascension 10). Blitz is never ranked.

**All of the mod or none of it.** The mod only runs on the version it was built against, with every hook in place
(`Compatibility.cs`). Otherwise it takes its hooks out, the game plays as usual, and the main menu says ranked play is
off. If the game is so different that the mod can't load at all, the game reports that itself.

**Several versions on one server.** Each run is registered with its game version. The server takes `--verify-game` once
per version, verifies each run with its own version, and refuses new runs on versions it has no copy of.

**Results.** Eight bot runs verified: standard and Dread, Ascension 0 to 10, two of them with the new character, one
Dread run into act 3 with a save and quit, one
profile switch and one deleted profile; every seed used exactly once. 17 server tests pass.

**Events.** The sweep used to quit only after the first input of an event (plus once in its fight or rewards), not
after every one as described earlier, on v0.111.1 too. Now it does, against a real server 100 ms away, and fails if a
quit is missed. It goes straight to "?" rooms with the game's debug travel, which keeps the normal entry and save, so a
bot run takes about 25 seconds. `EVENT:OPTION` picks the option, and `rolls.txt` lists every random number with its seed.

The five new events pass with every option taken. What each draws, and from which seed:

| Event | Drawn on entering (the map move's seed) | Drawn on a choice (that click's seed) |
|---|---|---|
| Wuppy in Trouble | nothing | Ignore: the potion |
| Waterfall of Obvious Secrets | nothing | Beat up: the relic; Negotiate: the card |
| Museum of Torture | the relic on display | Take: the curse |
| Shrine of the Warlord | nothing | nothing |
| Thermae Nonupeipe | the relic offered, shown at once | nothing |

The Museum's relic is drawn two clicks before it is shown, but those clicks offer no choice.

The older events were swept the same way, with one option each. That found two bugs, both in the Fake Merchant (a shop
inside an event) and both older than this update, because the game's bot always walked past him:

- **Buying from him failed verification.** The replay looked for his goods in shop rooms only.
- **Throwing a Foul Potion at him failed verification.** That starts a fight, and the replay queued the fight's moves
  before it had begun, so the game cancelled them.

Two failures were the test's own. The bot chose "Fight" again just after winning, on a button players find disabled. And
the test server refused connections when many games connected at once (its queue held 5; now 128).


**Shops.** `eventsweep.py SHOP` buys cards, relics and potions and removes a card in one shop, quitting after each step
and with the removal screen open. After each Continue it compares gold, stock, prices, deck, relics and potions with
what they were. They matched every time, also with The Courier (`SHOP:COURIER` buys the
replacements from the same slots, up to four times in a row), Membership Card, and relics that open a screen when bought (`SHOP:CAULDRON` stocks that one). Two fixes came out of it:

- **A dead rewards screen.** Leaving some of Cauldron's potions and then quitting brought its screen back on Continue
  with its rewards already dealt with, so it could be neither used nor closed. The replay now skips rewards through the
  screen's own button.
- **Refused purchases.** The shop silently refuses a purchase while another is still being carried out. The replay now
  waits for the last one. (No test hit this.)

Asking the server for the run to continue is now tried three times; one lost request used to be reported as "can't
reach the server". The bot can't enchant with Kifuda (it confirms with no card picked), so that relic is untested.

**Rest sites.** The two new options, Restore (Wuppy) and Evolve (Byrdpip), were each quit during their animation and
again once done (`eventsweep.py REST:RESTORE REST:EVOLVE`). Continue finishes the option, once, and both runs verify.
The relics came from the console, at 0 HP and ready to evolve.

**Relics that open a screen.** The changed ones, quit with their screen open and then finished after Continue: Astrolabe
and New Leaf (transform), Pael's Growth and Royal Stamp (enchant), Yummy Cookie (upgrade), Scroll Boxes (choose a
bundle), Kaleidoscope and Toy Box (rewards, quit after each one). All verify. Royal Stamp was bought in a shop
(`SHOP:ROYAL_STAMP`), the others came from the Ancient that opens act 1 or 2 (`ANCIENT:RELIC`), as did Golden Pearl and
Large Capsule, which act at once. Massive Scroll is only offered in multiplayer.

The first try failed verification because of the bot: its selector answered in the same instant, so the event ended,
and saved, before the game had put the choice in the run's history. No player can do that through a screen, and relics
that act at once pass.

**Cheats, repeated on v0.115.0** with `tools/cheatcheck.py`, beside an honest run that passes:

| Cheat | Result |
|---|---|
| Gold added to the save as it is loaded | caught |
| Gold added to the save file on disk | ignored: the game continues from the server's save |
| `gold 77` in the console | caught |
| Starting a room over after quitting it | caught |

A later sweep found cheats that got through: a loss sent as a win, recorded console commands, a run of one act, jumps
across the map, rewards taken twice, too many cards chosen, and damaged files that hid a loss. All are now caught; the
full list is in the [cheat checklist](cheat-checklist.md). The replay alone now decides whether a run was won, the
verifier checks that each move is one the game's screens allow (`MoveRules.cs`), and a run's character, ascension and
mode are fixed when it is registered.

**A fight quit after only a choice started over.** Gambling Chip asks for cards before the player's first move, and only
moves counted as something to resume, for the game and the verifier alike: quitting then gave a new draw, as often as
one liked. A choice now counts (rules 3), and a quit with a second choice still open hands that screen back.

**Warnings, and what the first one found.** A verdict now lists what is odd about a run without failing it
(`tools/oddities.py`). The first check compares each quit room with the one continued from it: every number used after
the save must be used again, in order. Run over all earlier recordings it flagged the Gambling Chip fight, and also
ordinary runs: after a won fight's save, Continue brought the rewards back with new seeds, so anything a reward rolls
when taken could be rolled again by quitting. The recording now notes where in the room the game saved, and Continue
makes what came after it again with the same seeds, the move into the next act included.

**A potion drunk outside a fight failed an honest win.** The move names its drinker, and the game's anonymizing of
recordings misses that id, so in the replay the potion had nobody to act on. The verifier now finds the one player there
is; the honest run in `cheatcheck.py` drinks a Fruit Juice on the map.

**Seeds are followed in order (24 December).** The verifier used to compare two sets: seeds given out, and seeds the
recordings name. It believed the recordings about where each was used, so a changed game could start fights over and list
their seeds in the end file, which is never replayed, or as the start of empty recordings; or start a room from any older
seed. An outside test got such runs verified, a win among them. Checking that found a worse one: seed -1, which a game
records when the server refuses it a seed, was in neither set, so a run could stop asking and play on with a number the
player knows. `tools/seedchain.py` now walks through the rooms in order. A room must start from the seed in effect when
the last one ended, or at the save a quit went back to (the replay says which, not the recording); each input takes the next
number; and after a quit the same seeds come again first. It applies to runs under rules 3 and later. Over the recordings
kept from earlier tests it passed every honest run under those rules, and flagged each cheat that hides or picks seeds.

Seeds drawn after a won fight's save and not used again after a quit now fail a run too, from rules 4 on.

Quitting again while Continue is still playing a room back used to leave a recording of only part of it, and the next
Continue lost the rest. That recording is no longer kept, so the first one is played back again.

**Everything is unlocked in ranked runs (rules 4).** Unlocks came from the player's save, and nothing could tell a made-up
list. The run now starts with a fixed set (`RankedUnlocks.cs`); the profile isn't changed.
The profile also had a say in the first act (the game first shows one the player hasn't seen), and the verifier took either.
The seed alone now picks it.

**One input, one roll (rules 5).** A second outside test found that the next room could be rerolled. The game enters it by
itself after the choice on the map, from the last seed given out, and the verifier only checked that a path led there. Any
input in between was another try: a choice taken back (which only games with several players can do), the same room
again, another one. The enemies' turn after End Turn had the same hole. Now the verifier wants exactly one choice for each
move and nothing after it, and no input in a fight outside the player's turn (`MoveRules.cs`). An honest player could also
make such an input, with a second click while the first waited for its seed, so the game ignores those clicks
(`Departure.cs`); that is why it needs a new version of the rules. Inputs count again once the next act
is entered, or after the last act the Architect's room: whole runs found that the first version ignored the first click of
a new act. The replay also waits for a fight's rewards before
doing what the player did after the fight: a potion used on the rewards screen could come too early and fail an honest run. A
move queued just after End Turn, which the game cancels but the recording keeps, no longer hangs the replay. Continue had
the same mistake, and worse: it made that move in the next turn with another move's seed, so an honest run with a late
click and then a quit in the same fight would fail. Both now leave such moves out (`RoomResume.CancelledByEndTurn`).

**The top of the draw pile (rules 6).** A third outside test read the draw pile from memory and knew what Havoc and Distilled
Chaos would play, every time. A card asks for its seed as it is played, but the seed is applied where something random
first needs it, and these take the top card without a random number, so they took it in the order from before the move. The
seed is now applied before each such step, in one place that every draw and automatic play goes through
(`DrawPileTop` in `DrawOrder.cs`), and before Ki Chant and I Am Invincible look at the pile themselves. That place also covers a
gap the test didn't name: Stratagem asks for a card in the middle of a draw, and the rest of the draw came in an order
known before the choice. `--test-peek` counts how often the pile in memory was right.

**Rerolled card rewards.** Driftwood lets each card reward be rerolled once. The verifier took only the reward's first answer
from the recording, so the pick after a reroll was never made and an honest run failed; Continue had the same mistake. Every
answer now comes from the recording (`CardRewardAnswers.cs`). The game also keeps the list of options it made at first, so a
changed game could send the reroll again and again; each answer must now be a card or option on offer at that moment.

**Quitting while the server was away could fail an honest run.** Moves whose seed requests never got through are sent at the
main menu. The menu can check the server twice at the same time, and then each check sent them and noted their seeds, so
Continue gave every later move the wrong one. The checks now run one after the other.

**A click could overtake an action that waited for its seed.** A chest's relic (War Paint, which upgrades two random cards) was
held for its seed when the player clicked Proceed. Leaving a chest is an input too, but doesn't wait in the queue, so the
relic rolled from its seed, and the replay, which does things in order, didn't agree. Such clicks (chests, shops, rewards, events,
rest sites) are now ignored until the action has its seed.

**Choices before a rest site reached no log.** A rest site rolls nothing on entry, so moving there asks for no seed, and inputs
still waiting for one were dropped with the move: mostly the card just picked from a fight's rewards. The recording had
them, the server's log didn't. The move now asks for a seed if something is waiting.

**A loss couldn't stay hidden, but it could stay unchecked.** A claimed win counts for nothing until it is checked, and nothing
limited how long that took. See `MAX_ROOMS` and `CHECK_SECONDS` in `tools/seedserver.py`.

**Not solved: a run that crosses an update.** A run started on one version and continued on another would be verified
with the version it started on, and fail. Until the mod stops that, finish or abandon a ranked run before updating.

### Moving to a new game version

See the [checklist](game-update-checklist.md). `tools/gamediff.py` lists what an update changed and what to test.

## Next steps

1. ~~Recorder mod~~ and ~~headless playback check~~: done (part 2).
2. **Many real combats:** Ironclad and Necrobinder wins verified; record runs with the other characters and confirm zero
   divergences across all of them.
3. ~~Event-started fights~~, ~~crash handling~~ and ~~isolated verifier profile~~: done (part 4).
4. ~~Whole-run log~~: done (parts 5 to 7), through acts 2–3, bosses, victory, Crystal Sphere and save and quit.
   Next: real (non-bot) runs with the new recorder; `tools/logview.py` shows what it logs while you play.
5. ~~Clock-RNG probe on whole runs~~: done (part 5).
6. **Ranked randomness:** per-input seeds work and verify (part 8). Choices inside actions draw seeds too, and the draw pile
   has no hidden order, and hidden run-start rolls are made when used. A local seed server holds the secret, the verifier
   audits its log, and seed requests don't freeze the game (part 9). Accounts and run registration work (part 11). The server holds each input in full
   and the latest save (part 12). The server verifies finished runs itself (part 13)
   and keeps records and leaderboards (part 14), with names and a page (part 15).
7. ~~Crystal Sphere hidden layout~~: done (part 10).
