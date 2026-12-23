"""Check that cheating is still caught: play ranked bot runs that cheat, and one that doesn't, and verify them all.

    python tools/cheatcheck.py --game game-ref/v0.115.0/SlayTheSpire2.exe --out cheats [CHEAT ...]

A cheat counts as caught only if the game's log shows it happened, the run was ended properly (so the server revealed
its secret), the first room still verifies, and a later one doesn't: a run that just broke would fail too. The honest
run must pass. An edited save file is "ignored": the game's log says, each time, that it went on from the server's save
instead, so the cheat gained nothing. Exits with 1 if anything is not as it should be.
"""

from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from eventsweep import problems

ROOT = Path(__file__).resolve().parent.parent
QUITS = "--bot-save-quit=" + ",".join(f"fight@{f},map@{f}" for f in range(2, 4))  # never in the first room, which must verify

# Name -> what it does, the game arguments
CASES: dict[str, tuple[str, list[str]]] = {
    "honest": ("saves and quits, no cheating", []),
    "edit-save": ("adds 100 gold to the save as it is loaded", ["--bot-edit-save=100"]),
    "edit-save-file": ("adds 100 gold to the save file on disk", ["--bot-edit-save-file=100"]),
    "console": ("types 'gold 77' into the console in the second fight", ["--bot-direct-console=gold_77"]),
    "skip-resume": ("starts a room over after quitting it midway", ["--test-skip-resume"]),
}


def check(name: str, args: argparse.Namespace) -> dict:
    out = args.out / name
    extra = CASES[name][1]
    subprocess.run([sys.executable, str(ROOT / "tools" / "botrun.py"), "--game", str(args.game), "--out", str(out / "replays"),
                    "--work", str(out / "work"), "--jobs", "1", "--timeout", str(args.timeout),
                    *[f"--game-arg={a}" for a in ["--bot-survive", f"--ranked-server={args.server}", QUITS, "--bot-abandon-at=5", *extra]],
                    f"CHEAT-{name}"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    log = "".join(f.read_text(encoding="utf-8", errors="replace") for f in sorted((out / "work").glob("*/game.log")))
    result = {"case": name, "cheated": len(re.findall(r"tamper test: ", log)), "quits": len(re.findall(r"bot: save and quit \(", log)),
              "botFailed": re.findall(r"Run failed with seed=[^\r\n]*", log)[:1], "bad": [], "rooms": 0,
              "ignored": len(re.findall(r"edited the save file's gold[^\r\n]*(?:\r?\n(?!.*bot: continued at).*)*?\r?\n.*the local save DIFFERS; it is ignored", log))}
    replays = sorted((out / "replays").glob("*"))
    if not replays:
        return result | {"verdict": "NO RECORDING"}
    subprocess.run([sys.executable, str(ROOT / "tools" / "verify.py"), "--game", str(args.game), "--segments",
                    "--out", str(out / "verify.json"), "--work", str(out / "vwork"), "--seed-server", args.server,
                    *map(str, replays)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        summary = json.loads((out / "verify.json").read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return result | {"verdict": "NO VERIFIER RESULTS"}
    rooms = [r for r in summary["results"] if isinstance(r, dict)]
    bad = result["bad"] = problems(summary)
    result["rooms"] = len(rooms)
    first_ok = any(Path(str(r.get("file"))).name.startswith("001_") and r.get("status") == "ok" for r in rooms)
    if result["botFailed"] or not first_ok:
        verdict = "TEST BROKEN"
    elif name == "honest":
        verdict = "passes" if not bad else "HONEST RUN FAILED"
    elif not result["cheated"]:
        verdict = "NEVER CHEATED"
    elif not bad and result["ignored"] == result["cheated"]:
        verdict = "ignored"
    else:
        verdict = "caught" if bad else "NOT CAUGHT"
    return result | {"verdict": verdict}


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("cases", nargs="*", metavar="CHEAT", help=f"default: all of {' '.join(CASES)}")
    p.add_argument("--game", type=Path, required=True)
    p.add_argument("--out", type=Path, required=True)
    p.add_argument("--jobs", type=int, default=5)
    p.add_argument("--timeout", type=float, default=480, help="seconds per bot run")
    p.add_argument("--port", type=int, default=8795, help="for its own seed server")
    args = p.parse_args()
    if unknown := set(args.cases) - set(CASES):
        p.error(f"unknown: {' '.join(sorted(unknown))}")
    args.out = args.out.resolve()
    if args.out.exists() and any(args.out.iterdir()):
        p.error(f"{args.out} isn't empty")
    args.out.mkdir(parents=True, exist_ok=True)
    args.server = f"http://127.0.0.1:{args.port}"
    server = subprocess.Popen([sys.executable, str(ROOT / "tools" / "seedserver.py"), "--secret", "cheat-check", "--port", str(args.port),
                               "--delay-ms", "100", "--log", str(args.out / "seeds.jsonl")], stdout=subprocess.DEVNULL)
    results = []
    try:
        with ThreadPoolExecutor(args.jobs) as pool:
            for r in pool.map(lambda c: check(c, args), args.cases or list(CASES)):
                results.append(r)
                print(f"{r['case']:15} {r['verdict']:18} {CASES[r['case']][0]}  (quits {r['quits']}, rooms {r['rooms']}, failed checks {len(r['bad'])})", flush=True)
                for line in (r["bad"][:2] + r["botFailed"]):
                    print(f"    {line[:230]}")
    finally:
        server.kill()
    (args.out / "summary.json").write_text(json.dumps(results, indent=1), encoding="utf-8")
    sys.exit(any(r["verdict"] not in ("caught", "ignored", "passes") for r in results))


if __name__ == "__main__":
    main()
