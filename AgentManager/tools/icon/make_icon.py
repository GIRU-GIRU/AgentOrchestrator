"""Builds AgentManager.App/AgentManager.ico from the MASTER AGENT chip (Components/MasterChip.razor, the .master-* rules in app.css).

    python -I tools/icon/make_icon.py [--preview out.png]

The shapes and colours are the chip's own, read off MasterChip.razor and app.css: change them there first, then here.
Sizes of 24 px and under draw a simpler chip (three pins a side, a solid core, no traces), because the full one's
twenty half-pixel pins smear into a grey ring at that size.
"""

import argparse
import io
import struct
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter

VIEW = 48
SUPERSAMPLE = 8
SIZES = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
SMALL_MAX = 24
GLOW_MIN = 48

MASTER = (0x4F, 0xD8, 0xFF)
PIN = (0x2F, 0x9F, 0xD8)
PIN_LIT = (0xE6, 0xFC, 0xFF)
BODY_FILL = (0x07, 0x13, 0x1D)
DIE_STROKE = (0xA8, 0xF2, 0xFF)
PULSE = (0xC4, 0xF8, 0xFF)
GLOW = (0x28, 0xBE, 0xFF)

BODY = [(13, 9), (39, 9), (39, 39), (9, 39), (9, 13)]
TRACES = [((9, 13), (17, 17)), ((39, 9), (31, 17)), ((39, 39), (31, 31)), ((9, 39), (17, 31))]
FULL_PINS = [15, 19, 24, 29, 33]
SMALL_PINS = [17, 24, 31]
LIT_PIN_INDEX = 2

ROOT = Path(__file__).resolve().parents[2]
ICON_PATH = ROOT / "AgentManager.App" / "AgentManager.ico"


def blend(over, under, alpha):
    return tuple(round(o * alpha + u * (1 - alpha)) for o, u in zip(over, under))


DIE_FILL = blend((40, 170, 255), BODY_FILL, 0.14)


def offset_convex(points, distance):
    """Moves every edge of a convex polygon outward by distance (inward when negative)."""
    area = sum(x0 * y1 - x1 * y0 for (x0, y0), (x1, y1) in zip(points, points[1:] + points[:1]))
    turn = 1 if area > 0 else -1
    lines = []
    for (x0, y0), (x1, y1) in zip(points, points[1:] + points[:1]):
        dx, dy = x1 - x0, y1 - y0
        length = (dx * dx + dy * dy) ** 0.5
        nx, ny = turn * dy / length, -turn * dx / length
        lines.append(((x0 + nx * distance, y0 + ny * distance), (dx, dy)))
    result = []
    for (p, d), (q, e) in zip(lines[-1:] + lines[:-1], lines):
        cross = d[0] * e[1] - d[1] * e[0]
        t = ((q[0] - p[0]) * e[1] - (q[1] - p[1]) * e[0]) / cross
        result.append((p[0] + d[0] * t, p[1] + d[1] * t))
    return result


def stroked_polygon(draw, points, width, stroke, fill, to_px):
    draw.polygon([to_px(p) for p in offset_convex(points, width / 2)], fill=stroke)
    draw.polygon([to_px(p) for p in offset_convex(points, -width / 2)], fill=fill)


def thick_line(start, end, width):
    (x0, y0), (x1, y1) = start, end
    dx, dy = x1 - x0, y1 - y0
    length = (dx * dx + dy * dy) ** 0.5
    nx, ny = -dy / length * width / 2, dx / length * width / 2
    return [(x0 + nx, y0 + ny), (x1 + nx, y1 + ny), (x1 - nx, y1 - ny), (x0 - nx, y0 - ny)]


def pin_rects(offsets, width):
    half = width / 2
    rects = []
    for x in offsets:
        rects.append((x - half, 3, x + half, 9))
    for y in offsets:
        rects.append((39, y - half, 45, y + half))
    for x in reversed(offsets):
        rects.append((x - half, 39, x + half, 45))
    for y in reversed(offsets):
        rects.append((3, y - half, 9, y + half))
    return rects


