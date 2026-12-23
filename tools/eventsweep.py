"""Event sweep: test save and quit in every event.

For each event, a bot run (offline ranked mode, --ranked-secret) jumps to the event's act, heads for "?" rooms and gets
the event at the first chance (--test-prefer-event). In the event it saves and quits after every input, and once
during a fight the event starts; each Continue must play the room back to where it was quit. The run is abandoned once
the event is left, then verified (verify.py --segments): every room must replay, and every quit room must have resumed
with the quit room's seeds.

    python tools/eventsweep.py --game game-ref/v0.115.0/SlayTheSpire2.exe --out sweep [--jobs 3] [EVENT ...]
"""
from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
import threading
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

# Event id -> act to test it in ("1U": act 1 in the Underdocks). Shared events go where their conditions allow.
EVENTS: dict[str, str] = {
    # Overgrowth (act 1)
    **{e: "1" for e in ["AROMA_OF_CHAOS", "BYRDONIS_NEST", "DENSE_VEGETATION", "JUNGLE_MAZE_ADVENTURE",
                        "LUMINOUS_CHOIR", "MORPHIC_GROVE", "SAPPHIRE_SEED", "SUNKEN_STATUE", "TABLET_OF_TRUTH",
                        "UNREST_SITE", "WELLSPRING", "WHISPERING_HOLLOW", "WOOD_CARVINGS"]},
    # Underdocks (act 1)
    **{e: "1U" for e in ["ABYSSAL_BATHS", "DROWNING_BEACON", "ENDLESS_CONVEYOR", "PUNCH_OFF", "SPIRALING_WHIRLPOOL",
                         "SUNKEN_TREASURY", "DOORS_OF_LIGHT_AND_DARK", "TRASH_HEAP", "WATERFALL_OF_OBVIOUS_SECRETS",
                         "WATERLOGGED_SCRIPTORIUM", "WUPPY_IN_TROUBLE"]},
    # Hive (act 2)
    **{e: "2" for e in ["AMALGAMATOR", "BUGSLAYER", "COLORFUL_PHILOSOPHERS", "COLOSSAL_FLOWER",
                        "FIELD_OF_MAN_SIZED_HOLES", "INFESTED_AUTOMATON", "LOST_WISP", "SPIRIT_GRAFTER",
                        "THE_LANTERN_KEY", "ZEN_WEAVER"]},
    # Glory (act 3)
    **{e: "3" for e in ["BATTLEWORN_DUMMY", "GRAVE_OF_THE_FORGOTTEN", "HUNGRY_FOR_MUSHROOMS", "REFLECTIONS",
                        "ROUND_TEA_PARTY", "SHRINE_OF_THE_WARLORD", "THERMAE_NONUPEIPE", "TRIAL", "TINKER_TIME"]},
    # Shared (War Historian Repy is never allowed)
    **{e: "1" for e in ["BRAIN_LEECH", "ROOM_FULL_OF_CHEESE", "SELF_HELP_BOOK", "SLIPPERY_BRIDGE", "TEA_MASTER",
                        "THE_FUTURE_OF_POTIONS", "THE_LEGENDS_WERE_TRUE", "THIS_OR_THAT"]},
    **{e: "2" for e in ["CRYSTAL_SPHERE", "DOLL_ROOM", "FAKE_MERCHANT", "MUSEUM_OF_TORTURE", "POTION_COURIER", "RANWID_THE_ELDER",
                        "RELIC_TRADER", "STONE_OF_ALL_TIME", "SYMBIOTE", "WELCOME_TO_WONGOS"]},
}

ROOT = Path(__file__).resolve().parent.parent
verify_lock = threading.Lock()  # one verifier at a time


