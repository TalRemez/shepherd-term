"""Generate the Shepherd Term sheep logo assets.

The geometry is defined once here and emitted both as SVG (sheep.svg,
sheep-mono.svg) and rasterised with Pillow (PNG / ICO / og card / preview).
Small icon sizes use a separately hand-tuned, simplified geometry.

    python assets/brand/build_brand.py
"""
from __future__ import annotations

import io
import math
import struct
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

OUT = Path(__file__).resolve().parent

# Palette (site): accent indigo, near-black background, light text.
ACCENT = "#818CF8"
ACCENT_DEEP = "#6366F1"  # bottom of the tile gradient, a touch more contrast
INK = "#1E1B4B"          # deep indigo outline (never pure black on indigo)
FACE = "#0B0B10"         # head / legs
WOOL = "#F4F4FA"         # body fill (slightly cooler than #e8e8f0)
BG = "#0B0B10"
TEXT = "#E8E8F0"
MUTED = "#A1A1B5"


def hexrgb(h: str, a: int = 255):
    h = h.lstrip("#")
    return (int(h[0:2], 16), int(h[2:4], 16), int(h[4:6], 16), a)


# --------------------------------------------------------------------------
# Primitives. Each knows how to write itself to SVG and to a polygon list.
# `grow` inflates the shape uniformly (used for outlines / knockout gaps).
# --------------------------------------------------------------------------
class Circle:
    def __init__(self, cx, cy, r):
        self.cx, self.cy, self.r = cx, cy, r

    def svg(self, grow=0.0, attrs=""):
        return f'<circle cx="{self.cx:g}" cy="{self.cy:g}" r="{self.r + grow:g}"{attrs}/>'

    def poly(self, grow=0.0, n=96):
        r = self.r + grow
        return [(self.cx + r * math.cos(2 * math.pi * i / n),
                 self.cy + r * math.sin(2 * math.pi * i / n)) for i in range(n)]


class Ellipse:
    def __init__(self, cx, cy, rx, ry, rot=0.0):
        self.cx, self.cy, self.rx, self.ry, self.rot = cx, cy, rx, ry, rot

    def svg(self, grow=0.0, attrs=""):
        t = f' transform="rotate({self.rot:g} {self.cx:g} {self.cy:g})"' if self.rot else ""
        return (f'<ellipse cx="{self.cx:g}" cy="{self.cy:g}" rx="{self.rx + grow:g}" '
                f'ry="{self.ry + grow:g}"{t}{attrs}/>')

    def poly(self, grow=0.0, n=96):
        a = math.radians(self.rot)
        rx, ry = self.rx + grow, self.ry + grow
        pts = []
        for i in range(n):
            t = 2 * math.pi * i / n
            x, y = rx * math.cos(t), ry * math.sin(t)
            pts.append((self.cx + x * math.cos(a) - y * math.sin(a),
                        self.cy + x * math.sin(a) + y * math.cos(a)))
        return pts


class RRect:
    def __init__(self, x, y, w, h, r):
        self.x, self.y, self.w, self.h, self.r = x, y, w, h, r

    def svg(self, grow=0.0, attrs=""):
        g = grow
        return (f'<rect x="{self.x - g:g}" y="{self.y - g:g}" width="{self.w + 2 * g:g}" '
                f'height="{self.h + 2 * g:g}" rx="{self.r + g:g}"{attrs}/>')

    def poly(self, grow=0.0, n=16):
        x0, y0 = self.x - grow, self.y - grow
        x1, y1 = self.x + self.w + grow, self.y + self.h + grow
        r = min(self.r + grow, (x1 - x0) / 2, (y1 - y0) / 2)
        pts = []
        for (cx, cy, a0) in ((x1 - r, y0 + r, -90), (x1 - r, y1 - r, 0),
                             (x0 + r, y1 - r, 90), (x0 + r, y0 + r, 180)):
            for i in range(n + 1):
                a = math.radians(a0 + 90 * i / n)
                pts.append((cx + r * math.cos(a), cy + r * math.sin(a)))
        return pts


class Stroke:
    """Open polyline with round caps/joins (the `>_` prompt)."""

    def __init__(self, pts, width):
        self.pts, self.width = pts, width

    def svg(self, attrs=""):
        d = "M" + " L".join(f"{x:g} {y:g}" for x, y in self.pts)
        return (f'<path d="{d}" fill="none" stroke-width="{self.width:g}" '
                f'stroke-linecap="round" stroke-linejoin="round"{attrs}/>')


