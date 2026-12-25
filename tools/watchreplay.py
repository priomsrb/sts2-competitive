"""Watch a finished ranked run in the game, without touching your real game or saves.

    python tools/watchreplay.py --game EXE RUN          the run from its first room
    python tools/watchreplay.py --game EXE RUN:FLOOR    one floor of it

RUN is the code in the run page's address (/run?run=RUN). EXE is a copy of the game with the mod in mods/, of the version
the run was played on. Steam is off, and the game gets a profile of its own (--home, by default a folder for temporary files).

Keys: Space plays and pauses, Up and Down change the speed, Left and Right go a turn
back or on, R starts the room again, N goes to the next room.
"""
from __future__ import annotations

import argparse
import os
import subprocess
import tempfile
from pathlib import Path

from verify import Verifier


def main() -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("run", metavar="RUN[:FLOOR]")
    p.add_argument("--game", type=Path, required=True)
    p.add_argument("--server", default="https://sts2-ranked.priomsrb.workers.dev")
    p.add_argument("--home", type=Path, default=Path(tempfile.gettempdir()) / "sts2-watchreplay")
    p.add_argument("--game-arg", action="append", default=[], metavar="ARG")
    args = p.parse_args()
    appdata = args.home.resolve() / "appdata"
    appdata.mkdir(parents=True, exist_ok=True)
    Verifier._seed_settings(appdata)
    game = args.game.resolve()
    return subprocess.call([str(game), "--force-steam=off", f"--ranked-server={args.server}", f"--ranked-replay={args.run}", *args.game_arg],
                           cwd=game.parent, env={**os.environ, "APPDATA": str(appdata)})


if __name__ == "__main__":
    raise SystemExit(main())
