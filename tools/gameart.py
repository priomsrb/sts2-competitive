"""Copies the pictures the leaderboard page uses out of an installed game.

    pip install pillow
    python tools/gameart.py game-ref/v0.115.0/SlayTheSpire2.pck

They go to play/art as .webp, where the seed server finds them. The art is Mega Crit's copyright: never commit it. Without
it the page still works, with letters in place of portraits. Run it again after a game update that changes the art.
"""
import argparse
import io
import re
import struct
from pathlib import Path

from PIL import Image

CHARACTERS = ("ironclad", "silent", "defect", "necrobinder", "regent", "fool")
# name on the page -> (picture in the game, widest it is needed)
PICTURES = {f"{c}": (f"char_select_{c}.png", 264) for c in CHARACTERS}
PICTURES |= {f"{c}-icon": (f"character_icon_{c}.png", 128) for c in CHARACTERS}
PICTURES |= {f"{c}-art": (f"{c}{n}_epoch.png", 1200)
             for c, n in zip(CHARACTERS, (2, 6, 3, 6, 3, 7))}
PICTURES |= {"spire": ("silent1_epoch.png", 1200), "trophy": ("stats_trophy.png", 128), "flame": ("top_bar_ascension.png", 88)}

FORMATS = {17: b"DXT1", 18: b"DXT3", 19: b"DXT5", 22: b"DX10"}  # Godot's Image.Format -> DDS


def index(f) -> dict[str, tuple[int, int]]:
    """Every file in a Godot 4.5 pack: path -> (offset, size)."""
    magic, version = struct.unpack("<4sI", f.read(8))
    if magic != b"GDPC" or version != 3:
        raise SystemExit("not a Godot pack of a version this tool knows")
    f.read(12)
    _, base, directory = struct.unpack("<IQQ", f.read(20))
    f.seek(directory)
    files = {}
    for _ in range(struct.unpack("<I", f.read(4))[0]):
        path = f.read(struct.unpack("<I", f.read(4))[0]).rstrip(b"\0").decode()
        offset, size = struct.unpack("<QQ", f.read(16))
        f.read(20)
        files[path] = (base + offset, size)
    return files


def picture(data: bytes) -> Image.Image:
    """A Godot compressed texture (.ctex), as a picture."""
    if data[:4] != b"GST2":
        raise ValueError("not a Godot texture")
    kind, w, h, _, fmt = struct.unpack("<IHHII", data[36:52])
    body = data[52:]
    if kind in (1, 2):  # a .png or .webp inside
        return Image.open(io.BytesIO(body[4:]))
    if fmt == 5:
        return Image.frombytes("RGBA", (w, h), body[:w * h * 4])
    if fmt not in FORMATS:
        raise ValueError(f"texture format {fmt} isn't known here")
    # Pillow reads the graphics card's formats from a .dds file: give it a header.
    size = ((w + 3) // 4) * ((h + 3) // 4) * (8 if fmt == 17 else 16)
    header = struct.pack("<4s7I44x", b"DDS ", 124, 0x81007, h, w, size, 0, 1)
    header += struct.pack("<2I4s20x", 32, 4, FORMATS[fmt]) + struct.pack("<I16x", 0x1000)
    if fmt == 22:
        header += struct.pack("<5I", 98, 3, 0, 1, 0)  # BC7
    return Image.open(io.BytesIO(header + body[:size]))


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("pck", type=Path)
    p.add_argument("--out", type=Path, default=Path(__file__).parent.parent / "play" / "art")
    p.add_argument("--also", nargs="*", default=[], help="more pictures to save, by their name in the game")
    a = p.parse_args()
    a.out.mkdir(parents=True, exist_ok=True)
    with a.pck.open("rb") as f:
        files = {}
        for path, where in index(f).items():
            if m := re.fullmatch(r"\.godot/imported/(.+?)-[0-9a-f]{32}(\.\w+)?\.ctex", path):
                files[m[1]] = where
        for name, (source, width) in {**PICTURES, **{Path(x).stem: (x, 4096) for x in a.also}}.items():
            offset, size = files[source]
            f.seek(offset)
            image = picture(f.read(size)).convert("RGBA")
            image.thumbnail((width, width * 4))
            out = a.out / f"{name}.webp"
            image.save(out, quality=85, method=6)
            print(f"{out.name}: {image.width}x{image.height}, {out.stat().st_size // 1024} KB")


if __name__ == "__main__":
    main()
