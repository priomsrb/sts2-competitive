"""What a game update changed that ranked play depends on: every changed or new piece of game code that uses randomness.

    ilspycmd -p -o decompiled/sts2-NEW <game>/data_sts2_windows_x86_64/sts2.dll -r <game>/data_sts2_windows_x86_64
    python tools/gamediff.py decompiled/sts2-OLD decompiled/sts2-NEW

Read each entry asking: is this rolled before the player sees it or could act on it? Streams of RunRngSet and
PlayerRngSet are reseeded on every input whatever their names; a generator made any other way ("own generators" below)
needs its own handling in the mod. Hooks that no longer fit are found by the build and by Compatibility.cs at start.
"""

from __future__ import annotations

import difflib
import re
import sys
from pathlib import Path

RANDOM = re.compile(r"Rng\b|\bNext(Int|Item|Float|Bool|Double|Unsigned|Gaussian)|Shuffle\(|TakeRandom|MegaRandom|System\.Random")
OWN = re.compile(r"new (Rng|MegaRandom|Random)\(")
# Looks, tools and tests: they roll too, but nothing in a run follows from it.
SKIP = re.compile(r"Vfx|\.Nodes|Mock|\.Test|Audio|Animation|DevConsole|AutoSlay|\.Debug")


def read(root: Path) -> dict[str, list[str]]:
    out = {}
    for f in root.rglob("*.cs"):
        name = f.relative_to(root).as_posix()
        if not SKIP.search(name):
            lines = (line.strip() for line in f.read_text(encoding="utf-8", errors="replace").splitlines())
            out[name] = [line for line in lines if line and not line.startswith(("//", "using "))]
    return out


def main() -> None:
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    old, new = read(Path(sys.argv[1])), read(Path(sys.argv[2]))
    if not old or not new:
        sys.exit("no .cs files found in one of the folders")
    short = lambda name: name.replace("MegaCrit.Sts2.Core.", "")
    added, changed, own = [], [], []
    for name in sorted(new):
        before = old.get(name, [])
        diff = [d for d in difflib.unified_diff(before, new[name], n=0, lineterm="") if d[:3] not in ("---", "+++")]
        lines = [d for d in diff if d[:1] in "+-" and RANDOM.search(d)]
        own += [f"{short(name)}: {d[1:]}" for d in diff if d[:1] == "+" and OWN.search(d)]
        if lines:
            (changed if name in old else added).append((short(name), lines))
    print(f"# Own generators, new or changed: {len(own)}\n" + "".join(f"  {line[:220]}\n" for line in own))
    for title, entries in (("New files that use randomness", added), ("Changed uses of randomness", changed)):
        print(f"# {title}: {len(entries)}")
        for name, lines in entries:
            print(f"\n{name}\n" + "\n".join("  " + line[:220] for line in lines))
        print()
    gone = [short(n) for n in sorted(old) if n not in new and any(RANDOM.search(line) for line in old[n])]
    print(f"# Removed files that used randomness: {len(gone)}\n" + "".join(f"  {n}\n" for n in gone))


if __name__ == "__main__":
    main()
