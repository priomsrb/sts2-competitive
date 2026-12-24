"""Play a ranked run yourself, on the ranked server, without touching your real game or saves.

    python tools/playranked.py            starts the game

The game runs from the pinned copy (game-ref/v0.115.0) with its own profile under play/appdata, Steam off, so nothing
reaches your Steam account, your Steam Cloud saves or your installed game. The first time, the profile is seeded with
copies of your settings and your modded progress (unlocks, ascensions); your own files are only read. Your ranked
account key lives in that profile too (play/appdata/SlayTheSpire2/ranked/default/1/profile1/account.pem), so keep play/.

It plays on the server on Cloudflare (server/README.md). Runs there count at once, unchecked. To check them:

    python tools/checkruns.py https://sts2-ranked.priomsrb.workers.dev --admin-token-file play/cloud/admin.txt
                              --game game-ref/v0.115.0/SlayTheSpire2.exe --once

--server http://127.0.0.1:8770 plays on tools/seedserver.py on this PC instead (start that first).

and the log viewer, following this profile:   python tools/logview.py --appdata play/appdata
"""
from __future__ import annotations

import argparse
import os
import secrets
import subprocess
import sys
import urllib.request
from pathlib import Path

from verify import Verifier

ROOT = Path(__file__).resolve().parent.parent


def seed_profile(appdata: Path) -> None:
    """First run only: settings (mods accepted, display, volume) and a copy of the player's modded progress."""
    Verifier._seed_settings(appdata)
    real = Path(os.environ["APPDATA"]) / "SlayTheSpire2"
    saves = appdata / "SlayTheSpire2" / "default" / "1" / "modded" / "profile1" / "saves"
    found = sorted(real.glob("steam/*/modded/profile1/saves/progress.save")) or \
        sorted(real.glob("*/*/modded/profile1/saves/progress.save"))
    if not found:
        print("No modded progress found to copy; the profile starts with nothing unlocked.")
        return
    for name in ("progress.save", "prefs.save"):
        source, target = found[0].with_name(name), saves / name
        if source.exists() and not target.exists():
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(source.read_bytes())
            print(f"Copied your {name} into the ranked test profile.")


def main() -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--server", default="https://sts2-ranked.priomsrb.workers.dev")
    p.add_argument("--game", type=Path, default=ROOT / "game-ref" / "v0.115.0" / "SlayTheSpire2.exe")
    p.add_argument("--home", type=Path, default=ROOT / "play", help="folder for the profile and the server's files")
    p.add_argument("--game-arg", action="append", default=[], metavar="ARG")
    p.add_argument("--prepare-only", action="store_true", help="set up the profile and the server secret, don't start")
    args = p.parse_args()

    appdata = args.home.resolve() / "appdata"
    seed_profile(appdata)
    secret = args.home / "server" / "secret.txt"
    if not secret.exists():
        secret.parent.mkdir(parents=True, exist_ok=True)
        secret.write_text(secrets.token_hex(32), encoding="utf-8")
    if args.prepare_only:
        return 0
    try:
        urllib.request.urlopen(urllib.request.Request(args.server + "/runs", headers={"User-Agent": "sts2-ranked-tools"}), timeout=5).read()
    except Exception as e:
        print(f"Note: the ranked server at {args.server} isn't answering ({e}). The game will say so on the main "
              "menu; press Retry there once it is back.")
    cmd = [str(args.game), "--force-steam=off", f"--ranked-server={args.server}", "--log-rolls", *args.game_arg]
    subprocess.Popen(cmd, cwd=args.game.parent, env={**os.environ, "APPDATA": str(appdata)})
    print(f"Started the game with the ranked profile in {appdata}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
