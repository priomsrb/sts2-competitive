"""Play test runs with the game's AutoSlay bot in a private profile and collect the recorder's output.

    python tools/botrun.py --game game-ref/v0.111.1/SlayTheSpire2.exe --out bot-replays SEED [SEED ...]

Each seed plays one whole run (the character is picked from the seed) in a headless game with its own user folder,
so the player's saves are never touched. The recorder's archive is copied to OUT/<seed folder>/.
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import subprocess
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from verify import isolated_env


def play(seed: str, game: Path, args: argparse.Namespace) -> bool:
    """Plays one bot run in its own private profile. Returns True if the run reached its end (a win or a loss)."""
    # A new folder per attempt; nothing is ever deleted.
    work = (args.work / f"{seed}-{time.strftime('%Y%m%d-%H%M%S')}-{os.getpid()}").resolve()
    work.mkdir(parents=True)
    if args.profile:
        shutil.copytree(args.profile, work / "appdata")
    env = isolated_env(work)
    cmd = [str(game), "--headless", "--force-steam=off", "--mute", "--log-file", str(work / "game.log"), f"--bot-run={seed}",
           f"--bot-log={work / 'autoslay.log'}", *args.game_arg]
    t0 = time.monotonic()
    proc = subprocess.Popen(cmd, cwd=game.parent, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        code = proc.wait(args.timeout)
    except subprocess.TimeoutExpired:
        proc.kill()
        code = "timeout"
    seconds = round(time.monotonic() - t0)
    segments = 0
    ending = "no end recorded"
    for archive in (work / "appdata").rglob("replays/archive"):
        for run_dir in archive.iterdir():
            if run_dir.is_dir():
                shutil.copytree(run_dir, args.out / run_dir.name, dirs_exist_ok=True)
                segments += len(list(run_dir.glob("segments/*.mcr")))
                for end in run_dir.glob("segments/*_end.mcr.inputs.json"):
                    ending = "victory" if json.loads(end.read_text(encoding="utf-8")).get("victory") else "defeat"
    print(f"{seed}: {ending}, exit {code} after {seconds}s, {segments} segment file(s)", flush=True)
    return ending != "no end recorded"


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("seeds", nargs="+")
    parser.add_argument("--game", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--work", type=Path, default=Path("bot-work"))
    parser.add_argument("--timeout", type=float, default=3600)
    parser.add_argument("--profile", type=Path, help="start from a copy of this APPDATA folder (a new player's bosses "
                        "come in a fixed order; one who has met them all gets random ones)")
    parser.add_argument("--jobs", type=int, default=4, help="bot runs to play at once (each has its own profile)")
    parser.add_argument("--game-arg", action="append", default=[], metavar="ARG")
    args = parser.parse_args()

    game = args.game.resolve()
    with ThreadPoolExecutor(max_workers=max(1, args.jobs)) as pool:
        finished = list(pool.map(lambda seed: play(seed, game, args), args.seeds))
    return 0 if all(finished) else 1


if __name__ == "__main__":
    sys.exit(main())