def sweep(event: str, act: str, args: argparse.Namespace) -> dict:
    out = args.out / event
    seed = f"SWEEP-{event}{args.suffix}"
    game_args = ["--bot-survive", "--bot-rich", f"--ranked-secret={args.secret}", f"--test-prefer-event={event}",
                 f"--bot-sweep-event={event}@{act}"]
    if not (args.reuse and (out / "work").exists()):
        subprocess.run([sys.executable, str(ROOT / "tools" / "botrun.py"), "--game", str(args.game),
                        "--out", str(out / "replays"), "--work", str(out / "work"), "--jobs", "1",
                        "--timeout", str(args.timeout), *[f"--game-arg={a}" for a in game_args], seed],
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    logs = sorted((out / "work").glob("*/game.log"))
    log = logs[-1].read_text(encoding="utf-8", errors="replace") if logs else ""
    result = {
        "event": event, "act": act,
        "seen": "test option chose " + event in log,
        "quits": len(re.findall(r"bot: sweep: quitting after input", log)) + len(re.findall(r"bot: save and quit \(mid-fight", log)),
        "resumed": len(re.findall(r"continue: room resumed after", log)),
        "resumeErrors": re.findall(r"continue: resuming the room stopped[^\r\n]*", log),
        "notResumed": re.findall(r"continue: the save isn't the start[^\r\n]*", log),
        "neverCameUp": "never came up" in log,
        "botFailed": re.findall(r"Run failed with seed=[^\r\n]*", log)[:1],
    }
    replays = sorted((out / "replays").glob("*"))
    if not replays:
        result["verdict"] = "no recording"
        return result
    with verify_lock:
        subprocess.run([sys.executable, str(ROOT / "tools" / "verify.py"), "--game", str(args.game), "--segments",
                        "--out", str(out / "verify.json"), "--work", str(out / "vwork"),
                        f"--game-arg=--ranked-secret={args.secret}", f"--game-arg=--test-prefer-event={event}",
                        *map(str, replays)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        rooms = json.loads((out / "verify.json").read_text(encoding="utf-8"))["results"]
    except (OSError, ValueError):
        result["verdict"] = "verifier wrote no results"
        return result
    rooms = [r for r in rooms if isinstance(r, dict)]
    last = max((r.get("file", "") for r in rooms), default="")
    bad = [f"{r.get('file')}: {r.get('status')} {r.get('stateCheck') or ''} {str(r.get('stateDiffs') or r.get('error') or '')[:160]}"
           for r in rooms
           if r.get("status") != "ok" and not (r.get("file") == last and r.get("status") == "incomplete")]
    result["quitRoomsChecked"] = sum(1 for r in rooms if "continued" in str(r.get("stateCheck")))
    result["bad"] = bad
    result["verdict"] = "ok" if not bad else "FAILED"
    return result


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("events", nargs="*", help="event ids (default: all)")
    p.add_argument("--game", type=Path, required=True)
    p.add_argument("--out", type=Path, required=True)
    p.add_argument("--jobs", type=int, default=3)
    p.add_argument("--timeout", type=float, default=480, help="seconds per bot run (a sweep run takes about one minute)")
    p.add_argument("--suffix", default="", help="added to each seed: another run, when an event never came up")
    p.add_argument("--reuse", action="store_true", help="keep bot runs already in OUT; only verify them again")
    p.add_argument("--secret", default="event-sweep")
    args = p.parse_args()
    args.out = args.out.resolve()
    events = [e.upper() for e in args.events] or list(EVENTS)
    results = []
    with ThreadPoolExecutor(args.jobs) as pool:
        for r in pool.map(lambda e: sweep(e, EVENTS.get(e, "1"), args), events):
            results.append(r)
            status = r["verdict"] if r["seen"] else "never came up"
            print(f"{r['event']:28} act {r['act']:2}  {status:14} quits {r['quits']:2}  resumed {r['resumed']:2}"
                  + (f"  resume errors {len(r['resumeErrors'])}" if r["resumeErrors"] else "")
                  + (f"  bot: {r['botFailed'][0][:80]}" if r["botFailed"] else ""), flush=True)
    (args.out / "summary.json").write_text(json.dumps(results, indent=1), encoding="utf-8")


if __name__ == "__main__":
    main()
