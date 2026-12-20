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

- `mod/ReplayRecorder` records: after every single-player combat it archives the game's own `replays/latest.mcr`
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

### Rough cost

At about 45 s for a full run, one core checks roughly 80 runs an hour. Ordinary cloud machines run several
verifiers at once, and runs need no ordering, so checking scales by adding machines.

## Next steps

1. ~~Recorder mod~~ and ~~headless playback check~~: done (part 2).
2. **Many real combats:** Ironclad and Necrobinder wins verified; record runs with the other characters and confirm zero
   divergences across all of them.
3. **Event-started fights:** load these through the event that starts them, so they play back.
4. **Crash handling:** run each fight in a supervised process and retry it once in a fresh process if it crashes.
5. **Isolated verifier profile:** run the verifier where it cannot see any player's saves.
6. **Whole-run log:** extend recording to out-of-combat actions and choices, then confirm a full run can be replayed
   from the starting seed.
7. Test the `MonsterModel.Rng` → `Rng.Chaotic` fallback and the `Niche` stream for hidden non-determinism.
