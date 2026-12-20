# ReplayRecorder

Spike mod for the determinism test. The game already records each combat as a replay but overwrites
`replays/latest.mcr` every time. This mod copies every written replay into an archive so we can later play
many real combats back and check for checksum divergences. It doesn't change gameplay
(`affects_gameplay: false`) and only runs in single-player.

## Build and install

```powershell
dotnet build -c Release -p:InstallToGame=true
```

This copies `ReplayRecorder.dll` and `ReplayRecorder.json` to `<game>\mods\ReplayRecorder\`. Pass
`-p:GameDir="..."` if the game isn't in `E:\SteamLibrary\steamapps\common\Slay the Spire 2`.

The first time the game sees a mod it shows a mods warning. Mods load only after you accept it and
restart the game.

## Output

Under the game's profile folder (`%APPDATA%\SlayTheSpire2\<platform>\<user id>\profileN\replays\`):

- `archive\<seed>\NNN_actA_floorFF.mcr` — one replay per combat, plus partial ones written on quit.
- `archive\index.jsonl` — one JSON line per archived replay: file, SHA-256, seed, character, ascension,
  act, floor, HP, and whether combat was still in progress when it was written.

Check the game log (`%APPDATA%\SlayTheSpire2\logs\godot.log`) for lines starting with `[ReplayRecorder]`.
