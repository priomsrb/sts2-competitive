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

## Next steps

1. **Recorder mod** (`mod/`): a minimal mod targeting `net9.0` that references `sts2.dll`, `GodotSharp.dll` and
   `0Harmony.dll` from the game folder; enables `CombatReplayWriter` for every combat in single-player and writes
   each replay to disk.
2. **Playback check:** load those replays through the same path as `RunReplay`, under `--headless`, and confirm
   zero checksum divergences across many real combats.
3. **Whole-run log:** extend recording to out-of-combat actions and choices, then confirm a full run can be replayed
   from the starting seed.
4. Test the `MonsterModel.Rng` → `Rng.Chaotic` fallback and the `Niche` stream for hidden non-determinism.
