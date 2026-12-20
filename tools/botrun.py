"""Play test runs with the game's AutoSlay bot in a private profile and collect the recorder's output.

    python tools/botrun.py --game game-ref/v0.111.1/SlayTheSpire2.exe --out bot-replays SEED [SEED ...]

Each seed plays one whole run (the character is picked from the seed) in a headless game with its own user folder,
so the player's saves are never touched. The recorder's archive is copied to OUT/<seed folder>/.
"""

from __future__ import annotations

import argparse
import shutil
import subprocess
import sys
import time
from pathlib import Path

from verify import isolated_env


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("seeds", nargs="+")
    parser.add_argument("--game", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--work", type=Path, default=Path("bot-work"))
    parser.add_argument("--timeout", type=float, default=3600)
    parser.add_argument("--game-arg", action="append", default=[], metavar="ARG")
    args = parser.parse_args()

    game = args.game.resolve()
    failures = 0
    for seed in args.seeds:
        # A new folder per attempt; nothing is ever deleted.
        work = (args.work / f"{seed}-{time.strftime('%Y%m%d-%H%M%S')}").resolve()
        work.mkdir(parents=True)
        env = isolated_env(work)
        log = work / "game.log"
        cmd = [str(game), "--headless", "--log-file", str(log), f"--bot-run={seed}",
               f"--bot-log={work / 'autoslay.log'}", *args.game_arg]
        t0 = time.monotonic()
        proc = subprocess.Popen(cmd, cwd=game.parent, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            code = proc.wait(args.timeout)
        except subprocess.TimeoutExpired:
            proc.kill()
            code = "timeout"
        seconds = round(time.monotonic() - t0)
        archives = list((work / "appdata").rglob("replays/archive"))
        copied = 0
        for archive in archives:
            for run_dir in archive.iterdir():
                if run_dir.is_dir():
                    target = args.out / run_dir.name
                    shutil.copytree(run_dir, target, dirs_exist_ok=True)
                    copied += len(list(run_dir.glob("*.mcr")))
        print(f"{seed}: exit {code} after {seconds}s, {copied} replay file(s) copied", flush=True)
        if code != 0:
            failures += 1
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
