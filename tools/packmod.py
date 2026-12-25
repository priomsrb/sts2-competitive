"""Pack the built mod for the website's Install page.

    dotnet build -c Release mod/RankedSpire
    python tools/packmod.py

Makes play/mod/RankedSpire-VERSION.zip, to unzip into the game's folder, and play/mod/latest.json, which the page reads.
The version is the one in mod/RankedSpire/RankedSpire.json: raise it for every release.
"""
import json
import re
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "play" / "mod"
# Whether the run pages offer "Watch in game", which starts the game through Steam with this version of the mod. Off until
# that link has been tried for real (TODO.md, "Replay viewer").
WATCH = False


def main() -> None:
    built = ROOT / "mod" / "RankedSpire" / "bin" / "Release"
    dll = (built / "RankedSpire.dll").read_bytes()
    manifest = (built / "RankedSpire.json").read_bytes()
    version = json.loads(manifest)["version"]
    # The .csproj puts the game version it was built against into the DLL.
    game = re.search(rb"GameVersion.{0,4}?(v\d+\.\d+\.\d+)", dll, re.S)
    if not game:
        raise SystemExit("can't tell which game version the DLL was built for")
    OUT.mkdir(parents=True, exist_ok=True)
    name = f"RankedSpire-{version}.zip"
    with zipfile.ZipFile(OUT / name, "w", zipfile.ZIP_DEFLATED) as z:
        z.writestr("mods/RankedSpire/RankedSpire.dll", dll)
        z.writestr("mods/RankedSpire/RankedSpire.json", manifest)
    latest = {"version": version, "game": game[1].decode(), "file": name, "size": (OUT / name).stat().st_size,
              "watch": WATCH}
    (OUT / "latest.json").write_text(json.dumps(latest), encoding="utf-8")
    print(latest)


if __name__ == "__main__":
    main()
