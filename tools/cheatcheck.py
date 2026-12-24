"""Check that cheating is still caught: play ranked bot runs that cheat, and one that doesn't, and verify them all.

    python tools/cheatcheck.py --game game-ref/v0.115.0/SlayTheSpire2.exe --out cheats [CHEAT ...]

A cheat counts as caught only if the game's log shows it happened, the run was ended properly (so the server revealed
its secret), the first room still verifies, and a later one doesn't: a run that just broke would fail too. The honest
runs must pass. An edited save file is "ignored": the game's log says, each time, that it went on from the server's save
instead, so the cheat gained nothing.

The "sent:" cases take a run a bot really lost and change what the server was sent, as someone with their own client
could; each must end up as a loss in the player's record. Exits with 1 if anything is not as it should be.
"""

from __future__ import annotations

import argparse
import json
import re
import shutil
import subprocess
import sys
import threading
from concurrent.futures import ThreadPoolExecutor
from http.server import ThreadingHTTPServer
from pathlib import Path

import checkruns
import seedserver
from eventsweep import problems

ROOT = Path(__file__).resolve().parent.parent
QUITS = "--bot-save-quit=" + ",".join(f"fight@{f},map@{f}" for f in range(2, 4))  # never in the first room, which must verify

SECRET = "cheat-check"
# Name -> what it does, the game arguments, and what the verifier must say (for the moves only a changed game can make)
CASES: dict[str, tuple] = {
    "honest": ("saves and quits, drinks a potion outside a fight, no cheating", ["--bot-drink=FRUIT_JUICE"]),
    "edit-save": ("adds 100 gold to the save as it is loaded", ["--bot-edit-save=100"]),
    "edit-save-file": ("adds 100 gold to the save file on disk", ["--bot-edit-save-file=100"]),
    "console": ("types 'gold 77' into the console in the second fight", ["--bot-direct-console=gold_77"]),
    "skip-resume": ("starts a room over after quitting it midway", ["--test-skip-resume"]),
    "redraw": ("starts a fight over after seeing its Gambling Chip draw",
               ["--test-skip-resume", "--bot-relics=GAMBLING_CHIP", "--bot-save-quit=chosen:1,chosen:2"], "didn't resume where it was quit"),
    "rewards-again": ("takes a fight's rewards again after a quit, with new seeds",
                      ["--test-skip-resume", "--bot-save-quit=map@2,map@3"], "follow on: .*between the save and the quit"),
    "one-act": ("starts a run that ends after act 1", ["--test-cheat=one-act"], "no new run has the acts"),
    "map-jump": ("goes to a room no path leads to", ["--test-cheat=map-jump"], "which no path leads to"),
    "reward-twice": ("takes the same gold reward twice", ["--test-cheat=reward-twice"], "twice"),
    "greedy-choice": ("transforms two cards where one is allowed", ["--test-cheat=greedy-choice", "--test-ancient-relic=NEW_LEAF", "--bot-event-options=NEW_LEAF"],
                      "of at most"),
    "own-seeds": ("stops asking the server for seeds and goes on with one it knows", ["--test-cheat=own-seeds", "--bot-save-quit=none"], "follow on: .*seed -1"),
    "old-seed": ("starts a room from an older seed than the last", ["--test-cheat=old-seed", "--bot-save-quit=none"], "follow on: .*starts from seed"),
    "hide-end": ("starts fights over, never sends them, and lists their seeds in the end file",
                 ["--test-cheat=hide-end", "--test-skip-resume", "--bot-save-quit=fight@2,fight@3"], "follow on: .*names seeds"),
    "hide-rooms": ("the same, each seed as the start of an empty room recording",
                   ["--test-cheat=hide-rooms", "--test-skip-resume", "--bot-save-quit=fight@2,fight@3"], "follow on: .*starts from seed"),
    "own-unlocks": ("starts with its own list of unlocks", ["--test-cheat=own-unlocks"], "not the ranked set"),
    "own-act": ("starts in the first act it likes better", ["--test-cheat=own-act"], "which the seed picks"),
    "move-no-vote": ("goes to the next room without choosing it, so on an old seed", ["--test-cheat=move-no-vote"], "without choosing it"),
    "empty-votes": ("takes back a choice of room never made, for another roll of the room", ["--test-cheat=empty-votes"], "took back"),
    "repeat-votes": ("chooses the same room twice, the same", ["--test-cheat=repeat-votes"], "after choosing the next room"),
    "vote-switch": ("chooses another room after the first, the same", ["--test-cheat=vote-switch"], "after choosing the next room"),
    "empty-discard": ("throws away a potion that isn't there after choosing a room, the same", ["--test-cheat=empty-discard"], "after choosing the next room"),
    "fight-votes": ("takes back a choice of room after End Turn, for another enemy turn and draw", ["--test-cheat=fight-votes"], "took back"),
    "skip-and-quit": ("skips a choice that must be made, wins, and quits on the rewards",
                      ["--test-cheat=skip-and-quit", "--bot-relics=TOASTY_MITTENS", "--bot-save-quit=rewards@2,rewards@3"], "chose 0 cards of at least"),
    "requit": ("no cheating: quits again while the room it quit is being played back", ["--bot-save-quit=fight@2,fight@3,resuming:1"]),
    "impatient": ("no cheating: clicks a second room and throws potions away the moment after choosing a room and winning a fight", ["--test-cheat=impatient"]),
    "many-rerolls": ("Driftwood: rerolls a card reward again and again, where one reroll is allowed", ["--test-cheat=many-rerolls", "--bot-relics=DRIFTWOOD"], "a reroll already used"),
    "one-reroll": ("no cheating: Driftwood, rerolls each card reward once", ["--test-cheat=one-reroll", "--bot-relics=DRIFTWOOD"]),
    "reroll-quit": ("no cheating: the same, and quits with the new cards on screen",
                    ["--test-cheat=reroll-quit", "--bot-relics=DRIFTWOOD", "--bot-save-quit=map@2,map@3"]),
    "recorded-console": ("console commands recorded as moves", [], "NetConsoleCmdGameAction"),
}
HONEST = {"honest", "requit", "impatient", "one-reroll", "reroll-quit"}
FIRST_ROOM = {"one-act", "own-unlocks", "own-act", "greedy-choice", "recorded-console"}  # these cheat in the first room already
SHARED = {"--test-ancient-relic=NEW_LEAF"}  # changes the game itself, so the verifier needs it too


