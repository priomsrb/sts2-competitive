"""Show how the Crystal Sphere's randomness works: whatever is still hidden keeps changing until it is uncovered.

    python tools/spheredemo.py

Starts the pinned game (game-ref/v0.111.1) in a throwaway profile, begins a run and opens the Crystal Sphere with six
clicks. The faded prizes over the fog are arrangements that are still possible, a new one every half second; each click
rolls the real layout, as in a ranked run. F9 starts a new sphere, F10 hides or shows the faded prizes. F11 switches to how
the unmodded game works (and back): the layout is fixed from the start, and the faded prizes show it. No server is needed and nothing is uploaded: your
ranked profile (play/appdata) is only read, for the settings and unlocks.
"""
from __future__ import annotations

import argparse
import os
import shutil
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PROFILE = Path("SlayTheSpire2") / "default" / "1"
SAVES = PROFILE / "modded" / "profile1" / "saves"


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--game", type=Path, default=ROOT / "game-ref" / "v0.111.1" / "SlayTheSpire2.exe")
    p.add_argument("--profile", type=Path, default=ROOT / "play" / "demo-appdata", help="throwaway profile folder")
    p.add_argument("--game-arg", action="append", default=[], metavar="ARG")
    args = p.parse_args()

    source, target = ROOT / "play" / "appdata", args.profile.resolve()
    for name in (PROFILE / "settings.save", SAVES / "progress.save", SAVES / "prefs.save"):
        if (source / name).exists():
            (target / name).parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(source / name, target / name)
    for old in (target / SAVES).glob("current_run.save*"):  # the last demo's run
        old.unlink()
    # A secret on the command line stands in for the server: the clicks get their seeds the same way.
    cmd = [str(args.game), "--force-steam=off", "--sphere-demo", f"--ranked-secret={os.urandom(16).hex()}", *args.game_arg]
    subprocess.Popen(cmd, cwd=args.game.parent, env={**os.environ, "APPDATA": str(target)})
    print("Started the Crystal Sphere demo")


if __name__ == "__main__":
    main()
