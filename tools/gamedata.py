"""Gets what the run page needs out of a game version: names, texts, and the pictures of cards, relics and potions.

    pip install pillow
    python tools/gamedata.py --game EXE [--redo]

EXE must be a copy of the game with the ReplayRecorder mod, and not the one the owner plays from. The game starts headless
for a few seconds with its own user folder, and writes the names and texts (GameData.cs). They go to
play/art/game-VERSION.json; the pictures go next to it as .webp. Run it once for each game version that has runs: a picture
that is already there is kept, so do the newest version first (--redo makes all of them again).

The texts and the art are Mega Crit's copyright: never commit them.
"""
import argparse
import json
import math
import re
import subprocess
import tempfile
import threading
from concurrent.futures import ThreadPoolExecutor
from functools import cache
from pathlib import Path

from gameart import index, picture
from verify import isolated_env

OUT = Path(__file__).resolve().parent.parent / "play" / "art"
CARD = "images/packed/common_ui/card/"
FRAMES = {"defect": "blue", "silent": "green", "ironclad": "red", "necrobinder": "pink", "regent": "orange", "fool": "yellow",
          "colorless": "colorless", "curse": "curse"}  # card pool -> the colour of its frame (CardFrameMaterialPath)
BANNERS = ("common", "uncommon", "rare", "curse", "event", "quest", "status")

# ---- The game colours grey card frames with shaders/hsv.gdshader: turn the hue, scale the colour, scale the brightness ----
YIQ = [[.2989, .5870, .1140], [.5959, -.2774, -.3216], [.2115, -.5229, .3114]]


def times(a, b):
    return [[sum(a[i][k] * b[k][j] for k in range(3)) for j in range(3)] for i in range(3)]


def inverse(m):
    (a, b, c), (d, e, f), (g, h, i) = m
    det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g)
    return [[(e * i - f * h) / det, (c * h - b * i) / det, (b * f - c * e) / det],
            [(f * g - d * i) / det, (a * i - c * g) / det, (c * d - a * f) / det],
            [(d * h - e * g) / det, (b * g - a * h) / det, (a * e - b * d) / det]]


def recolour(image, h, s, v):
    turn = (1 - h) * 2 * math.pi
    cos, sin = math.cos(turn), math.sin(turn)
    m = times(inverse(YIQ), times([[v, 0, 0], [0, s * v, 0], [0, 0, s * v]], times([[1, 0, 0], [0, cos, -sin], [0, sin, cos]], YIQ)))
    rgb = image.convert("RGB").convert("RGB", tuple(x for row in m for x in (*row, 0)))
    rgb.putalpha(image.getchannel("A"))
    return rgb


class Pack:
    def __init__(self, file):
        self.file, self.files = file, index(file)
        self.lock, self.pool, self.jobs = threading.Lock(), ThreadPoolExecutor(6), []

    def read(self, path: str) -> bytes:
        offset, size = self.files[path]
        with self.lock:
            self.file.seek(offset)
            return self.file.read(size)

    def image(self, path: str, width: int):
        """A picture by the path the game uses for it, from the texture that Godot made of it."""
        imported = re.search(r'path[.\w]*="res://(\.godot/[^"]+)"', self.read(path + ".import").decode())
        image = picture(self.read(imported[1])).convert("RGBA")
        image.thumbnail((width, width * 4))
        return image

    def colours(self, text: str) -> list[float]:
        return [float(m[1]) if (m := re.search(rf"shader_parameter/{k} = ([\d.]+)", text)) else 1.0 for k in "hsv"]

    def material(self, path: str) -> list[float]:
        return self.colours(self.read(f"materials/cards/{path}_mat.tres").decode())

    def save(self, name: str, make):
        """Starts making a picture, unless it is there already."""
        out = OUT / f"{name}.webp"
        if REDO or not out.exists():
            self.jobs.append(self.pool.submit(lambda: make().save(out, quality=80, method=5)))

    def finish(self) -> int:
        for job in self.jobs:
            job.result()
        return len(self.jobs)


