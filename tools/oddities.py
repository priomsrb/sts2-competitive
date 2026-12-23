"""Things in a run that shouldn't happen, but don't prove cheating: its verdict says "needs a look" and lists them.

A warning never fails a run. It is there to find our own bugs, and cheats we haven't thought of: when one is understood,
fix the bug, or make it a reason to fail in tools/seedserver.py.

Each warning is {"kind", "room", "text"}. The ones here come from the recording alone (`from_recording`), or from the
verifier's results (`from_results`); the server adds what only it knows (`seedserver.Verifier.warnings`).

    python tools/oddities.py FOLDER...      list the warnings of the recordings (segments/ folders) under FOLDER
"""
from __future__ import annotations

import json
import sys
from collections import Counter
from pathlib import Path

MANY_QUITS = 5


def warning(kind: str, room: str | None, text: str) -> dict:
    return {"kind": kind, "room": room, "text": text}


def numbers(ks: list[int]) -> str:
    return ", ".join(map(str, ks[:6])) + (f" and {len(ks) - 6} more" if len(ks) > 6 else "")


def from_recording(segments: Path) -> list[dict]:
    rooms = []
    for side in sorted(segments.glob("*.mcr.inputs.json")):
        try:
            rooms.append((side.name.removesuffix(".mcr.inputs.json"), json.loads(side.read_text(encoding="utf-8-sig"))))
        except (OSError, ValueError):
            continue  # a damaged file is a reason to fail, found elsewhere
    out = []
    quits: Counter[str] = Counter()
    for (room, data), (after, continued) in zip(rooms, rooms[1:]):
        if data.get("endReason") != "cleanup" or after.endswith("_end"):
            continue
        quits[room[4:]] += 1
        # Continue goes back to the save written under seed seedStart. What was drawn after it must be drawn again first,
        # in the same order: anything else means the player saw an outcome and got to replace it.
        saved = continued.get("seedStart", -1)
        seen = [k for k in data.get("seeds", []) if k > saved]
        again = continued.get("seeds", [])
        if again[:len(seen)] != seen:
            kept = next((i for i, (a, b) in enumerate(zip(seen, again)) if a != b), min(len(seen), len(again)))
            out.append(warning("thrownAway", room, f"quit after using random number(s) {numbers(seen)}, but the continued room "
                               + (f"went on with {numbers(again)}" if again else "used none") + f": {len(seen) - kept} thrown away"))
    for room, data in rooms:
        for problem in (data.get("problems") or [])[:5]:
            out.append(warning("client", room, f"the game reported: {str(problem)[:300]}"))
    for place, n in quits.items():
        if n >= MANY_QUITS:
            out.append(warning("manyQuits", place, f"quit and continued {n} times in the same room"))
    return out


def from_results(results: list[dict]) -> list[dict]:
    return [warning("verifier", Path(r.get("path", r.get("file", "?"))).stem, f"the verifier's game crashed or hung here ({len(r['attempts']) - 1} time(s)) before it got through")
            for r in results if len(r.get("attempts", [])) > 1 and r.get("status") != "crashed"]


def main() -> int:
    total = 0
    for segments in sorted({s for d in sys.argv[1:] for s in Path(d).rglob("segments") if s.is_dir()}):
        for w in from_recording(segments):
            total += 1
            print(f"{segments.parent.name} {w['room']}: {w['text']}")
    print(f"{total} warning(s)")
    return 1 if total else 0


if __name__ == "__main__":
    sys.exit(main())
