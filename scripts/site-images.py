"""Generate the landing page's raster images: site/assets/og-image.png (1200x630) and favicon-32.png.

Run from the repo root:  python scripts/site-images.py   (needs Pillow; uses Windows' Segoe UI / Consolas fonts)
"""
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parent.parent
ASSETS = ROOT / "site" / "assets"
FONTS = Path(r"C:\Windows\Fonts")

BG, BG2, LINE = "#0b0b10", "#111118", "#2a2a3a"
TEXT, MUTED, DIM = "#ececf4", "#a3a3b8", "#7c7c92"
ACCENT, BLUE, RED, CYAN, ORANGE = "#818CF8", "#60A5FA", "#F87171", "#8fd3e8", "#FB923C"


def font(name, size):
    try:
        return ImageFont.truetype(str(FONTS / name), size)
    except OSError:
        return ImageFont.load_default(size)


def og_image():
    s = 2  # draw at 2x, downsample for smooth edges
    w, h = 1200 * s, 630 * s
    img = Image.new("RGB", (w, h), BG)
    d = ImageDraw.Draw(img)

    # soft accent glow, top right
    glow = Image.new("RGB", (w, h), BG)
    gd = ImageDraw.Draw(glow)
    for i in range(40, 0, -1):
        r = i * 22 * s
        c = int(11 + (40 - i) * 0.9)
        gd.ellipse((w - 300 * s - r, -120 * s - r, w - 300 * s + r, -120 * s + r), fill=(c, c, min(255, c + 14 + (40 - i))))
    img = Image.blend(img, glow, 0.6)
    d = ImageDraw.Draw(img)

    sans_b, sans, mono = font("segoeuib.ttf", 64 * s), font("segoeui.ttf", 30 * s), font("consola.ttf", 17 * s)
    small_b = font("segoeuib.ttf", 22 * s)

    x0 = 72 * s
    d.text((x0, 70 * s), "Shepherd Term", font=font("segoeuib.ttf", 40 * s), fill=ACCENT)
    d.text((x0 + 108 * s, 74 * s), "for Windows", font=font("segoeui.ttf", 36 * s), fill=MUTED)
    y = 150 * s
    for line in ("The terminal built", "for running many AI", "coding agents at once"):
        d.text((x0, y), line, font=sans_b, fill=TEXT)
        y += 76 * s
    d.text((x0, y + 18 * s), "Windows-native · Claude Code & Codex aware", font=sans, fill=MUTED)

    # status legend (glyph + word, never color alone)
    ly = 540 * s
    lx = x0
    for glyph, label, col, filled in (("⟳", "Working", BLUE, False), ("!", "Needs you", RED, True), ("", "Idle", DIM, False)):
        r = 13 * s
        cx, cy = lx + r, ly + r
        if filled:
            d.ellipse((cx - r, cy - r, cx + r, cy + r), fill=col)
            d.text((cx, cy), glyph, font=small_b, fill=BG, anchor="mm")
        elif glyph:
            d.ellipse((cx - r, cy - r, cx + r, cy + r), outline=col, width=3 * s)
            d.text((cx, cy), glyph, font=font("seguisym.ttf", 18 * s), fill=col, anchor="mm")
        else:
            d.ellipse((cx - r + 3 * s, cy - r + 3 * s, cx + r - 3 * s, cy + r - 3 * s), fill="#1f1f2a", outline="#6b7280", width=2 * s)
        d.text((cx + r + 10 * s, cy), label, font=small_b, fill=TEXT, anchor="lm")
        lx += (r * 2 + 26 * s + int(d.textlength(label, font=small_b)) + 10 * s)

    # tiny window mockup, right
    wx, wy, ww, wh = 760 * s, 150 * s, 380 * s, 330 * s
    d.rounded_rectangle((wx, wy, wx + ww, wy + wh), radius=16 * s, fill=BG2, outline=LINE, width=2 * s)
    d.text((wx + 16 * s, wy + 12 * s), "Shepherd Term", font=font("segoeuib.ttf", 16 * s), fill=ACCENT)
    pw = (ww - 4 * 10 * s) // 3
    panes = ((BLUE, "Working", "⟳"), (RED, "Needs you", "!"), ("#3a3a4e", "Idle", ""))
    for i, (col, label, glyph) in enumerate(panes):
        px = wx + 10 * s + i * (pw + 10 * s)
        py = wy + 44 * s
        d.rounded_rectangle((px, py, px + pw, wy + wh - 12 * s), radius=8 * s, fill=BG, outline=col, width=(4 if i == 1 else 3) * s)
        d.text((px + 10 * s, py + 12 * s), label, font=font("segoeuib.ttf", 13 * s), fill=col if i < 2 else DIM)
        if i == 1:
            cx, cy = px + pw - 20 * s, py + 21 * s
            d.ellipse((cx - 11 * s, cy - 11 * s, cx + 11 * s, cy + 11 * s), fill=RED)
            d.text((cx, cy), "!", font=font("segoeuib.ttf", 16 * s), fill=BG, anchor="mm")
        lines = {
            0: [("● Bash", BLUE), ("(npm test)", CYAN), ("  Running…", DIM), ("+ i.qty", BLUE), ("- i.price", ORANGE)],
            1: [("Proceed?", TEXT), ("> 1. Yes", ACCENT), ("  2. No", MUTED)],
            2: [("• Ran git", BLUE), ("Done.", TEXT)],
        }[i]
        ty = py + 48 * s
        for txt, c in lines:
            d.text((px + 10 * s, ty), txt, font=mono, fill=c)
            ty += 24 * s

    img = img.resize((1200, 630), Image.LANCZOS)
    img.save(ASSETS / "og-image.png", optimize=True)


def favicon_png():
    s = 256
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    k = s / 64
    d.rounded_rectangle((2 * k, 2 * k, 62 * k, 62 * k), radius=14 * k, fill=BG2, outline=LINE, width=int(2 * k))
    d.line([(15 * k, 22 * k), (26 * k, 32 * k), (15 * k, 42 * k)], fill=ACCENT, width=int(6 * k), joint="curve")
    d.line([(31 * k, 44 * k), (45 * k, 44 * k)], fill="#c9c9d6", width=int(6 * k))
    d.ellipse((40 * k, 9 * k, 56 * k, 25 * k), fill=RED)
    d.line([(48 * k, 12.5 * k), (48 * k, 17.5 * k)], fill=BG, width=int(2.6 * k))
    d.ellipse((46.6 * k, 19.6 * k, 49.4 * k, 22.4 * k), fill=BG)
    img.resize((32, 32), Image.LANCZOS).save(ASSETS / "favicon-32.png", optimize=True)


if __name__ == "__main__":
    ASSETS.mkdir(parents=True, exist_ok=True)
    og_image()
    favicon_png()
    print("wrote", ASSETS / "og-image.png", "and", ASSETS / "favicon-32.png")