# --------------------------------------------------------------------------
# Sheep geometry
# --------------------------------------------------------------------------
class Sheep:
    def __init__(self, unit, tile, tile_r, body, legs, head, ears, tuft, eyes,
                 prompt, outline, gap):
        self.unit = unit        # canvas size in design units
        self.tile = tile        # (x, y, w, h)
        self.tile_r = tile_r
        self.body = body        # list of shapes forming the fleece
        self.legs = legs
        self.head = head
        self.ears = ears
        self.tuft = tuft        # fleece on top of the head
        self.eyes = eyes
        self.prompt = prompt    # list[Stroke] or []
        self.outline = outline  # outline width (design units)
        self.gap = gap          # knockout gap for the mono variant


def cloud(cx, cy, rx, ry, bump_r, n, phase=0.0):
    """Scalloped cloud: a core ellipse plus `n` bumps around its rim."""
    shapes = [Ellipse(cx, cy, rx, ry)]
    for i in range(n):
        t = phase + 2 * math.pi * i / n
        shapes.append(Circle(round(cx + rx * math.cos(t), 2),
                             round(cy + ry * math.sin(t), 2), bump_r))
    return shapes


# Master geometry, 512 design units. Sheep faces left, looking at the viewer.
MASTER = Sheep(
    unit=512,
    tile=(16, 16, 480, 480), tile_r=108,
    body=cloud(300, 244, 100, 66, 50, 11, phase=0.15),
    legs=[RRect(218, 300, 32, 96, 16), RRect(272, 300, 32, 90, 16),
          RRect(328, 300, 32, 90, 16), RRect(382, 300, 32, 96, 16)],
    head=Ellipse(156, 250, 58, 72, -18),
    ears=[Ellipse(94, 202, 40, 19, 28), Ellipse(212, 188, 36, 17, -30)],
    tuft=[Circle(154, 184, 26), Circle(184, 178, 24), Circle(128, 194, 20)],
    eyes=[Circle(134, 250, 10), Circle(176, 243, 10)],
    prompt=[Stroke([(270, 220), (300, 244), (270, 268)], 18),
            Stroke([(320, 270), (360, 270)], 18)],
    outline=10, gap=14,
)

# Hand-tuned small geometry on a 24-unit pixel grid (used for 20-40 px;
# 16 px is pixel art, see PIXELS).
# Fewer, chunkier bumps; smaller head with a clear ear; two legs; no eyes,
# no prompt, no tuft, no outline.
SMALL = Sheep(
    unit=24,
    tile=(0, 0, 24, 24), tile_r=5,
    body=[RRect(8, 6.5, 14, 9.5, 4.5), Circle(10.5, 7.5, 2.8), Circle(15, 6, 3.0),
          Circle(19.5, 7.5, 2.6), Circle(20.5, 12, 2.6), Circle(16, 15, 2.4),
          Circle(11, 15, 2.4)],
    legs=[RRect(10, 15, 2.5, 5.5, 1), RRect(17.5, 15, 2.5, 5.5, 1)],
    head=Ellipse(6.6, 12, 3.5, 4.3, -20),
    ears=[Ellipse(2.9, 9.4, 2.3, 1.15, 25)],
    tuft=[],
    eyes=[],
    prompt=[],
    outline=0.0, gap=1.2,
)

# 48 px: master shape without eyes/prompt, two chunkier legs.
MID = Sheep(**{**MASTER.__dict__, "eyes": [], "prompt": [],
               "legs": [RRect(220, 300, 42, 96, 21), RRect(370, 300, 42, 96, 21)]})


