"""Builds the Medieval Retro skin's window and taskbar icon from the horned helmet on the boot screen.

    python -I tools/icon/make_skin_icon.py [--preview out.png]

The sprite is read from Main.razor's CREST (the helmet of the Slayer Banner mod) and its colours from the .mr-crest rules in
skin-medieval-retro.css, so the icon follows them: change them there, then run this again. A quadrant glyph is a 1x2
pixel, as Main.CrestSvg draws it. A size that a whole-pixel scale fills to WHOLE_SCALE_FILL takes that scale; a larger
one is scaled to fit by nearest neighbour, never smoothed (64 px at 1x was a small helmet in a large square); a smaller
one takes the colour covering most of each output pixel, and a pixel under half covered stays clear.
"""

import argparse
import re
import sys
from pathlib import Path

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
from make_icon import preview, write_ico  # noqa: E402

SIZES = [16, 20, 24, 32, 40, 48, 64, 256]
WHOLE_SCALE_FILL = 0.75

ROOT = Path(__file__).resolve().parents[2]
APP = ROOT / "AgentManager.App"
MAIN_RAZOR = APP / "Components" / "Main.razor"
SKIN_CSS = APP / "wwwroot" / "css" / "skin-medieval-retro.css"
ICON_PATH = APP / "Icons" / "AgentManager-MedievalRetro.ico"

QUADRANTS = {
    "█": 0b1111, "▀": 0b1100, "▄": 0b0011, "▌": 0b1010, "▐": 0b0101, "▖": 0b0010, "▗": 0b0001,
    "▘": 0b1000, "▝": 0b0100, "▙": 0b1011, "▛": 0b1110, "▜": 0b1101, "▟": 0b0111,
}


def read_sprite():
    text = MAIN_RAZOR.read_text(encoding="utf-8")
    sprite = re.search(r'private const string CREST = """\n(.*?)\n""";', text, re.S).group(1)
    css = SKIN_CSS.read_text(encoding="utf-8")
    colours = {name: tuple(int(value[i:i + 2], 16) for i in (0, 2, 4))
               for name, value in re.findall(r"\.mr-crest \.(\w) \{ color: #([0-9a-fA-F]{6}); \}", css)}
    return sprite.split("\n"), colours


def sprite_image():
    lines, colours = read_sprite()
    cells = []
    for line in lines:
        row = []
        for match in re.finditer(r'<i class="(\w)">([^<]*)</i>|([^<]+)', line):
            colour = match.group(1)
            for glyph in match.group(2) if colour else match.group(3):
                row.append((glyph, colours.get(colour)))
        cells.append(row)
    width = max(len(row) for row in cells) * 2
    image = Image.new("RGBA", (width, len(cells) * 4), (0, 0, 0, 0))
    for y, row in enumerate(cells):
        for x, (glyph, colour) in enumerate(row):
            bits = QUADRANTS.get(glyph, 0)
            for quadrant in range(4):
                if bits & (0b1000 >> quadrant):
                    px = x * 2 + quadrant % 2
                    py = y * 4 + quadrant // 2 * 2
                    image.putpixel((px, py), colour + (255,))
                    image.putpixel((px, py + 1), colour + (255,))
    return image.crop(image.getbbox())


def majority_downscale(sprite, width, height):
    """Each output pixel takes the colour that covers most of its area in the sprite, or stays clear under half."""
    sw, sh = sprite.size
    result = Image.new("RGBA", (width, height), (0, 0, 0, 0))
    for oy in range(height):
        for ox in range(width):
            x0, x1 = ox * sw / width, (ox + 1) * sw / width
            y0, y1 = oy * sh / height, (oy + 1) * sh / height
            weights = {}
            clear = 0.0
            for sy in range(int(y0), min(sh, int(y1 + 0.9999))):
                for sx in range(int(x0), min(sw, int(x1 + 0.9999))):
                    area = (min(x1, sx + 1) - max(x0, sx)) * (min(y1, sy + 1) - max(y0, sy))
                    if area <= 0:
                        continue
                    pixel = sprite.getpixel((sx, sy))
                    if pixel[3] == 0:
                        clear += area
                    else:
                        weights[pixel] = weights.get(pixel, 0.0) + area
            covered = sum(weights.values())
            if covered > clear:
                result.putpixel((ox, oy), max(weights, key=weights.get))
    return result


def render(sprite, size):
    sw, sh = sprite.size
    scale = size // max(sw, sh)
    fit = size / max(sw, sh)
    if scale >= 1 and scale / fit >= WHOLE_SCALE_FILL:
        art = sprite.resize((sw * scale, sh * scale), Image.NEAREST)
    elif fit >= 1:
        art = sprite.resize((round(sw * fit), round(sh * fit)), Image.NEAREST)
    else:
        art = majority_downscale(sprite, max(1, round(sw * fit)), max(1, round(sh * fit)))
    icon = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    icon.paste(art, ((size - art.width) // 2, (size - art.height) // 2))
    return icon


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--preview", type=Path)
    parser.add_argument("--out", type=Path, default=ICON_PATH)
    args = parser.parse_args()
    sprite = sprite_image()
    images = [render(sprite, size) for size in SIZES]
    args.out.parent.mkdir(parents=True, exist_ok=True)
    write_ico(images, args.out)
    if args.preview:
        preview(images, args.preview)
    print(f"wrote {args.out} ({args.out.stat().st_size} bytes, sprite {sprite.size}, sizes {SIZES})")
    return 0


if __name__ == "__main__":
    sys.exit(main())
