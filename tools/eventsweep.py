"""Event sweep: test save and quit, and which seed every random number comes from, in every event.

For each event, a ranked bot run against a local seed server (100 ms away) goes straight to "?" rooms of the event's act
and gets the event as soon as the game allows it. It saves and quits after EVERY input in the event, and once during a
fight the event starts; each Continue must play the room back to where it was quit. The run is abandoned once the event
is left, then verified (verify.py --segments): every room must replay, every quit room must have resumed, and every
seed must have been used.

    python tools/eventsweep.py --game game-ref/v0.115.0/SlayTheSpire2.exe --out sweep [--jobs 4] [EVENT[:OPTION+OPTION] ...]

SHOP (or SHOP:anything, for another seed; SHOP:COURIER with that relic, SHOP:relic for a shop selling
that one, quitting with its screen open) buys each kind of item and removes a card in a
shop instead, and checks that gold, stock, prices, deck, relics and potions are the same after each quit.

REST:RESTORE and REST:EVOLVE take that rest site option, quitting while its animation plays and again after it.

ANCIENT:RELIC takes that relic from the Ancient that opens act 1 (those in NEOW below) or act 2 (all others).

EVENT:OPTION takes the options whose text key ends in OPTION instead of random ones. OUT/<event>/rolls.txt lists every
random number drawn in the event with the seed and input it belongs to.
"""
from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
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

NEOW = {"NEW_LEAF", "KALEIDOSCOPE", "SCROLL_BOXES", "GOLDEN_PEARL", "LARGE_CAPSULE"}

ROOT = Path(__file__).resolve().parent.parent


def rolls_in_event(work: Path, log: str, event: str) -> str:
    """The random numbers drawn from the event's first appearance until the run is abandoned, grouped by seed."""
    files = sorted(work.glob("*/appdata/SlayTheSpire2/logs/rolls.jsonl")) + sorted(work.rglob("rolls.jsonl"))
    if not files:
        return ""
    first = re.search(r"test option chose " + event + r".*?seed (\d+) requested", log, re.S)
    start = int(first.group(1)) - 1 if first else 0
    out, last = [], None
    for line in files[0].read_text(encoding="utf-8", errors="replace").splitlines():
        r = json.loads(line)
        if r["visual"] or (r["k"] or 0) < start:
            continue
        if (r["k"], r["why"]) != last:
            last = (r["k"], r["why"])
            out.append(f"seed {r['k']} ({r['why']})")
        out.append(f"    {r['by']}  {r['stream']}  {r['call'][:90]} = {r['result'][:60]}")
    return "\n".join(out)


def problems(summary: dict) -> list[str]:
    """What verify.py's results hold against a run (its last room may be incomplete: the run was abandoned there)."""
    rooms = [r for r in summary["results"] if isinstance(r, dict)]
    last = max((r.get("file", "") for r in rooms), default="")
    return [f"{r.get('file')}: {r.get('status')} {r.get('stateCheck') or ''} {str(r.get('illegalMoves') or r.get('stateDiffs') or r.get('error') or '')[:160]}"
            for r in rooms
            if r.get("status") != "ok" and not (r.get("file") == last and r.get("status") == "incomplete")] \
        + [f"seeds: {json.dumps(a)[:200]}" for a in summary.get("seedAudit", {}).values() if a["unused"] or a["neverServed"]] \
        + [f"seeds don't follow on: {p}" for a in summary.get("seedAudit", {}).values() for p in a.get("problems", [])] \
        + [f"warning: {w['room']}: {w['text']}"[:260] for found in summary.get("warnings", {}).values() for w in found if w["kind"] != "manyQuits"]


