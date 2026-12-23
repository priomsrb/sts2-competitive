"""Makes up players and finished runs, to see the leaderboard page full.

    python tools/demoboard.py DIR [--players 40]
    python tools/seedserver.py --secret x --log DIR/seeds.jsonl --port 8790

DIR must be new or empty. Every run is invented: nothing here is about real players.
"""
import argparse
import base64
import json
import random
import time
from pathlib import Path

import seedserver

FIRST = "Ember Hollow Quiet Rusty Jade Copper Velvet Lucky Ashen Tidal Mossy Bright Grim Paper Winter Salt".split()
LAST = "Heron Lantern Otter Vandal Comet Beetle Anvil Raven Turnip Oracle Badger Cinder Moth Falcon Pike Willow".split()


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("dir", type=Path)
    p.add_argument("--players", type=int, default=40)
    a = p.parse_args()
    if a.dir.exists() and any(a.dir.iterdir()):
        raise SystemExit(f"{a.dir} isn't empty")
    a.dir.mkdir(parents=True, exist_ok=True)
    r = random.Random(7)
    characters = ["IRONCLAD", "SILENT", "DEFECT", "NECROBINDER", "REGENT", "FOOL"]
    names = r.sample([f"{f}{r.choice(['', ' ', '_'])}{w}" for f in FIRST for w in LAST], a.players)
    names[:2] = ["WWWWWWWWWWWWWWWWWWWW", "Ice"]  # the widest name there can be, and a short one
    events, count = [], 0
    for i, name in enumerate(names):
        account = base64.b64encode(r.randbytes(91)).decode()
        if i != 5:  # one player never chose a name
            events.append((0, {"type": "name", "account": account, "name": name}))
        skill, main_character = r.betavariate(4, 5), r.choice(characters)
        at = time.time() - r.uniform(20, 90) * 86400
        for _ in range(r.choice([3, 8, 15, 30, 60, 120])):
            at += r.uniform(0.5, 14) * 3600
            if at > time.time():
                break
            count += 1
            run = f"DEMO{count:08d}"
            mode = r.choices(["Standard", "Dread", "Daily"], [85, 10, 5])[0]
            ascension = 10 if mode == "Dread" or r.random() < .7 else r.randrange(10)
            settings = {"character": main_character if r.random() < .55 else r.choice(characters), "ascension": ascension,
                        "gameMode": mode, "custom": False, "rotating": False, "modifiers": []}
            win = r.random() < skill + (10 - ascension) * .04
            abandoned = not win and r.random() < .3
            events.append((at - 3000, {"type": "register", "account": account, "run": run, "nonce": run, "rules": 3,
                                       "version": r.choice(["v0.111.1", "v0.115.0"]), "settings": settings, "at": at - 3000}))
            events.append((at, {"type": "finish", "run": run, "result": "win" if win else "loss", "at": at,
                                **({"abandoned": True} if abandoned else {})}))
            folder = a.dir / "seeds-runs" / run
            folder.mkdir(parents=True)
            status = "abandoned" if abandoned else "failed" if win and r.random() < .02 else "verified"
            warnings = [{"kind": "manyQuits", "room": "012_act1_floor11", "text": "quit 6 times"}] if r.random() < .02 else []
            (folder / "verdict.json").write_text(json.dumps({"status": status, "warnings": warnings}))
    events.sort(key=lambda e: e[0])
    (a.dir / "seeds.jsonl").write_text("".join(json.dumps(e) + "\n" for _, e in events), encoding="utf-8")
    print(f"{a.players} players, {count} runs in {a.dir}; first: {seedserver.fingerprint(events[0][1]['account'])}")


if __name__ == "__main__":
    main()