# --------------------------------------------------------------------------
# SVG output
# --------------------------------------------------------------------------
def sheep_svg(s: Sheep) -> str:
    u = s.unit
    tx, ty, tw, th = s.tile
    o = s.outline
    parts = [
        f'<svg xmlns="http://www.w3.org/2000/svg" width="{u}" height="{u}" viewBox="0 0 {u} {u}">',
        "  <title>Shepherd Term</title>",
        "  <defs>",
        '    <linearGradient id="tile" x1="0" y1="0" x2="0" y2="1">',
        f'      <stop offset="0" stop-color="{ACCENT}"/>',
        f'      <stop offset="1" stop-color="{ACCENT_DEEP}"/>',
        "    </linearGradient>",
        "  </defs>",
        f'  <rect x="{tx}" y="{ty}" width="{tw}" height="{th}" rx="{s.tile_r}" fill="url(#tile)"/>',
        f'  <g fill="{FACE}">',
        *("    " + l.svg() for l in s.legs),
        "  </g>",
    ]
    if o:
        parts += [f'  <g fill="{INK}">', *("    " + b.svg(o) for b in s.body), "  </g>"]
    parts += [f'  <g fill="{WOOL}">', *("    " + b.svg() for b in s.body), "  </g>"]
    parts += [f'  <g fill="{FACE}">', *("    " + e.svg() for e in s.ears),
              "    " + s.head.svg(), "  </g>"]
    if s.tuft:
        parts += [f'  <g fill="{WOOL}">', *("    " + t.svg() for t in s.tuft), "  </g>"]
    if s.eyes:
        parts += [f'  <g fill="{WOOL}">', *("    " + e.svg() for e in s.eyes), "  </g>"]
    if s.prompt:
        parts += [f'  <g stroke="{ACCENT_DEEP}">', *("    " + p.svg() for p in s.prompt), "  </g>"]
    parts.append("</svg>")
    return "\n".join(parts) + "\n"


def mono_svg(s: Sheep) -> str:
    """Single-colour silhouette (currentColor) with knockout gaps, no tile."""
    u, g = s.unit, s.gap
    hole = 'fill="black"'
    p = [
        f'<svg xmlns="http://www.w3.org/2000/svg" width="{u}" height="{u}" viewBox="0 0 {u} {u}" fill="currentColor">',
        "  <title>Shepherd Term</title>",
        "  <defs>",
        '    <mask id="fleece" maskUnits="userSpaceOnUse">',
        f'      <rect width="{u}" height="{u}" fill="white"/>',
        *("      " + e.svg(g, " " + hole) for e in [s.head, *s.ears]),
        "    </mask>",
        '    <mask id="legs" maskUnits="userSpaceOnUse">',
        f'      <rect width="{u}" height="{u}" fill="white"/>',
        *("      " + b.svg(g, " " + hole) for b in s.body),
        "    </mask>",
        '    <mask id="face" maskUnits="userSpaceOnUse">',
        f'      <rect width="{u}" height="{u}" fill="white"/>',
        *("      " + t.svg(g, " " + hole) for t in s.tuft),
        *("      " + e.svg(0, " " + hole) for e in s.eyes),
        "    </mask>",
        "  </defs>",
        '  <g mask="url(#legs)">', *("    " + l.svg() for l in s.legs), "  </g>",
        '  <g mask="url(#fleece)">', *("    " + b.svg() for b in s.body), "  </g>",
        '  <g mask="url(#face)">', *("    " + e.svg() for e in [*s.ears, s.head]), "  </g>",
        *("  " + t.svg() for t in s.tuft),
        "</svg>",
    ]
    return "\n".join(p) + "\n"


# --------------------------------------------------------------------------
# Raster output (supersampled polygons, box-filtered down)
# --------------------------------------------------------------------------
def _mask(shapes, scale, size, grow=0.0):
    m = Image.new("L", (size, size), 0)
    d = ImageDraw.Draw(m)
    for sh in shapes:
        d.polygon([(x * scale, y * scale) for x, y in sh.poly(grow)], fill=255)
    return m


def _stroke_mask(strokes, scale, size):
    m = Image.new("L", (size, size), 0)
    d = ImageDraw.Draw(m)
    for st in strokes:
        w = st.width * scale
        pts = [(x * scale, y * scale) for x, y in st.pts]
        d.line(pts, fill=255, width=round(w), joint="curve")
        for x, y in pts:
            d.ellipse((x - w / 2, y - w / 2, x + w / 2, y + w / 2), fill=255)
    return m


def _sub(a, b):
    from PIL import ImageChops
    return ImageChops.subtract(a, b)