def sweep(spec: str, act: str, args: argparse.Namespace, attempt: int = 0) -> dict:
    event, _, options = spec.partition(":")
    act = "2" if event == "ANCIENT" and options not in NEOW else act
    name = event + ("-" + options.replace("+", "-") if options else "")
    out = args.out / (name + (f".{attempt}" if attempt else ""))
    seed = f"{name}.{attempt}"
    game_args = ["--bot-survive", f"--ranked-server={args.server}", f"--test-prefer-event={event}", "--log-rolls",
                 f"--bot-sweep-event={event}@{act}", *([f"--bot-event-options={options.replace('+', ',')}"] if options else [])]
    test = [f"--test-shop-relic={options}"] if event == "SHOP" and len(options) > 1 and options != "COURIER" else []
    test += ["--test-rest-ready"] if event == "REST" else []
    test += [f"--test-ancient-relic={options}"] if event == "ANCIENT" else []
    game_args += test
    if not (args.reuse and (out / "work").exists()):
        subprocess.run([sys.executable, str(ROOT / "tools" / "botrun.py"), "--game", str(args.game),
                        "--out", str(out / "replays"), "--work", str(out / "work"), "--jobs", "1",
                        "--timeout", str(args.timeout), *[f"--game-arg={a}" for a in game_args], seed],
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    logs = sorted((out / "work").glob("*/game.log"))
    log = logs[-1].read_text(encoding="utf-8", errors="replace") if logs else ""
    seen = "test option chose " + event in log or (event in ("SHOP", "REST", "ANCIENT") and f"of {event}" in log)
    if not seen and attempt < 3:
        return sweep(spec, act, args, attempt + 1)  # the act's Ancient, say, rules it out: another run
    (out / "rolls.txt").write_text(rolls_in_event(out / "work", log, event), encoding="utf-8")
    result = {
        "event": name, "act": act, "seen": seen,
        "taken": re.findall(r"logged input: event -?\d+ \S*?\.options\.(\w+)", log[log.find("test option chose"):])
                 or re.findall(r"bot: sweep: quitting after input \d+ \(([^)]*)\) of (?:SHOP|REST|ANCIENT)", log),
        "quits": len(re.findall(r"bot: sweep: quitting after input", log)) + len(re.findall(r"bot: save and quit \(mid-fight", log)),
        "shopChanged": re.findall(r"bot: (?:shop|rest): after quitting \(([^)]*)\): CHANGED", log),
        "missed": len(re.findall(r"bot: sweep: MISSED", log)),
        "resumed": len(re.findall(r"continue: room resumed after", log)),
        # Quit after a fight the event started: the game saves then, and Continue goes back to the rewards.
        "afterFight": len(re.findall(r"bot: continued at floor \d+, room \w+, pre-finished True, resumed False", log)),
        "resumeErrors": re.findall(r"continue: resuming the room stopped[^\r\n]*", log),
        "botFailed": re.findall(r"Run failed with seed=[^\r\n]*", log)[:1],
    }
    replays = sorted((out / "replays").glob("*"))
    if not replays:
        result["verdict"] = "no recording"
        return result
    subprocess.run([sys.executable, str(ROOT / "tools" / "verify.py"), "--game", str(args.game), "--segments",
                    "--out", str(out / "verify.json"), "--work", str(out / "vwork"),
                    "--allow-bot", "--seed-server", args.server, f"--game-arg=--test-prefer-event={event}", "--game-arg=--test-any-act", *[f"--game-arg={a}" for a in test],
                    *map(str, replays)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        summary = json.loads((out / "verify.json").read_text(encoding="utf-8"))
        rooms = summary["results"]
    except (OSError, ValueError):
        result["verdict"] = "verifier wrote no results"
        return result
    rooms = [r for r in rooms if isinstance(r, dict)]
    bad = problems(summary)
    result["quitRoomsChecked"] = sum(1 for r in rooms if "continued" in str(r.get("stateCheck")))
    result["bad"] = bad
    if result["missed"] or result["shopChanged"] or result["resumeErrors"] or result["botFailed"] or result["quits"] != result["resumed"] + result["afterFight"]:
        bad.append("save and quit")
    result["verdict"] = "ok" if not bad else "FAILED"
    return result


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("events", nargs="*", help="event ids (default: all)")
    p.add_argument("--game", type=Path, required=True)
    p.add_argument("--out", type=Path, required=True)
    p.add_argument("--jobs", type=int, default=4)
    p.add_argument("--timeout", type=float, default=480, help="seconds per bot run (a sweep run takes about one minute)")
    p.add_argument("--reuse", action="store_true", help="keep bot runs already in OUT; only verify them again")
    p.add_argument("--port", type=int, default=8790, help="for the sweep's own seed server")
    p.add_argument("--server", help="use this running server instead")
    args = p.parse_args()
    args.out = args.out.resolve()
    own_server = not args.server
    args.server = args.server or f"http://127.0.0.1:{args.port}"
    args.out.mkdir(parents=True, exist_ok=True)
    server = own_server and subprocess.Popen([sys.executable, str(ROOT / "tools" / "seedserver.py"), "--secret", "event-sweep", "--port", str(args.port),
                               "--delay-ms", "100", "--log", str(args.out / "seeds.jsonl")], stdout=subprocess.DEVNULL)
    events = [e.upper() for e in args.events] or list(EVENTS)
    results = []
    with ThreadPoolExecutor(args.jobs) as pool:
        for r in pool.map(lambda e: sweep(e, EVENTS.get(e.partition(":")[0], "1"), args), events):
            results.append(r)
            status = r["verdict"] if r["seen"] else "never came up"
            print(f"{r['event']:44} act {r['act']:2}  {status:14} quits {r['quits']:2}  resumed {r['resumed']:2}"
                  + (f"  resume errors {len(r['resumeErrors'])}" if r["resumeErrors"] else "")
                  + (f"  MISSED {r['missed']}" if r["missed"] else "") + "  " + ",".join(dict.fromkeys(r["taken"]))
                  + (f"  bot: {r['botFailed'][0][:80]}" if r["botFailed"] else ""), flush=True)
    if server:
        server.kill()
    (args.out / "summary.json").write_text(json.dumps(results, indent=1), encoding="utf-8")


if __name__ == "__main__":
    main()
