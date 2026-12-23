"""Follow a ranked run's seeds through its recordings, in order.

The server numbers the seeds it gives out 0, 1, 2, ... An honest game uses each one where the last left off: a room
starts from the seed in effect when the one before it ended, and each input takes the next number. After a quit,
Continue goes back to the last save, starts from the seed in effect there, and first makes the same inputs again with
the same seeds. So the recordings leave no choice about any number in them, and `follow` works out what each must be.
Every other use of a seed is a cheat: a seed asked for and hidden, a room started from a better seed than its own, a
move made without a seed.

    python tools/seedchain.py FOLDER...     check the recordings (segments/ folders) under FOLDER against each other
"""
from __future__ import annotations

import json
import sys
from pathlib import Path


def read_rooms(segments: Path) -> list[tuple[str, dict]]:
    return [(side.name.removesuffix(".mcr.inputs.json"), json.loads(side.read_text(encoding="utf-8-sig")))
            for side in sorted(segments.glob("*.mcr.inputs.json"))]


def some(ks: list[int]) -> str:
    return ", ".join(map(str, ks[:6])) + (f" and {len(ks) - 6} more" if len(ks) > 6 else "")


def follow(rooms: list[tuple[str, dict]], given: int | None = None, saves: dict[str, int | None] | None = None) -> dict:
    """The rooms of one run in order (name, its .inputs.json), checked against how many seeds the server gave out.

    `saves` is the replay's word for the seed in effect at each room's last save made inside it (None: it made none);
    without it the recording's own is taken. Returns {"used": how many seeds the run accounts for, "problems": reasons
    to fail, "thrownAway": [(room, seeds)] drawn after a save inside a room and not used again after the quit};
    verify.py fails those too from rules 4 on.
    """
    problems: list[str] = []
    thrown: list[tuple[str, list[int]]] = []
    fresh = 0               # the next seed the server hasn't given out yet
    start: int | None = None  # the seed the next room must start from (None: the run's first room)
    again: list[int] = []   # seeds drawn before a quit, after the save it went back to: they come first, in order
    quit_room, from_save = "", False

    def dropped() -> None:
        nonlocal again
        if again:
            if from_save:
                thrown.append((quit_room, again))
            else:
                problems.append(f"{quit_room}: seeds {some(again)} drawn before the quit weren't used again")
            again = []

    for room, data in rooms:
        draws, first = data.get("seeds") or [], data.get("seedStart", -1)
        if room.endswith("_end"):
            if draws or first >= 0:
                problems.append(f"{room}: the end of the run names seeds")
            continue
        if data.get("seedStartDraw"):
            problems.append(f"{room}: says it began by drawing a seed, which no room does")
        if start is None and first in (-1, 0):
            fresh = first + 1  # a run without Neow starts on the map: the first move took seed 0
        elif first != (-1 if start is None else start):
            problems.append(f"{room}: starts from seed {first}, not {-1 if start is None else start}")
        for k in draws:
            if again and k == again[0]:
                again.pop(0)
                continue
            dropped()
            if k != fresh:
                problems.append(f"{room}: uses seed {k} where {fresh} comes next")
                break  # one report a room: everything after it is off too
            fresh += 1
        fresh = max([fresh, *(k + 1 for k in draws if k < (given if given is not None else k + 1))])
        if data.get("endReason") != "cleanup":
            dropped()
            start = draws[-1] if draws else first
            continue
        saved = saves[room] if saves is not None and room in saves else (data.get("saved") or {}).get("K")
        quit_room, from_save = room, saved is not None
        if saved is None or saved == first:
            start, again = first, draws + again
        elif saved in draws:
            start, again = saved, draws[draws.index(saved) + 1:] + again
        else:
            problems.append(f"{room}: saved at seed {saved}, which it never used")
            start, again = saved, []
    dropped()
    if given is not None and fresh != given:
        problems.append(f"the server gave out {given} seeds, the run accounts for {fresh}")
    return {"used": fresh, "problems": problems, "thrownAway": thrown}


def main() -> int:
    bad = 0
    for segments in sorted({s for d in sys.argv[1:] for s in Path(d).rglob("segments") if s.is_dir()}):
        found = follow(read_rooms(segments))
        bad += bool(found["problems"])
        for text in found["problems"]:
            print(f"{segments.parent.name} {text}")
    print(f"{bad} run(s) with problems")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