def render(s: Sheep, px: int, ss: int = 16, tile=True, mono=None) -> Image.Image:
    size = px * ss
    k = size / s.unit
    img = Image.new("RGBA", (size, size), (0, 0, 0, 0))

    def paint(mask, color):
        img.paste(Image.new("RGBA", (size, size), hexrgb(color)), (0, 0), mask)

    if mono:
        legs = _sub(_mask(s.legs, k, size), _mask(s.body, k, size, s.gap))
        fleece = _sub(_mask(s.body, k, size), _mask([s.head, *s.ears], k, size, s.gap))
        face = _mask([*s.ears, s.head], k, size)
        if s.tuft:
            face = _sub(face, _mask(s.tuft, k, size, s.gap))
        if s.eyes:
            face = _sub(face, _mask(s.eyes, k, size))
        for m in (legs, fleece, face, _mask(s.tuft, k, size)):
            paint(m, mono)
        return img.reduce(ss)

    if tile:
        tx, ty, tw, th = s.tile
        grad = Image.new("RGBA", (1, 256))
        c0, c1 = hexrgb(ACCENT), hexrgb(ACCENT_DEEP)
        for i in range(256):
            t = i / 255
            grad.putpixel((0, i), tuple(round(c0[j] + (c1[j] - c0[j]) * t) for j in range(4)))
        grad = grad.resize((size, size), Image.BILINEAR)
        img.paste(grad, (0, 0), _mask([RRect(tx, ty, tw, th, s.tile_r)], k, size))
    paint(_mask(s.legs, k, size), FACE)
    if s.outline:
        paint(_mask(s.body, k, size, s.outline), INK)
    paint(_mask(s.body, k, size), WOOL)
    paint(_mask([*s.ears, s.head], k, size), FACE)
    if s.tuft:
        paint(_mask(s.tuft, k, size), WOOL)
    if s.eyes:
        paint(_mask(s.eyes, k, size), WOOL)
    if s.prompt:
        paint(_stroke_mask(s.prompt, k, size), ACCENT_DEEP)
    return img.reduce(ss)


# Hand-drawn pixel art for the smallest size: T tile, t tile edge (partial
# alpha), W wool, D face/legs, v / d half-blends of wool / face with the
# tile (hand anti-aliasing), . transparent. Crisp edges beat any
# antialiased downscale at 16 px.
PIXELS = {
    16: """
.tTTTTTTTTTTTTt.
tTTTTTTTTTTTTTTt
TTTTTTTTTTTTTTTT
TTTTTvWWvWWvTTTT
TTTTTWWWWWWWWvTT
TdTdDDWWWWWWWWvT
TDDDDDDWWWWWWWWT
TTDDDDDWWWWWWWWT
TTDDDDDWWWWWWWWT
TTdDDDDWWWWWWWWT
TTTdDDWWWWWWWWvT
TTTTTvWWvWWWWvTT
TTTTTTDDTTTDDTTT
TTTTTTDDTTTDDTTT
tTTTTTTTTTTTTTTt
.tTTTTTTTTTTTTt.
""",
}