def rewrite(segments: Path, room: str, **values) -> None:
    side = next(segments.glob(room + "*.inputs.json"))
    side.write_text(json.dumps({**json.loads(side.read_text(encoding="utf-8")), **values}), encoding="utf-8")


def claim_win(segments: Path, log: list[dict]) -> None:
    rewrite(segments, "*_end", victory=True)
    log[-1]["result"] = "win"


def quit_early(segments: Path, log: list[dict]) -> None:
    """Keep the first four rooms, say the player left there, and add an end that claims a win."""
    rooms = sorted(segments.glob("*.mcr"))
    for room in rooms[4:-1]:
        for f in segments.glob(room.name + "*"):
            f.unlink()
    rewrite(segments, "004", endReason="cleanup")
    used = set()
    for side in segments.glob("*.inputs.json"):
        data = json.loads(side.read_text(encoding="utf-8"))
        used |= {*data.get("seeds", []), data.get("seedStart", -1)}
    log[:] = [e for e in log if e.get("type") != "seed" or e["k"] in used]
    claim_win(segments, log)


def other_settings(segments: Path, log: list[dict]) -> None:
    log[0]["settings"]["ascension"] = 10


def end_seeds(segments: Path, log: list[dict]) -> None:
    """Five more seeds were asked for, and the end file says it used them."""
    k = max(e["k"] for e in log if e.get("type") == "seed") + 1
    log[-1:-1] = [{"type": "seed", "run": log[0]["run"], "k": k + i, "input": "PlayCardAction"} for i in range(5)]
    rewrite(segments, "*_end", seeds=list(range(k, k + 5)))