def render(size):
    small = size <= SMALL_MAX
    canvas = size * SUPERSAMPLE
    one_pixel = VIEW / size
    shrink = 0.92 if size >= GLOW_MIN else 1.0
    unit = canvas / VIEW * shrink
    centre = canvas / 2

    def to_px(point):
        x, y = point
        return (centre + (x - VIEW / 2) * unit, centre + (y - VIEW / 2) * unit)

    def rect_px(rect):
        x0, y0 = to_px(rect[:2])
        x1, y1 = to_px(rect[2:])
        return [x0, y0, x1 - 1, y1 - 1]

    art = Image.new("RGBA", (canvas, canvas), (0, 0, 0, 0))
    draw = ImageDraw.Draw(art)

    offsets = SMALL_PINS if small else FULL_PINS
    pin_width = max(1.7, one_pixel * (1.0 if small else 0.9))
    for index, rect in enumerate(pin_rects(offsets, pin_width)):
        lit = not small and index == LIT_PIN_INDEX
        draw.rectangle(rect_px(rect), fill=PIN_LIT if lit else PIN)

    stroked_polygon(draw, BODY, max(1.7, one_pixel), MASTER, BODY_FILL, to_px)

    if small:
        core = (18, 18, 30, 30)
        draw.rectangle(rect_px(core), fill=PULSE)
    else:
        traces = Image.new("RGBA", (canvas, canvas), (0, 0, 0, 0))
        trace_draw = ImageDraw.Draw(traces)
        for start, end in TRACES:
            trace_draw.polygon([to_px(p) for p in thick_line(start, end, max(0.9, one_pixel * 0.6))], fill=MASTER + (140,))
        art.alpha_composite(traces)
        die = [(17, 17), (31, 17), (31, 31), (17, 31)]
        stroked_polygon(draw, die, max(1.3, one_pixel * 0.8), DIE_STROKE, DIE_FILL, to_px)
        draw.rectangle(rect_px((20.5, 20.5, 27.5, 27.5)), fill=PULSE)

    if size >= GLOW_MIN:
        alpha = art.getchannel("A").filter(ImageFilter.GaussianBlur(1.4 * unit))
        glow = Image.new("RGBA", (canvas, canvas), GLOW + (0,))
        glow.putalpha(alpha.point(lambda a: round(a * 0.75)))
        glow.alpha_composite(art)
        art = glow

    return art.resize((size, size), Image.LANCZOS)


def bmp_entry(image):
    width, height = image.size
    pixels = image.tobytes("raw", "BGRA")
    row = width * 4
    flipped = b"".join(pixels[y * row:(y + 1) * row] for y in reversed(range(height)))
    mask_row = ((width + 31) // 32) * 4
    alpha = image.getchannel("A")
    mask = bytearray()
    for y in reversed(range(height)):
        bits = bytearray(mask_row)
        for x in range(width):
            if alpha.getpixel((x, y)) == 0:
                bits[x // 8] |= 0x80 >> (x % 8)
        mask += bits
    header = struct.pack("<IiiHHIIiiII", 40, width, height * 2, 1, 32, 0, len(flipped) + len(mask), 0, 0, 0, 0)
    return header + flipped + bytes(mask)


def png_entry(image):
    buffer = io.BytesIO()
    image.save(buffer, format="PNG", optimize=True)
    return buffer.getvalue()


def write_ico(images, path):
    blobs = [png_entry(image) if image.size[0] >= 256 else bmp_entry(image) for image in images]
    directory = struct.pack("<HHH", 0, 1, len(images))
    offset = 6 + 16 * len(images)
    entries = b""
    for image, blob in zip(images, blobs):
        width, height = image.size
        entries += struct.pack("<BBBBHHII", width % 256, height % 256, 0, 0, 1, 32, len(blob), offset)
        offset += len(blob)
    path.write_bytes(directory + entries + b"".join(blobs))


def preview(images, path):
    zoom = 4
    backgrounds = [(0x0B, 0x0F, 0x17), (0x20, 0x20, 0x20), (0xF3, 0xF3, 0xF3)]
    width = sum(image.size[0] * zoom + 16 for image in images) + 16
    band = max(image.size[1] for image in images) * zoom + 32
    sheet = Image.new("RGB", (width, band * len(backgrounds) * 2))
    for row, background in enumerate(backgrounds):
        for half in range(2):
            top = (row * 2 + half) * band
            sheet.paste(background, (0, top, width, top + band))
            x = 16
            for image in images:
                shown = image.resize((image.size[0] * zoom, image.size[1] * zoom), Image.NEAREST) if half else image
                sheet.paste(shown, (x, top + 16), shown)
                x += image.size[0] * zoom + 16
    sheet.save(path)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--preview", type=Path)
    parser.add_argument("--out", type=Path, default=ICON_PATH)
    args = parser.parse_args()
    images = [render(size) for size in SIZES]
    write_ico(images, args.out)
    if args.preview:
        preview(images, args.preview)
    print(f"wrote {args.out} ({args.out.stat().st_size} bytes, sizes {SIZES})")
    return 0


if __name__ == "__main__":
    sys.exit(main())