def pixel_icon(grid: str) -> Image.Image:
    rows = grid.strip().splitlines()
    n = len(rows)
    im = Image.new("RGBA", (n, n))
    c0, c1 = hexrgb(ACCENT), hexrgb(ACCENT_DEEP)
    for y, row in enumerate(rows):
        t = y / (n - 1)
        tc = tuple(round(c0[j] + (c1[j] - c0[j]) * t) for j in range(3))
        pal = {".": (0, 0, 0, 0), "T": tc + (255,), "t": tc + (140,),
               "W": hexrgb(WOOL), "D": hexrgb(FACE)}
        pal["v"] = tuple((a + b) // 2 for a, b in zip(pal["W"], pal["T"]))
        pal["d"] = tuple((a + b) // 2 for a, b in zip(pal["D"], pal["T"]))
        for x, ch in enumerate(row):
            im.putpixel((x, y), pal[ch])
    return im


def geometry_for(px: int) -> Sheep:
    if px <= 40:
        return SMALL
    if px <= 48:
        return MID
    return MASTER


def icon(px: int) -> Image.Image:
    if px in PIXELS:
        return pixel_icon(PIXELS[px])
    return render(geometry_for(px), px)


# --------------------------------------------------------------------------
# ICO writer (PNG-compressed entries; supported by Windows Vista+)
# --------------------------------------------------------------------------
ICO_SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]


def write_ico(path: Path, images: list[Image.Image]):
    blobs = []
    for im in images:
        b = io.BytesIO()
        im.save(b, "PNG", optimize=True)
        blobs.append(b.getvalue())
    head = struct.pack("<HHH", 0, 1, len(images))
    offset = 6 + 16 * len(images)
    entries = b""
    for im, data in zip(images, blobs):
        w, h = im.size
        entries += struct.pack("<BBBBHHII", w % 256, h % 256, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
    path.write_bytes(head + entries + b"".join(blobs))


# --------------------------------------------------------------------------
# Social card and review sheet
# --------------------------------------------------------------------------
FONT_DIR = Path("C:/Windows/Fonts")


def font(name, size):
    return ImageFont.truetype(str(FONT_DIR / name), size)


def og_card() -> Image.Image:
    W, H = 1200, 630
    card = Image.new("RGBA", (W, H), hexrgb(BG))
    d = ImageDraw.Draw(card)
    # faint indigo glow behind the mark
    glow = Image.new("L", (W, H), 0)
    ImageDraw.Draw(glow).ellipse((60, 115, 500, 555), fill=46)
    from PIL import ImageFilter
    glow = glow.filter(ImageFilter.GaussianBlur(70))
    card.paste(Image.new("RGBA", (W, H), hexrgb(ACCENT)), (0, 0), glow)
    logo = render(MASTER, 320, ss=6)
    card.alpha_composite(logo, (100, 155))
    d.text((480, 222), "Shepherd Term", font=font("segoeuib.ttf", 80), fill=hexrgb(TEXT))
    d.text((484, 328), "Shepherd many AI coding agents at once", font=font("segoeui.ttf", 34),
           fill=hexrgb(MUTED))
    d.text((486, 390), "> sterm", font=font("consolab.ttf", 32), fill=hexrgb(ACCENT))
    return card.convert("RGB")


def preview(card: Image.Image) -> Image.Image:
    """Review sheet: real-size icons, 6x zooms of the small sizes, mono
    variant, a taskbar-like strip, and the og card at 50 %."""
    sizes = [16, 24, 32, 48, 256]
    W, H = 1240, 1250
    sheet = Image.new("RGBA", (W, H), hexrgb("#2a2a33"))
    d = ImageDraw.Draw(sheet)
    lab = font("segoeui.ttf", 16)
    y = 0
    for name, bg, fg, mono_col in (("dark", "#1c1c1c", "#ffffff", TEXT),
                                   ("light", "#f3f3f3", "#000000", BG)):
        d.rectangle((0, y, W, y + 420), fill=hexrgb(bg))
        d.text((16, y + 8), f"on {name}", font=lab, fill=hexrgb(fg))
        # actual size, bottom-aligned
        x = 20
        for s in sizes:
            sheet.alpha_composite(icon(s), (x, y + 40 + 256 - s))
            d.text((x, y + 304), f"{s}px", font=lab, fill=hexrgb(fg))
            x += max(s, 40) + 28
        # 6x nearest-neighbour zooms of the small sizes
        x0 = x + 10
        for s in (16, 24, 32):
            z = icon(s).resize((s * 6, s * 6), Image.NEAREST)
            sheet.alpha_composite(z, (x0, y + 40))
            d.text((x0, y + 40 + s * 6 + 4), f"{s}px x6", font=lab, fill=hexrgb(fg))
            x0 += s * 6 + 20
        # mono variant (no tile), actual sizes
        x = 20
        d.text((x, y + 340), "mono:", font=lab, fill=hexrgb(fg))
        x += 60
        for s in (16, 24, 32, 48, 64):
            g = SMALL if s <= 40 else MASTER
            sheet.alpha_composite(render(g, s, mono=mono_col), (x, y + 400 - s))
            x += s + 24
        y += 430
    # taskbar-like strips at 1x (24 px icons in 48 px buttons, then 32 px)
    for i, bg in enumerate(("#202020", "#eeeeee")):
        d.rectangle((0, y + i * 48, 560, y + i * 48 + 47), fill=hexrgb(bg))
        for j in range(5):
            sheet.alpha_composite(icon(24), (12 + j * 48, y + i * 48 + 12))
            sheet.alpha_composite(icon(32), (270 + j * 56, y + i * 48 + 8))
    small = card.resize((600, 315), Image.LANCZOS).convert("RGBA")
    sheet.alpha_composite(small, (W - 620, y))
    d.text((W - 620, y + 320), "og.png at 50%", font=lab, fill=hexrgb(TEXT))
    return sheet.convert("RGB")


def main():
    (OUT / "sheep.svg").write_text(sheep_svg(MASTER), encoding="utf-8")
    (OUT / "sheep-mono.svg").write_text(mono_svg(MASTER), encoding="utf-8")
    render(MASTER, 512, ss=4).save(OUT / "sheep-512.png", optimize=True)
    write_ico(OUT / "sheep.ico", [icon(s) for s in ICO_SIZES])
    card = og_card()
    card.save(OUT / "og.png", optimize=True)
    preview(card).save(OUT / "preview.png", optimize=True)


if __name__ == "__main__":
    main()