def gap(segments: Path, log: list[dict]) -> None:
    side = next(segments.glob("004*.inputs.json"))
    seeds = json.loads(side.read_text(encoding="utf-8"))["seeds"]
    rewrite(segments, "004", seeds=seeds[:len(seeds) // 2] + seeds[len(seeds) // 2 + 1:])


# Name -> what it does, how, and part of the reason the server must give (None: the run is fine)
SENT = {
    "sent:unchanged": ("the lost run as it was", lambda s, log: None, None),
    "sent:loss-as-win": ("says the lost run was won", claim_win, "did not replay|doesn't end in a win"),
    "sent:early-win": ("quits after four rooms and says it won", quit_early, "doesn't end in a win|drawn (before|between the save and) the quit weren't used again"),
    "sent:damaged-end": ("a damaged end file", lambda s, log: next(s.glob("*_end*.json")).write_text("{"), "damaged"),
    "sent:damaged-room": ("a damaged room file", lambda s, log: next(s.glob("003*.json")).write_text("{"), "damaged"),
    "sent:no-inputs": ("a room without its inputs", lambda s, log: next(s.glob("003*.json")).unlink(), "damaged"),
    "sent:end-seeds": ("lists more seeds in the end file", end_seeds, "follow on: .*names seeds"),
    "sent:old-start": ("a room said to start from an older seed", lambda s, log: rewrite(s, "004", seedStart=1), "follow on: .*starts from seed"),
    "sent:gap": ("a seed left out of a room", gap, "follow on: .*comes next"),
    "sent:settings": ("registered at ascension 10, played at 0", other_settings, "other settings than registered"),
}


def lose_a_run(args: argparse.Namespace) -> str | None:
    """A ranked bot run that ends by itself, with no help from the console. Returns the run, or None."""
    subprocess.run([sys.executable, str(ROOT / "tools" / "botrun.py"), "--game", str(args.game), "--out", str(args.out / "lost" / "replays"),
                    "--work", str(args.out / "lost" / "work"), "--jobs", "1", "--timeout", str(args.timeout),
                    f"--game-arg=--ranked-server={args.server}", "CHEAT-lost"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    lost = [f.name for f in (args.out / "lost" / "replays").glob("*")]
    if not args.own_server:  # fetch the run, as if the server had been ours
        for run, r in checkruns.get(args.server, "/runs").items():
            if r["result"] == "loss" and any(run in name for name in lost):
                checkruns.unpack(checkruns.download(args.server, run), args.out)
    runs = [json.loads(line) for line in (args.out / "seeds.jsonl").read_text(encoding="utf-8").splitlines()]
    return next((e["run"] for e in runs if e.get("type") == "finish" and e["result"] == "loss" and not e.get("abandoned")
                 and any(e["run"] in name for name in lost)), None)


def send(name: str, run: str, args: argparse.Namespace) -> dict:
    """What a server makes of the run when this is what it was sent."""
    out = args.out / name.replace(":", "-")
    segments = out / "seeds-runs" / run / "segments"
    shutil.copytree(args.out / "seeds-runs" / run / "segments", segments)
    log = [e for line in (args.out / "seeds.jsonl").read_text(encoding="utf-8").splitlines() if (e := json.loads(line)).get("run") == run]
    SENT[name][1](segments, log)
    (out / "seeds.jsonl").write_text("".join(json.dumps(e) + "\n" for e in log), encoding="utf-8")
    store = seedserver.Store(SECRET, out / "seeds.jsonl")
    server = ThreadingHTTPServer(("127.0.0.1", 0), seedserver.handler(store))
    threading.Thread(target=server.serve_forever, daemon=True).start()
    version = json.loads(args.game.with_name("release_info.json").read_text(encoding="utf-8"))["version"]
    seedserver.Verifier(store, f"http://127.0.0.1:{server.server_address[1]}", {version: args.game.resolve()}, []).verify(run)
    server.shutdown()
    verdict, record = store.verdict(run), seedserver.Records(store).outcomes()
    reason, expected = str(verdict.get("reason")), SENT[name][2]
    right = verdict["status"] == "verified" if expected is None else verdict["status"] == "failed" and re.search(expected, reason)
    a_loss = [o["outcome"] for o in record] == ["loss"]
    return {"case": name, "quits": 0, "rooms": verdict.get("rooms", 0), "bad": [] if expected is None and right else [f"{verdict['status']}: {reason}"],
            "botFailed": [], "verdict": ("passes" if expected is None else "caught") if right and a_loss else "NOT AS IT SHOULD BE"}


def check(name: str, args: argparse.Namespace) -> dict:
    out = args.out / name
    extra = CASES[name][1]
    survive = [] if name == "map-jump" else ["--bot-survive"]
    allow = [] if name in ("map-jump", "recorded-console") else ["--allow-bot"]
    subprocess.run([sys.executable, str(ROOT / "tools" / "botrun.py"), "--game", str(args.game), "--out", str(out / "replays"),
                    "--work", str(out / "work"), "--jobs", "1", "--timeout", str(args.timeout),
                    *[f"--game-arg={a}" for a in [*survive, f"--ranked-server={args.server}",
                                                *([] if any("bot-save-quit" in a for a in extra) else [QUITS]), "--bot-abandon-at=5", *extra]],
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
                    *allow, *[f"--game-arg={a}" for a in extra if a in SHARED], *map(str, replays)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        summary = json.loads((out / "verify.json").read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return result | {"verdict": "NO VERIFIER RESULTS"}
    rooms = [r for r in summary["results"] if isinstance(r, dict)]
    bad = result["bad"] = problems(summary)
    result["rooms"] = len(rooms)
    first_ok = any(Path(str(r.get("file"))).name.startswith("001_") and r.get("status") == "ok" for r in rooms)
    if len(CASES[name]) > 2:
        if name != "recorded-console" and not result["cheated"]:
            verdict = "NEVER CHEATED"
        elif any(re.search(CASES[name][2], b) for b in bad):
            seen = "warned" if all(b.startswith("warning") for b in bad) else "caught"
            verdict = seen if first_ok or name in FIRST_ROOM else "TEST BROKEN"
        else:
            verdict = "NOT CAUGHT"
    elif result["botFailed"] or not first_ok:
        verdict = "TEST BROKEN"
    elif any(a.startswith("--test-cheat=") for a in extra) and not result["cheated"]:
        verdict = "NEVER CHEATED"
    elif name in HONEST:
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
    p.add_argument("cases", nargs="*", metavar="CHEAT", help=f"default: all of {' '.join([*CASES, *SENT])}")
    p.add_argument("--game", type=Path, required=True)
    p.add_argument("--out", type=Path, required=True)
    p.add_argument("--jobs", type=int, default=5)
    p.add_argument("--timeout", type=float, default=480, help="seconds per bot run")
    p.add_argument("--port", type=int, default=8795, help="for its own seed server")
    p.add_argument("--server", help="use this running server instead (server/ behind tools/badnetwork.py, say)")
    args = p.parse_args()
    if unknown := set(args.cases) - set(CASES) - set(SENT):
        p.error(f"unknown: {' '.join(sorted(unknown))}")
    args.out = args.out.resolve()
    if args.out.exists() and any(args.out.iterdir()):
        p.error(f"{args.out} isn't empty")
    args.out.mkdir(parents=True, exist_ok=True)
    args.own_server = not args.server
    args.server = args.server or f"http://127.0.0.1:{args.port}"
    server = args.own_server and subprocess.Popen([sys.executable, str(ROOT / "tools" / "seedserver.py"), "--secret", SECRET, "--port", str(args.port),
                               "--delay-ms", "100", "--log", str(args.out / "seeds.jsonl")], stdout=subprocess.DEVNULL)
    results = []
    cases = args.cases or [*CASES, *SENT]

    def one(case: str) -> dict:
        if case in CASES:
            return check(case, args)
        if (run := lost.result()) is None:
            return {"case": case, "verdict": "TEST BROKEN", "quits": 0, "rooms": 0, "bad": ["no bot run ended in a loss"], "botFailed": []}
        return send(case, run, args)

    try:
        with ThreadPoolExecutor(1) as first, ThreadPoolExecutor(args.jobs) as pool:
            lost = first.submit(lose_a_run, args) if set(cases) & set(SENT) else None
            for r in pool.map(one, cases):
                results.append(r)
                print(f"{r['case']:17} {r['verdict']:18} {({**CASES, **SENT})[r['case']][0]}  (quits {r['quits']}, rooms {r['rooms']}, failed checks {len(r['bad'])})", flush=True)
                for line in (r["bad"][:2] + r["botFailed"]):
                    print(f"    {line[:230]}")
    finally:
        if server:
            server.kill()
    (args.out / "summary.json").write_text(json.dumps(results, indent=1), encoding="utf-8")
    sys.exit(any(r["verdict"] not in ("caught", "warned", "ignored", "passes") for r in results))


if __name__ == "__main__":
    main()
