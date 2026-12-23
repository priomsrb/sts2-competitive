"""What a game update changed that ranked play depends on: what to test, and every changed or new use of randomness.

    ilspycmd -p -o decompiled/sts2-NEW <game>/data_sts2_windows_x86_64/sts2.dll -r <game>/data_sts2_windows_x86_64
    python tools/gamediff.py decompiled/sts2-OLD decompiled/sts2-NEW

First comes what to test (see docs/game-update-checklist.md): new and changed content, marked where it opens a screen or
starts a fight; changed code that player inputs go through; and changed classes that the mod hooks.

Then the randomness. Read each entry asking: is this rolled before the player sees it or could act on it? Streams of RunRngSet and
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


CONTENT = ("Events", "Relics", "Potions", "Cards", "Encounters", "Monsters", "Characters", "Enchantments")
MARKS = {"opens a screen": r"CardSelectCmd|RewardsCmd|RelicSelectCmd|OfferCustom",
         "starts a fight": r"EnterCombatWithoutExitingEvent",
         "custom layout": r"EventLayoutType\.Custom"}
INPUTS = re.compile(r"Synchronizer\.cs$|\.GameActions(\.Multiplayer)?/|Entities\.(Merchant|RestSite)/|CardSelection/|Commands/(CardSelect|Rewards)Cmd"
                    r"|Runs/RunManager\.cs$|Multiplayer\.Replay/|Saves\.Runs/")


def to_test(old_root: Path, new_root: Path) -> None:
    def sources(root: Path) -> dict[str, str]:
        out = {}
        for f in root.rglob("*.cs"):
            lines = (line.strip() for line in f.read_text(encoding="utf-8", errors="replace").splitlines())
            out[f.relative_to(root).as_posix()] = "\n".join(line for line in lines if line and not line.startswith(("//", "using ")))
        return out

    old, new = sources(old_root), sources(new_root)
    print("# To test: content")
    for kind in CONTENT:
        prefix = f"MegaCrit.Sts2.Core.Models.{kind}/"
        for title, names in (("new", [n for n in new if n.startswith(prefix) and n not in old]),
                             ("changed", [n for n in new if n.startswith(prefix) and n in old and old[n] != new[n]]),
                             ("removed", [n for n in old if n.startswith(prefix) and n not in new])):
            if names:
                print(f"\n{kind}, {title}: {len(names)}")
            for n in sorted(names):
                marks = [m for m, pattern in MARKS.items() if re.search(pattern, new.get(n, ""))]
                print(f"  {Path(n).stem}" + (f"  [{', '.join(marks)}]" if marks else ""))

    sys.path.insert(0, str(Path(__file__).parent))
    from eventsweep import EVENTS
    ids = {re.sub(r"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", "_", Path(n).stem).upper()
           for n in new if n.startswith("MegaCrit.Sts2.Core.Models.Events/") and re.search(r"sealed class \w+ : EventModel\b", new[n])}
    print("\nEvents eventsweep.py doesn't know: " + (" ".join(sorted(ids - set(EVENTS))) or "none"))
    print("Events it knows that are gone: " + (" ".join(sorted(set(EVENTS) - ids)) or "none"))

    changed = [n for n in new if old.get(n) != new[n]]
    print("\n# To read: changed code that inputs, saves and replays go through")
    print("\n".join("  " + n.replace("MegaCrit.Sts2.Core.", "") + ("" if n in old else "  (new)") for n in sorted(changed) if INPUTS.search(n)))
    mod = "\n".join(f.read_text(encoding="utf-8") for f in (Path(__file__).parent.parent / "mod" / "ReplayRecorder").glob("*.cs"))
    hooked = {m.split(".")[-1] for m in re.findall(r"HarmonyPatch\(typeof\(([\w.]+)\)", mod)}
    print("\n# To read: changed classes the mod hooks")
    print("\n".join("  " + n.replace("MegaCrit.Sts2.Core.", "") for n in sorted(changed) if Path(n).stem in hooked))
    print()


def main() -> None:
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    old, new = read(Path(sys.argv[1])), read(Path(sys.argv[2]))
    if not old or not new:
        sys.exit("no .cs files found in one of the folders")
    to_test(Path(sys.argv[1]), Path(sys.argv[2]))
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
