# Moving to a new game version

What to do when the game updates, and what to test. Add to it whenever an update breaks something not listed here.
`tools/gamediff.py` lists what changed; this file says what to do about it.

## 1. Set up

1. Finish or abandon any ranked run first: a run that crosses an update fails verification.
2. Let Steam update, copy the game to `game-ref/vNEW` without its `mods` folder, and add `steam_appid.txt`.
3. Decompile `sts2.dll` into `decompiled/sts2-vNEW` (the command is at the top of `tools/gamediff.py`).
4. Run `python tools/gamediff.py decompiled/sts2-vOLD decompiled/sts2-vNEW > diff.txt`.
5. Set `GameDir` in `RankedSpire.csproj` and the default `--game` in `tools/playranked.py`, and build.
6. Start the game once. The log must say `loaded; patched N method(s)` with no hook errors.

## 2. Read the diff

- [ ] **Randomness:** for every entry, is it rolled before the player sees it or could act on it? "Own generators" need
      handling in the mod.
- [ ] **Input, save and replay code:** for each changed file, does the replay still make this input the way a click
      does? Look for new conditions that refuse an input, and new things that must finish before the next one.
- [ ] **Hooked classes:** the build finds renamed methods, not ones that are now called at another time or no longer
      called at all.
- [ ] **New kinds of input:** a new screen, button, rest site option, room or mode must be recorded and replayed.

## 3. Test

Read everything that changed, then run one of each kind plus anything unusual. Reading covers rare paths a bot never
takes and shows what needs a test; only running shows whether quitting and replaying work.

Everything runs headless and silent, in private profiles, against a server with 100 ms of lag. Independent parts can run
at the same time; about 6 to 8 games at once worked.

- [ ] **Server:** `python tools/seedserver_test.py`, `python tools/cloudserver_test.py` (the server in `server/`; about 20 seconds
  each) and `python tools/seedchain_test.py`. Add the new version to `GAME_VERSIONS` in `server/wrangler.jsonc`.
- [ ] **New and changed events, every option:** `python tools/eventsweep.py --game EXE --out DIR EVENT:OPTION ...`. Add
      new events to `EVENTS` in it first. Read `rolls.txt`: each random number must come from the click that causes it,
      or from entering if the player sees it at once.
- [ ] **All other events, one option each:** the same command without event names.
- [ ] **Shops:** `SHOP:A SHOP:B SHOP:COURIER`, and `SHOP:RELIC` for each shop relic marked "opens a screen". Also
      `FAKE_MERCHANT` and `FAKE_MERCHANT:FOUL`.
- [ ] **Ancients' relics:** `ANCIENT:RELIC` for each one marked "opens a screen", and one or two that act at once
      (`GOLDEN_PEARL`). An Ancient's relic belongs here, not in the shop test.
- [ ] **Start-of-turn choices:** relics and powers that ask for cards before the player can move. Play each with
      `botrun.py --game-arg=--bot-relics=A,B --game-arg=--bot-save-quit=chosen:1,asking:3`: Gambling Chip, Toasty Mittens,
      Toolbox, Choices Paradox, and any new one.
- [ ] **Rest site options:** `REST:RESTORE REST:EVOLVE`, and any new option (see `BotRestTest.cs`).
- [ ] **Whole runs:** `tools/botrun.py` against a seed server, then `tools/verify.py --segments --allow-bot --seed-server URL`:
      every character, standard and Dread, ascension 0 and 10, some with `--bot-save-quit`, at least one into act 3.
- [ ] **Profiles:** `--bot-switch-profile=F` and `--bot-delete-profile=F`.
- [ ] **Cheats are still caught:** `python tools/cheatcheck.py --game EXE --out DIR` (5 minutes). It must exit with 0.
      [What we protect against](cheat-checklist.md) lists every cheat and its test.
- [ ] **Move rules still match the game:** `MoveRules.cs` repeats what the game's screens allow. If the update changed
      map travel, the rewards screen, card selection (`CardSelectCmd`) or the kinds of game action, compare them.
- [ ] **Checking without screens:** `LightCheck.cs` runs the game in its own test mode and puts back the rules that mode
      changes. Search the new code for `TestMode.` and `NonInteractiveMode.`, and for rules that now go through a screen
      or an animation (`SignalName`, `N...Instance.`). Add any new one to `Gates` or `ScreenRules`. Then check a few runs
      with and without `verify.py --screens`: the results must be the same. A rule missed here could let a cheat pass.
- [ ] **Version check:** the new build in the old game copy must turn itself off, and say so in the menu.
- [ ] **Run page:** `python tools/gamedata.py --game EXE` (needs Pillow) makes the new version's names, texts and pictures.
      Keep the older versions' `play/art/game-*.json`: their runs need them. If the diff changed a `Serialize` method that
      recordings use, change `tools/runfile.js` too and keep reading the old form. `node tools/runfile_test.mjs` must say
      0 wrong, on a run played on the new version.
- [ ] **By hand:** the ranked switch, menu and messages with mouse and controller; one real run with a save and quit.

A run passes only if every room replays, every quit room resumes and every seed is used exactly once.

## 4. Where bugs have hidden

Check these first; each one has bitten us.

- **What the bot skips.** The game's bot walked past the Fake Merchant, never removed a card and never closed a screen
  with rewards left on it. Passing bot runs say nothing about those.
- **Something inside something else:** a shop in an event, a fight started by a potion, a rewards screen in a shop.
- **Quitting at an awkward moment:** after every input, not only the first, and with a screen open.
- **The next input arriving too early,** before the game has finished the last one. The game often drops it silently.
- **Leaving things behind:** closing a screen without taking everything.
- **The bot doing what a player can't,** such as clicking a disabled button or buying behind the shop's back. Check this
  before calling a failure a mod bug.
- **The bot answering in no time.** Its own card selector picks without opening a screen, so the quit comes after the
  choice, not during it. Check in the log which screen was open (`bot: save and quit (..., screen ...)`).
- **A new player's profile,** which bots start from: no Neow, and fewer Ancients.
- **A failed bot run looks like a failed replay.** If the run never ended, the server keeps its secret and the first
  room diverges. Look for `Run failed` in the game's log first.

## 5. Release

1. Install the build in the new game copy, while neither the game nor the verifier is using it.
2. Start the server with `--verify-game` for the new version, and for the old one while its runs are still open.
3. Release the mod ("Releasing a version" in `mod/RankedSpire/README.md`), and set `GAME_VERSIONS` in `server/wrangler.jsonc`.
4. Write up what broke in `docs/spike-determinism.md`, and add anything new to this file.

## Not tested yet on v0.115.0

Remove each line once it passes.

- Kifuda: the bot can't work its screen.
- The older events: one option each, not all of them.
- A won run, a played (not bot) run, controller use, and the menu's "ranked is off" note on screen.