def frames(p: Pack):
    """The pieces a card is put together from, in every colour."""
    piece = cache(p.image)

    def coloured(name, path, width, material):
        p.save(name, lambda: recolour(piece(path, width), *p.material(material)))

    def plain(name, path, width):
        p.save(name, lambda: p.image(path, width))

    for kind in ("attack", "skill", "power"):
        for pool, colour in FRAMES.items():
            coloured(f"frame-{kind}-{pool}", CARD + f"card_frame_{kind}_s.png", 460, f"frames/card_frame_{colour}")
        for rarity in BANNERS:
            coloured(f"border-{kind}-{rarity}", CARD + f"card_portrait_border_{kind}_s.png", 420, f"banners/card_banner_{rarity}")
        plain(f"ancient-text-{kind}", f"images/compressed_ui/ancient_text_bg_{kind}.png", 420)
    coloured("frame-quest-quest", CARD + "card_frame_quest_s.png", 460, "frames/card_frame_quest")
    for rarity in (*BANNERS, "ancient"):
        coloured(f"plaque-{rarity}", "images/ui/cards/card_portrait_border_plaque2.png", 200, f"banners/card_banner_{rarity}")
    for rarity in BANNERS:
        coloured(f"banner-{rarity}", CARD + "card_banner.png", 500, f"banners/card_banner_{rarity}")
    plain("banner-ancient", CARD + "ancient_banner.png", 500)
    plain("border-ancient", "images/compressed_ui/ancient_card_border.png", 460)
    plain("icon-deck", "images/packed/common_ui/top_bar/top_bar_deck.png", 64)
    for path in (f.removesuffix(".import") for f in p.files if f.endswith(".png.import")):
        if m := re.fullmatch(r"images/packed/(?:common_ui/card|energy_icons)/energy_(\w+)\.png", path):
            plain(f"energy-{m[1]}", path, 110)
        elif m := re.fullmatch(r"images/packed/sprite_fonts/(?:(\w+)_energy_icon|(star)_icon)\.png", path):
            plain(f"text-{m[1] or m[2]}", path, 64)
        elif (m := re.fullmatch(r"images/ui/run_history/(\w+)\.png", path)) and not m[1].endswith("_outline"):
            plain(f"icon-{m[1]}", path, 72)

    def tab():
        scene = p.read("scenes/cards/card.tscn").decode()
        return recolour(p.image(CARD + "card_enchant_s.png", 120), *p.colours(scene[scene.index('id="ShaderMaterial_ots2x"'):][:400]))
    p.save("enchant-tab", tab)


def main():
    global REDO
    a = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    a.add_argument("--game", type=Path, required=True, help="SlayTheSpire2.exe of a test copy")
    a.add_argument("--redo", action="store_true", help="make pictures that are already there again")
    args = a.parse_args()
    REDO = args.redo
    exe = args.game.resolve()
    OUT.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as work:
        out = Path(work) / "game.json"
        subprocess.run([str(exe), "--headless", "--force-steam=off", "--mute", "--log-file", str(Path(work) / "game.log"), f"--game-data={out}"],
                       cwd=exe.parent, env=isolated_env(Path(work)), stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=120)
        if not out.exists():
            raise SystemExit("the game wrote nothing: does this copy have a ReplayRecorder mod with --game-data?")
        game = json.loads(out.read_text(encoding="utf-8"))
    missing = []
    with exe.with_suffix(".pck").open("rb") as f:
        p = Pack(f)
        frames(p)
        for kind, width in (("cards", 300), ("relics", 96), ("potions", 96), ("enchantments", 64)):
            for name, about in game[kind].items():
                path = f"images/potions/large/{name.lower()}.png" if kind == "potions" else (about.pop("art", None) or "").removeprefix("res://")
                if path + ".import" not in p.files:
                    if not name.startswith("MOCK_"):
                        missing.append(name)
                    continue
                p.save(f"{kind[:-1]}-{name.lower()}", lambda path=path, width=width: p.image(path, width))
        made = p.finish()
    file = OUT / f"game-{game['version']}.json"
    file.write_text(json.dumps(game, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")
    print(f"{file.name}: {len(game['cards'])} cards, {len(game['relics'])} relics, {len(game['potions'])} potions, {file.stat().st_size // 1024} KB")
    print(f"{made} new pictures; play/art is {sum(f.stat().st_size for f in OUT.iterdir()) / 1e6:.1f} MB")
    if missing:
        print("no picture in the game for:", ", ".join(missing))


REDO = False
if __name__ == "__main__":
    main()
