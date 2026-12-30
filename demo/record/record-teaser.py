"""Record and compose a real-footage teaser video of cmux for Windows.

    python demo/record/record-teaser.py                 # record the live app, then compose
    python demo/record/record-teaser.py --dry-run       # title cards only (no app needed)
    python demo/record/record-teaser.py --frames-dir demo/out/frames-20261230-140000   # re-compose

Recording drives the running cmux (cmuxw.exe) only through its CLI (cmux.exe): it creates the
"cmux demo" / "cmux demo 2" workspaces from layout presets (copied into
%LOCALAPPDATA%\\cmux\\layouts), runs palette commands, opens Search all panes, and answers the
fake agents' questions with `cmux send`. It never sends keystrokes or input to any window. The
window is captured with PrintWindow at ~8 fps (optionally resized to 1920x1080 first, then put
back).

Output: demo/out/cmux-teaser.mp4 (H.264, yuv420p, 30 fps) and demo/out/cmux-teaser-short.gif
(15 s). Needs Python 3.12 with Pillow, numpy, imageio and imageio-ffmpeg.
"""

from __future__ import annotations

import argparse
import bisect
import ctypes
import json
import os
import queue
import shutil
import subprocess
import sys
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from ctypes import wintypes
from dataclasses import dataclass, field
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

REPO = Path(__file__).resolve().parents[2]
DEMO = REPO / "demo"
OUT_DEFAULT = DEMO / "out"

W, H = 1920, 1080
FPS = 30
XFADE = 1.0  # seconds of crossfade between chapters
ACCENT = (129, 140, 248)  # #818CF8
BG_TOP = (11, 13, 24)
BG_BOTTOM = (28, 31, 58)
GIF_SECONDS = 15
GIF_FPS = 10
GIF_WIDTH = 640

DEMO_WORKSPACE = "cmux demo"
DEMO_WORKSPACE_2 = "cmux demo 2"
SEARCH_QUERY = "redis"


def log(msg: str) -> None:
    print(f"[teaser] {msg}", flush=True)


# ─────────────────────────────────────────────────────────────────────────────
# Fonts and drawing helpers
# ─────────────────────────────────────────────────────────────────────────────

FONT_DIRS = [
    Path(os.environ.get("WINDIR", r"C:\Windows")) / "Fonts",
    Path(os.environ.get("LOCALAPPDATA", "")) / "Microsoft" / "Windows" / "Fonts",
]
_font_cache: dict[tuple[str, int], ImageFont.ImageFont] = {}


def font(kind: str, size: int):
    """Segoe UI (regular / semibold / bold / light) or Cascadia/Consolas (mono); PIL default otherwise."""
    key = (kind, size)
    if key in _font_cache:
        return _font_cache[key]
    names = {
        "regular": ["segoeui.ttf"],
        "semibold": ["seguisb.ttf", "segoeuib.ttf", "segoeui.ttf"],
        "bold": ["segoeuib.ttf", "seguisb.ttf", "segoeui.ttf"],
        "light": ["segoeuil.ttf", "segoeui.ttf"],
        "mono": ["CascadiaMono.ttf", "consola.ttf", "cour.ttf"],
        "symbol": ["seguisym.ttf", "segoeui.ttf"],
    }[kind]
    result = None
    for name in names:
        for d in FONT_DIRS:
            p = d / name
            if p.exists():
                try:
                    result = ImageFont.truetype(str(p), size)
                    break
                except OSError:
                    pass
        if result:
            break
    if result is None:
        try:
            result = ImageFont.load_default(size=size)
        except TypeError:  # very old Pillow
            result = ImageFont.load_default()
    _font_cache[key] = result
    return result


def gradient_background() -> Image.Image:
    t = np.linspace(0.0, 1.0, H, dtype=np.float32)[:, None, None]
    top = np.array(BG_TOP, dtype=np.float32)[None, None, :]
    bottom = np.array(BG_BOTTOM, dtype=np.float32)[None, None, :]
    rows = top * (1 - t) + bottom * t
    arr = np.broadcast_to(rows, (H, W, 3)).copy()
    # A soft accent glow in the upper right.
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    d = np.sqrt(((xx - W * 0.82) / (W * 0.55)) ** 2 + ((yy - H * 0.15) / (H * 0.7)) ** 2)
    glow = np.clip(1.0 - d, 0.0, 1.0)[..., None] ** 2 * 0.22
    arr = arr * (1 - glow) + np.array(ACCENT, dtype=np.float32) * glow
    return Image.fromarray(arr.clip(0, 255).astype(np.uint8), "RGB")


_bg_cache: Image.Image | None = None


def background() -> Image.Image:
    global _bg_cache
    if _bg_cache is None:
        _bg_cache = gradient_background()
    return _bg_cache.copy()


def text_size(draw: ImageDraw.ImageDraw, text: str, f) -> tuple[int, int]:
    box = draw.textbbox((0, 0), text, font=f)
    return box[2] - box[0], box[3] - box[1]


def wrap(draw: ImageDraw.ImageDraw, text: str, f, width: int) -> list[str]:
    lines: list[str] = []
    for para in text.split("\n"):
        words = para.split(" ")
        cur = ""
        for w in words:
            trial = (cur + " " + w).strip()
            if text_size(draw, trial, f)[0] <= width or not cur:
                cur = trial
            else:
                lines.append(cur)
                cur = w
        lines.append(cur)
    return lines


def ease(x: float) -> float:
    x = min(1.0, max(0.0, x))
    return x * x * (3 - 2 * x)


# ─────────────────────────────────────────────────────────────────────────────
# Title cards (1920x1080, dark gradient, accent #818CF8)
# ─────────────────────────────────────────────────────────────────────────────

def card_title(_t: float) -> Image.Image:
    img = background()
    d = ImageDraw.Draw(img)
    big = font("bold", 220)
    tw, _ = text_size(d, "cmux", big)
    d.text(((W - tw) // 2, 230), "cmux", font=big, fill=ACCENT)
    bottom = d.textbbox(((W - tw) // 2, 230), "cmux", font=big)[3]  # real ink bottom (bbox has a top offset)
    d.rectangle(((W - 160) // 2, bottom + 50, (W + 160) // 2, bottom + 56), fill=ACCENT)
    sub = "a terminal multiplexer for AI coding agents"
    f = font("light", 64)
    sw, _ = text_size(d, sub, f)
    d.text(((W - sw) // 2, bottom + 90), sub, font=f, fill=(235, 237, 250))
    small = "for Windows · workspaces, tabs, split panes · built for Claude Code, Codex & friends"
    fs = font("regular", 30)
    ww, _ = text_size(d, small, fs)
    d.text(((W - ww) // 2, bottom + 200), small, font=fs, fill=(160, 166, 200))
    return img


def card_text(title: str, lines: list[str], footer: str | None = None):
    def render(_t: float) -> Image.Image:
        img = background()
        d = ImageDraw.Draw(img)
        ft = font("bold", 84)
        y = 330
        for line in wrap(d, title, ft, W - 360):
            lw, lh = text_size(d, line, ft)
            d.text(((W - lw) // 2, y), line, font=ft, fill=(245, 246, 255))
            y += lh + 26
        d.rectangle(((W - 140) // 2, y + 24, (W + 140) // 2, y + 30), fill=ACCENT)
        y += 80
        fb = font("regular", 40)
        for para in lines:
            for line in wrap(d, para, fb, W - 520):
                lw, lh = text_size(d, line, fb)
                d.text(((W - lw) // 2, y), line, font=fb, fill=(190, 196, 228))
                y += lh + 18
            y += 14
        if footer:
            ff = font("mono", 34)
            lw, _ = text_size(d, footer, ff)
            pad = 26
            box = ((W - lw) // 2 - pad, y + 30, (W + lw) // 2 + pad, y + 30 + 34 + 2 * pad - 6)
            d.rounded_rectangle(box, radius=14, fill=(20, 22, 38), outline=(70, 76, 130), width=2)
            d.text(((W - lw) // 2, y + 30 + pad - 6), footer, font=ff, fill=(200, 205, 255))
        return img
    return render


def card_restore(t: float) -> Image.Image:
    return card_text(
        "Restart-proof: sessions resume",
        [
            "cmux saves your layout as you work. After a restart, a crash or a reboot,",
            "every pane comes back in its folder, and the agent that ran there is ready",
            "to resume at the prompt.",
        ],
        footer="claude --resume 4f1c…   (typed for you, Enter is yours)",
    )(t)


def card_outro(_t: float) -> Image.Image:
    img = background()
    d = ImageDraw.Draw(img)
    big = font("bold", 150)
    tw, th = text_size(d, "cmux", big)
    d.text(((W - tw) // 2, 290), "cmux", font=big, fill=ACCENT)
    url = "github.com/TalRemez/cmux_windows"
    fu = font("semibold", 72)
    uw, _ = text_size(d, url, fu)
    d.text(((W - uw) // 2, 290 + th + 110), url, font=fu, fill=(245, 246, 255))
    fs = font("regular", 34)
    s = "Free and open source · Windows 10/11 · .NET 10"
    sw, _ = text_size(d, s, fs)
    d.text(((W - sw) // 2, 290 + th + 230), s, font=fs, fill=(160, 166, 200))
    return img


def card_placeholder(caption: str):
    """Dry run: stands in for a live chapter (the caption bar is still drawn over it)."""
    def render(t: float) -> Image.Image:
        img = background()
        d = ImageDraw.Draw(img)
        # A mock window with three panes so the zoom/pan and the caption bar are visible.
        x0, y0, x1, y1 = 160, 110, W - 160, H - 190
        d.rounded_rectangle((x0, y0, x1, y1), radius=18, fill=(18, 19, 30), outline=(60, 64, 100), width=2)
        d.rectangle((x0 + 2, y0 + 2, x0 + 260, y1 - 2), fill=(24, 25, 40))
        pw = (x1 - x0 - 262) // 3
        fm = font("mono", 22)
        for i in range(3):
            px = x0 + 262 + i * pw
            d.line((px, y0, px, y1), fill=(60, 64, 100), width=2)
            for k in range(14):
                ln = int(((t * 3 + k * 0.7 + i) % 5) * 40) + 80
                col = [(129, 140, 248), (230, 160, 90), (120, 200, 230), (200, 200, 210)][(k + i) % 4]
                d.rectangle((px + 24, y0 + 40 + k * 44, px + 24 + min(ln, pw - 60), y0 + 58 + k * 44), fill=col)
        label = f"[live footage: {caption}]"
        lw, _ = text_size(d, label, fm)
        d.text(((W - lw) // 2, y0 - 50), label, font=fm, fill=(150, 156, 190))
        return img
    return render


# ── Teams on a phone (illustration, rendered from the question card's JSON layout) ──

def teams_question_card(answer: str | None) -> dict:
    """Same structure TeamsCardBuilder.BuildQuestion sends (Adaptive Card 1.4)."""
    return {
        "type": "AdaptiveCard",
        "version": "1.4",
        "body": [
            {"type": "TextBlock", "text": "Claude Code (api)", "weight": "Bolder", "size": "Medium", "wrap": True},
            {"type": "TextBlock", "text": "Permission needed: run npm install redis?", "wrap": True},
            {"type": "TextBlock", "text": "Reply with one of: 1 · 2", "isSubtle": True, "wrap": True},
            {"type": "TextBlock", "text": "cmux • cmux demo • api • 14:02", "isSubtle": True, "size": "Small", "spacing": "Medium"},
            {"type": "Input.Text", "id": "answer", "placeholder": "Type your answer…", "value": answer or ""},
            {"type": "ActionSet", "actions": [{"type": "Action.Submit", "title": "Send", "data": {"action": "text"}}]},
        ],
    }


def render_adaptive_card(d: ImageDraw.ImageDraw, card: dict, x: int, y: int, width: int) -> int:
    """Tiny Adaptive Card renderer: TextBlock, Input.Text, ActionSet. Returns the bottom y."""
    for el in card["body"]:
        kind = el["type"]
        if kind == "TextBlock":
            size = {"Small": 19, "Medium": 27}.get(el.get("size", ""), 23)
            f = font("bold" if el.get("weight") == "Bolder" else "regular", size)
            color = (110, 110, 120) if el.get("isSubtle") else (36, 36, 40)
            y += 14 if el.get("spacing") == "Medium" else 6
            for line in wrap(d, el["text"], f, width):
                d.text((x, y), line, font=f, fill=color)
                y += int(size * 1.35)
        elif kind == "Input.Text":
            y += 14
            d.rounded_rectangle((x, y, x + width, y + 48), radius=6, fill=(255, 255, 255), outline=(190, 190, 200), width=2)
            value = el.get("value")
            f = font("regular", 22)
            if value:
                d.text((x + 14, y + 10), value, font=f, fill=(30, 30, 35))
                vw, _ = text_size(d, value, f)
                d.line((x + 16 + vw, y + 12, x + 16 + vw, y + 36), fill=(98, 100, 167), width=2)
            else:
                d.text((x + 14, y + 10), el.get("placeholder", ""), font=f, fill=(150, 150, 160))
            y += 48
        elif kind == "ActionSet":
            y += 16
            for action in el["actions"]:
                f = font("semibold", 22)
                d.rounded_rectangle((x, y, x + width, y + 48), radius=6, fill=(98, 100, 167))
                tw, _ = text_size(d, action["title"], f)
                d.text((x + (width - tw) // 2, y + 10), action["title"], font=f, fill=(255, 255, 255))
                y += 48
    return y


_teams_cache: dict[tuple, Image.Image] = {}


def card_teams(t: float) -> Image.Image:
    # Only two things move: the typed answer and the "Sent" line fading in.
    answer = "1" if t > 2.45 else None
    sent = round(ease((t - 3.4) / 0.5), 1) if t > 3.4 else 0.0
    key = (answer, sent)
    if key not in _teams_cache:
        _teams_cache[key] = _render_teams(answer, sent)
    return _teams_cache[key].copy()


def _render_teams(answer: str | None, sent_alpha: float) -> Image.Image:
    img = background()
    d = ImageDraw.Draw(img)
    # Left: the message.
    ft = font("bold", 66)
    y = 300
    for line in ["Answer agents from Teams —", "even from your phone"]:
        d.text((170, y), line, font=ft, fill=(245, 246, 255))
        y += 86
    d.rectangle((172, y + 20, 312, y + 26), fill=ACCENT)
    fb = font("regular", 34)
    y += 70
    for line in [
        "When an agent needs you and you're away,",
        "cmux posts the question to Microsoft Teams.",
        "Your reply is typed into that pane.",
    ]:
        d.text((172, y), line, font=fb, fill=(190, 196, 228))
        y += 50

    # Right: the phone.
    pw, ph = 470, 900
    px, py = W - 220 - pw, (H - ph) // 2
    shadow = Image.new("L", (W, H), 0)
    ImageDraw.Draw(shadow).rounded_rectangle((px + 10, py + 24, px + pw + 10, py + ph + 24), radius=70, fill=150)
    shadow = shadow.filter(ImageFilter.GaussianBlur(28))
    img.paste((0, 0, 0), (0, 0), shadow)
    d = ImageDraw.Draw(img)
    d.rounded_rectangle((px, py, px + pw, py + ph), radius=66, fill=(14, 14, 18), outline=(70, 72, 90), width=3)
    sx0, sy0, sx1, sy1 = px + 18, py + 18, px + pw - 18, py + ph - 18
    d.rounded_rectangle((sx0, sy0, sx1, sy1), radius=52, fill=(243, 242, 247))
    d.rounded_rectangle((px + pw // 2 - 60, py + 30, px + pw // 2 + 60, py + 58), radius=14, fill=(14, 14, 18))
    # Teams-style header.
    d.rectangle((sx0, sy0 + 60, sx1, sy0 + 150), fill=(70, 71, 117))
    d.ellipse((sx0 + 22, sy0 + 78, sx0 + 76, sy0 + 132), fill=(98, 100, 167))
    d.text((sx0 + 36, sy0 + 88), "W", font=font("bold", 28), fill=(255, 255, 255))
    d.text((sx0 + 92, sy0 + 78), "Workflows", font=font("semibold", 28), fill=(255, 255, 255))
    d.text((sx0 + 92, sy0 + 112), "cmux", font=font("regular", 20), fill=(210, 210, 235))
    # The card bubble.
    cx0, cy0, cx1 = sx0 + 22, sy0 + 190, sx1 - 22
    card = teams_question_card(answer)
    tmp = ImageDraw.Draw(Image.new("RGB", (10, 10)))
    bottom = render_adaptive_card(tmp, card, cx0 + 22, cy0 + 16, cx1 - cx0 - 44)
    d.rounded_rectangle((cx0, cy0, cx1, bottom + 24), radius=14, fill=(255, 255, 255), outline=(225, 225, 235), width=2)
    d.rectangle((cx0, cy0, cx0 + 6, bottom + 24), fill=(98, 100, 167))
    render_adaptive_card(d, card, cx0 + 22, cy0 + 16, cx1 - cx0 - 44)
    if sent_alpha > 0:
        a = sent_alpha
        sent = "✓ Sent to cmux"
        f = font("symbol", 24)
        col = tuple(int(243 * (1 - a) + c * a) for c in (35, 125, 60))
        d.text((cx0 + 8, bottom + 44), sent, font=f, fill=col)
    # "illustration" label.
    fi = font("regular", 20)
    d.text((px + pw - 120, py + ph + 14), "illustration", font=fi, fill=(130, 136, 170))
    return img


CARDS = {
    "title": card_title,
    "teams": card_teams,
    "restore": card_restore,
    "outro": card_outro,
}


# ─────────────────────────────────────────────────────────────────────────────
# Timeline model
# ─────────────────────────────────────────────────────────────────────────────

@dataclass
class Segment:
    kind: str                       # "card" | "live" | "placeholder"
    caption: str | None = None      # lower-third caption (live / placeholder chapters)
    card: str | None = None         # key in CARDS for "card"
    duration: float = 4.0           # output seconds (cards / placeholders)
    start: float = 0.0              # recording clock (live)
    end: float = 0.0
    max_duration: float = 0.0       # live: play faster when the recorded span is longer
    kb: list[list[float]] = field(default_factory=lambda: [[0, 0, 1, 1], [0, 0, 1, 1]])  # Ken Burns crop start/end (x, y, w, h)

    def out_duration(self) -> float:
        if self.kind == "live":
            span = max(0.5, self.end - self.start)
            return min(span, self.max_duration) if self.max_duration > 0 else span
        return self.duration


CHAPTERS = [
    ("card", "cmux — a terminal multiplexer for AI coding agents", "title", 4.5),
    ("live", "Run many agents side by side", None, 8.0),
    ("live", "Agent output, highlighted", None, 8.0),
    ("live", "Know who needs you", None, 7.0),
    ("live", "Agent dashboard", None, 9.0),
    ("card", "Answer agents from Teams — even from your phone", "teams", 6.0),
    ("live", "Command blocks", None, 13.0),
    ("live", "Search every pane", None, 7.0),
    ("card", "Restart-proof: sessions resume", "restore", 5.0),
    ("card", "github.com/TalRemez/cmux_windows", "outro", 4.5),
]


def dry_run_segments() -> list[Segment]:
    segs = []
    for kind, caption, card, dur in CHAPTERS:
        if kind == "card":
            segs.append(Segment("card", card=card, duration=dur))
        else:
            segs.append(Segment("placeholder", caption=caption, duration=dur,
                                kb=[[0, 0, 1, 1], [0.06, 0.05, 0.88, 0.88]]))
    return segs


# ─────────────────────────────────────────────────────────────────────────────
# Composition
# ─────────────────────────────────────────────────────────────────────────────

_POOL = ThreadPoolExecutor(max_workers=max(2, min(8, (os.cpu_count() or 4) - 2)))


class FrameSource:
    """Captured frames (JPEGs + timestamps) of a recording."""

    def __init__(self, frames_dir: Path):
        self.dir = frames_dir
        self.times: list[float] = []
        self.files: list[str] = []
        index = frames_dir / "frames.jsonl"
        if index.exists():
            for line in index.read_text(encoding="utf-8").splitlines():
                if line.strip():
                    rec = json.loads(line)
                    self.times.append(rec["t"])
                    self.files.append(rec["file"])
        self._cache: dict[str, Image.Image] = {}
        self._lock = threading.Lock()

    def at(self, t: float) -> Image.Image | None:
        """The last frame captured at or before `t` (thread-safe; a few decoded frames are cached)."""
        if not self.times:
            return None
        i = max(0, bisect.bisect_right(self.times, t) - 1)
        name = self.files[i]
        with self._lock:
            if name in self._cache:
                return self._cache[name]
        img = Image.open(self.dir / "frames" / name).convert("RGB")
        img.load()
        with self._lock:
            if len(self._cache) > 24:
                self._cache.pop(next(iter(self._cache)))
            self._cache[name] = img
        return img


def fit_to_canvas(img: Image.Image) -> Image.Image:
    if img.size == (W, H):
        return img
    scale = min(W / img.width, H / img.height)
    nw, nh = max(1, int(img.width * scale)), max(1, int(img.height * scale))
    canvas = background()
    canvas.paste(img.resize((nw, nh), Image.LANCZOS), ((W - nw) // 2, (H - nh) // 2))
    return canvas


def ken_burns(img: Image.Image, kb: list[list[float]], p: float) -> Image.Image:
    a, b = kb
    e = ease(p)
    x, y, w, h = (a[i] + (b[i] - a[i]) * e for i in range(4))
    if abs(w - 1) < 1e-3 and abs(h - 1) < 1e-3 and abs(x) < 1e-3 and abs(y) < 1e-3:
        return img
    box = (x * W, y * H, (x + w) * W, (y + h) * H)
    # Bilinear: the zoom is light, and bicubic doubles the compose time at 1080p.
    return img.resize((W, H), Image.BILINEAR, box=box)


class CaptionBar:
    """Lower third: semi-transparent dark band, accent tick, white text."""

    def __init__(self, text: str):
        band_h = 132
        self.y0 = H - band_h - 70
        layer = Image.new("RGBA", (W, band_h), (0, 0, 0, 0))
        d = ImageDraw.Draw(layer)
        f = font("semibold", 50)
        tw, th = text_size(d, text, f)
        bw = min(W - 120, tw + 140)
        d.rounded_rectangle((60, 0, 60 + bw, band_h), radius=18, fill=(8, 9, 18, 175))
        d.rounded_rectangle((60, 0, 72, band_h), radius=6, fill=ACCENT + (255,))
        d.text((110, (band_h - th) // 2 - 10), text, font=f, fill=(255, 255, 255, 255))
        arr = np.asarray(layer).astype(np.float32)
        self.rgb = arr[..., :3]
        self.alpha = arr[..., 3:4] / 255.0

    def apply(self, frame: np.ndarray, opacity: float = 1.0) -> np.ndarray:
        region = frame[self.y0:self.y0 + self.rgb.shape[0]].astype(np.float32)
        a = self.alpha * opacity
        frame[self.y0:self.y0 + self.rgb.shape[0]] = (region * (1 - a) + self.rgb * a).astype(np.uint8)
        return frame


def segment_frames(seg: Segment, source: FrameSource | None):
    """Yields the segment's frames as HxWx3 uint8 arrays at FPS."""
    n = max(1, int(round(seg.out_duration() * FPS)))
    bar = CaptionBar(seg.caption) if seg.caption else None
    render = None
    static: np.ndarray | None = None
    if seg.kind == "card":
        render = CARDS[seg.card]
        if seg.card in ("title", "restore", "outro"):
            static = np.asarray(render(0.0), dtype=np.uint8)
    elif seg.kind == "placeholder":
        render = card_placeholder(seg.caption or "")

    def one(i: int) -> np.ndarray:
        t = i / FPS
        p = i / max(1, n - 1)
        if static is not None:
            frame = static.copy()
        elif seg.kind == "live":
            src_t = seg.start + (seg.end - seg.start) * p
            raw = source.at(src_t) if source else None
            img = fit_to_canvas(raw) if raw is not None else background()
            frame = np.asarray(ken_burns(img, seg.kb, p), dtype=np.uint8).copy()
        else:
            img = render(t)
            if seg.kind == "placeholder":
                img = ken_burns(img, seg.kb, p)
            frame = np.asarray(img, dtype=np.uint8).copy()
        if bar:
            frame = bar.apply(frame, ease(min(1.0, t / 0.35)))
        return frame

    # PIL resizes and numpy release the GIL: render a chunk of frames in parallel, keep the order.
    chunk = 24
    for base in range(0, n, chunk):
        yield from _POOL.map(one, range(base, min(n, base + chunk)))


def compose(segments: list[Segment], source: FrameSource | None, out_dir: Path) -> tuple[Path, Path]:
    import imageio.v2 as imageio

    out_dir.mkdir(parents=True, exist_ok=True)
    mp4 = out_dir / "cmux-teaser.mp4"
    gif = out_dir / "cmux-teaser-short.gif"
    xf = int(XFADE * FPS)

    # Output start time of each segment (crossfades overlap neighbours).
    starts, t = [], 0.0
    for i, seg in enumerate(segments):
        starts.append(t)
        t += seg.out_duration() - (XFADE if i < len(segments) - 1 else 0)
    total = t
    gif_start = starts[1] if len(segments) > 1 else 0.0
    gif_frames: list[Image.Image] = []
    gif_every = FPS / GIF_FPS
    next_gif = 0.0

    log(f"composing {len(segments)} chapters, {total:.1f} s -> {mp4}")
    writer = imageio.get_writer(
        str(mp4), fps=FPS, codec="libx264", pixelformat="yuv420p", quality=None,
        macro_block_size=8, ffmpeg_params=["-crf", "20", "-preset", "medium", "-movflags", "+faststart"],
    )
    written = 0
    fade_frames = int(0.6 * FPS)

    def emit(frame: np.ndarray) -> None:
        nonlocal written, next_gif
        # Fade in from black at the start, out to black at the end.
        total_frames = int(round(total * FPS))
        k = 1.0
        if written < fade_frames:
            k = written / fade_frames
        elif written > total_frames - fade_frames:
            k = max(0.0, (total_frames - written) / fade_frames)
        if k < 1.0:
            frame = (frame.astype(np.float32) * k).astype(np.uint8)
        writer.append_data(frame)
        ot = written / FPS
        if gif_start <= ot < gif_start + GIF_SECONDS and written >= next_gif:
            g = Image.fromarray(frame).resize((GIF_WIDTH, GIF_WIDTH * H // W), Image.LANCZOS)
            gif_frames.append(g)
            next_gif = written + gif_every
        written += 1

    try:
        tail: list[np.ndarray] = []
        for si, seg in enumerate(segments):
            frames = segment_frames(seg, source)
            n = max(1, int(round(seg.out_duration() * FPS)))
            idx = 0
            # Crossfade the previous segment's tail with this segment's head.
            for prev in tail:
                cur = next(frames)
                idx += 1
                a = ease(idx / (len(tail) + 1))
                emit((prev.astype(np.float32) * (1 - a) + cur.astype(np.float32) * a).astype(np.uint8))
            tail = []
            keep = xf if si < len(segments) - 1 else 0
            for frame in frames:
                idx += 1
                if idx > n - keep:
                    tail.append(frame)
                else:
                    emit(frame)
            log(f"  chapter {si + 1}/{len(segments)} done ({seg.caption or seg.card})")
        for frame in tail:
            emit(frame)
    finally:
        writer.close()

    if gif_frames:
        pal = [g.convert("P", palette=Image.ADAPTIVE, colors=128) for g in gif_frames]
        pal[0].save(gif, save_all=True, append_images=pal[1:], duration=int(1000 / GIF_FPS), loop=0, optimize=False)
    return mp4, gif


def verify(mp4: Path, gif: Path) -> None:
    import imageio.v2 as imageio

    reader = imageio.get_reader(str(mp4))
    try:
        meta = reader.get_meta_data()
        frames = reader.count_frames()
    finally:
        reader.close()
    size = meta.get("size")
    fps = meta.get("fps")
    log(f"{mp4.name}: {size[0]}x{size[1]}, {frames} frames @ {fps} fps = {frames / fps:.1f} s, "
        f"{mp4.stat().st_size / 1e6:.1f} MB")
    if gif.exists():
        with Image.open(gif) as g:
            log(f"{gif.name}: {g.size[0]}x{g.size[1]}, {getattr(g, 'n_frames', 1)} frames, {gif.stat().st_size / 1e6:.1f} MB")


# ─────────────────────────────────────────────────────────────────────────────
# Windows: find, resize and capture the cmux window (PrintWindow)
# ─────────────────────────────────────────────────────────────────────────────

if sys.platform == "win32":
    user32 = ctypes.WinDLL("user32", use_last_error=True)
    gdi32 = ctypes.WinDLL("gdi32", use_last_error=True)
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    dwmapi = ctypes.WinDLL("dwmapi")

    HWND, HDC, HBITMAP, HGDIOBJ = wintypes.HWND, wintypes.HDC, wintypes.HBITMAP, wintypes.HGDIOBJ
    user32.GetWindowDC.restype = HDC
    user32.GetWindowDC.argtypes = [HWND]
    user32.ReleaseDC.argtypes = [HWND, HDC]
    user32.PrintWindow.argtypes = [HWND, HDC, wintypes.UINT]
    user32.GetWindowRect.argtypes = [HWND, ctypes.POINTER(wintypes.RECT)]
    user32.IsWindowVisible.argtypes = [HWND]
    user32.GetWindow.restype = HWND
    user32.GetWindow.argtypes = [HWND, wintypes.UINT]
    user32.GetWindowThreadProcessId.argtypes = [HWND, ctypes.POINTER(wintypes.DWORD)]
    user32.GetWindowTextLengthW.argtypes = [HWND]
    user32.SetWindowPos.argtypes = [HWND, HWND, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, wintypes.UINT]
    user32.ShowWindow.argtypes = [HWND, ctypes.c_int]
    gdi32.CreateCompatibleDC.restype = HDC
    gdi32.CreateCompatibleDC.argtypes = [HDC]
    gdi32.CreateCompatibleBitmap.restype = HBITMAP
    gdi32.CreateCompatibleBitmap.argtypes = [HDC, ctypes.c_int, ctypes.c_int]
    gdi32.SelectObject.restype = HGDIOBJ
    gdi32.SelectObject.argtypes = [HDC, HGDIOBJ]
    gdi32.DeleteObject.argtypes = [HGDIOBJ]
    gdi32.DeleteDC.argtypes = [HDC]
    gdi32.GetDIBits.argtypes = [HDC, HBITMAP, wintypes.UINT, wintypes.UINT, ctypes.c_void_p, ctypes.c_void_p, wintypes.UINT]
    kernel32.OpenProcess.restype = wintypes.HANDLE
    kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    kernel32.QueryFullProcessImageNameW.argtypes = [wintypes.HANDLE, wintypes.DWORD, wintypes.LPWSTR, ctypes.POINTER(wintypes.DWORD)]
    kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
    dwmapi.DwmGetWindowAttribute.argtypes = [HWND, wintypes.DWORD, ctypes.c_void_p, wintypes.DWORD]

    class BITMAPINFOHEADER(ctypes.Structure):
        _fields_ = [("biSize", wintypes.DWORD), ("biWidth", wintypes.LONG), ("biHeight", wintypes.LONG),
                    ("biPlanes", wintypes.WORD), ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                    ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", wintypes.LONG), ("biYPelsPerMeter", wintypes.LONG),
                    ("biClrUsed", wintypes.DWORD), ("biClrImportant", wintypes.DWORD)]

    class WINDOWPLACEMENT(ctypes.Structure):
        _fields_ = [("length", wintypes.UINT), ("flags", wintypes.UINT), ("showCmd", wintypes.UINT),
                    ("ptMinPosition", wintypes.POINT), ("ptMaxPosition", wintypes.POINT),
                    ("rcNormalPosition", wintypes.RECT)]

    user32.GetWindowPlacement.argtypes = [HWND, ctypes.POINTER(WINDOWPLACEMENT)]
    user32.SetWindowPlacement.argtypes = [HWND, ctypes.POINTER(WINDOWPLACEMENT)]


def process_name(pid: int) -> str:
    h = kernel32.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
    if not h:
        return ""
    try:
        buf = ctypes.create_unicode_buffer(1024)
        size = wintypes.DWORD(len(buf))
        if kernel32.QueryFullProcessImageNameW(h, 0, buf, ctypes.byref(size)):
            return Path(buf.value).name.lower()
        return ""
    finally:
        kernel32.CloseHandle(h)


def find_cmux_window() -> int | None:
    """The largest visible top-level window of a cmuxw.exe process."""
    found: list[tuple[int, int]] = []
    names: dict[int, str] = {}

    @ctypes.WINFUNCTYPE(wintypes.BOOL, HWND, wintypes.LPARAM)
    def callback(hwnd, _lparam):
        if not user32.IsWindowVisible(hwnd) or user32.GetWindow(hwnd, 4):  # GW_OWNER
            return True
        pid = wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        if pid.value not in names:
            names[pid.value] = process_name(pid.value)
        if names[pid.value] == "cmuxw.exe" and user32.GetWindowTextLengthW(hwnd) > 0:
            r = wintypes.RECT()
            user32.GetWindowRect(hwnd, ctypes.byref(r))
            found.append(((r.right - r.left) * (r.bottom - r.top), hwnd))
        return True

    user32.EnumWindows(callback, 0)
    return max(found)[1] if found else None


def window_rect(hwnd) -> tuple[int, int, int, int]:
    r = wintypes.RECT()
    user32.GetWindowRect(hwnd, ctypes.byref(r))
    return r.left, r.top, r.right, r.bottom


def visible_rect(hwnd) -> tuple[int, int, int, int]:
    """The window without the invisible resize borders (DWMWA_EXTENDED_FRAME_BOUNDS)."""
    r = wintypes.RECT()
    if dwmapi.DwmGetWindowAttribute(hwnd, 9, ctypes.byref(r), ctypes.sizeof(r)) == 0:
        return r.left, r.top, r.right, r.bottom
    return window_rect(hwnd)


def grab(hwnd) -> Image.Image | None:
    left, top, right, bottom = window_rect(hwnd)
    w, h = right - left, bottom - top
    if w <= 0 or h <= 0:
        return None
    hdc = user32.GetWindowDC(hwnd)
    mdc = gdi32.CreateCompatibleDC(hdc)
    bmp = gdi32.CreateCompatibleBitmap(hdc, w, h)
    old = gdi32.SelectObject(mdc, bmp)
    try:
        user32.PrintWindow(hwnd, mdc, 2)  # PW_RENDERFULLCONTENT
        bmi = BITMAPINFOHEADER()
        bmi.biSize = ctypes.sizeof(BITMAPINFOHEADER)
        bmi.biWidth, bmi.biHeight, bmi.biPlanes, bmi.biBitCount = w, -h, 1, 32
        buf = ctypes.create_string_buffer(w * h * 4)
        gdi32.GetDIBits(mdc, bmp, 0, h, buf, ctypes.byref(bmi), 0)
        img = Image.frombuffer("RGB", (w, h), buf, "raw", "BGRX", 0, 1).copy()
    finally:
        gdi32.SelectObject(mdc, old)
        gdi32.DeleteObject(bmp)
        gdi32.DeleteDC(mdc)
        user32.ReleaseDC(hwnd, hdc)
    vl, vt, vr, vb = visible_rect(hwnd)
    crop = (max(0, vl - left), max(0, vt - top), min(w, vr - left), min(h, vb - top))
    if crop != (0, 0, w, h) and crop[2] > crop[0] and crop[3] > crop[1]:
        img = img.crop(crop)
    return img


class WindowSizer:
    """Resizes the window so its visible part is 1920x1080, and puts it back afterwards."""

    def __init__(self, hwnd):
        self.hwnd = hwnd
        self.saved = WINDOWPLACEMENT()
        self.saved.length = ctypes.sizeof(WINDOWPLACEMENT)
        user32.GetWindowPlacement(hwnd, ctypes.byref(self.saved))

    def apply(self) -> None:
        if self.saved.showCmd == 3:  # maximized
            user32.ShowWindow(self.hwnd, 9)  # SW_RESTORE
            time.sleep(0.4)
        left, top, _, _ = window_rect(self.hwnd)
        flags = 0x0004 | 0x0010  # SWP_NOZORDER | SWP_NOACTIVATE
        user32.SetWindowPos(self.hwnd, None, left, top, W, H, flags)
        time.sleep(0.3)
        vl, vt, vr, vb = visible_rect(self.hwnd)
        dw, dh = W - (vr - vl), H - (vb - vt)
        if dw or dh:
            user32.SetWindowPos(self.hwnd, None, left, top, W + dw, H + dh, flags)
        time.sleep(0.6)
        vl, vt, vr, vb = visible_rect(self.hwnd)
        log(f"window resized to {vr - vl}x{vb - vt}")

    def restore(self) -> None:
        user32.SetWindowPlacement(self.hwnd, ctypes.byref(self.saved))


class Capturer(threading.Thread):
    """Grabs the window at `fps` into frames_dir/frames/*.jpg (+ frames.jsonl with timestamps)."""

    def __init__(self, hwnd, frames_dir: Path, fps: float):
        super().__init__(daemon=True)
        self.hwnd, self.dir, self.interval = hwnd, frames_dir, 1.0 / fps
        (frames_dir / "frames").mkdir(parents=True, exist_ok=True)
        self.t0 = time.perf_counter()
        self.stop_flag = threading.Event()
        self.q: queue.Queue = queue.Queue(maxsize=64)
        self.count = 0
        self.writer = threading.Thread(target=self._write, daemon=True)

    def now(self) -> float:
        return time.perf_counter() - self.t0

    def run(self) -> None:
        self.writer.start()
        next_t = 0.0
        while not self.stop_flag.is_set():
            t = self.now()
            if t < next_t:
                time.sleep(min(0.01, next_t - t))
                continue
            next_t = t + self.interval
            img = grab(self.hwnd)
            if img is not None:
                self.q.put((t, img))
        self.q.put(None)

    def _write(self) -> None:
        with open(self.dir / "frames.jsonl", "a", encoding="utf-8") as index:
            while True:
                item = self.q.get()
                if item is None:
                    break
                t, img = item
                name = f"{self.count:06d}.jpg"
                img.save(self.dir / "frames" / name, quality=92)
                index.write(json.dumps({"t": round(t, 3), "file": name}) + "\n")
                index.flush()
                self.count += 1

    def stop(self) -> None:
        self.stop_flag.set()
        self.join(timeout=5)
        self.writer.join(timeout=30)


# ─────────────────────────────────────────────────────────────────────────────
# cmux CLI
# ─────────────────────────────────────────────────────────────────────────────

class Cmux:
    def __init__(self, exe: str):
        self.exe = exe

    def run(self, *args: str, check: bool = True, timeout: float = 15) -> dict:
        p = subprocess.run([self.exe, *args], capture_output=True, text=True, encoding="utf-8",
                           errors="replace", timeout=timeout,
                           creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        out = (p.stdout or "").strip()
        try:
            data = json.loads(out) if out else {}
        except json.JSONDecodeError:
            data = {"raw": out}
        if check and (p.returncode != 0 or (isinstance(data, dict) and (data.get("error") or data.get("ok") is False))):
            raise RuntimeError(f"cmux {' '.join(args)} failed ({p.returncode}): {out or p.stderr.strip()}")
        return data if isinstance(data, dict) else {"value": data}


def find_cmux_exe(explicit: str | None) -> str | None:
    if explicit:
        return explicit if Path(explicit).exists() else None
    on_path = shutil.which("cmux.exe") or shutil.which("cmux")
    if on_path:
        return on_path
    installed = Path(os.environ.get("LOCALAPPDATA", "")) / "Programs" / "cmux" / "cmux.exe"
    return str(installed) if installed.exists() else None


def install_presets(agent_speed: float) -> list[Path]:
    """Copies demo/layouts/*.json into %LOCALAPPDATA%\\cmux\\layouts with {repo} substituted."""
    target = Path(os.environ["LOCALAPPDATA"]) / "cmux" / "layouts"
    target.mkdir(parents=True, exist_ok=True)
    written = []

    def subst(value):
        if isinstance(value, str):
            value = value.replace("{repo}", str(REPO))
            if agent_speed != 1.0 and "fake-agent.ps1" in value and "-Speed" not in value:
                value += f" -Speed {agent_speed:g}"
            return value
        if isinstance(value, list):
            return [subst(v) for v in value]
        if isinstance(value, dict):
            return {k: subst(v) for k, v in value.items()}
        return value

    for src in sorted((DEMO / "layouts").glob("*.json")):
        data = subst(json.loads(src.read_text(encoding="utf-8")))
        dst = target / src.name
        dst.write_text(json.dumps(data, indent=2), encoding="utf-8")
        written.append(dst)
    return written


class Answerer(threading.Thread):
    """Answers the fake agents' permission questions (`cmux send`) once they have waited a while."""

    def __init__(self, cmux: Cmux, wait: float):
        super().__init__(daemon=True)
        self.cmux, self.wait = cmux, wait
        self.workspaces: list[str] = []
        self.first_seen: dict[str, float] = {}
        self.answered_at: dict[str, float] = {}
        self.stop_flag = threading.Event()
        self.lock = threading.Lock()
        self.answers = 0

    def watch(self, workspace_id: str) -> None:
        with self.lock:
            self.workspaces.append(workspace_id)

    def run(self) -> None:
        while not self.stop_flag.wait(0.7):
            with self.lock:
                workspaces = list(self.workspaces)
            for ws in workspaces:
                try:
                    panes = self.cmux.run("pane", "list", "--workspace-id", ws, check=False).get("panes") or []
                except Exception:
                    continue
                now = time.monotonic()
                for pane in panes:
                    pid = pane.get("id")
                    if pane.get("activity") != "NeedsInput":
                        self.first_seen.pop(pid, None)
                        continue
                    seen = self.first_seen.setdefault(pid, now)
                    if now - seen >= self.wait and now - self.answered_at.get(pid, -99) > 6:
                        try:
                            self.cmux.run("send", "--pane", pid, "--text", "1", "--enter", check=False)
                            self.answered_at[pid] = now
                            self.answers += 1
                            log(f"answered {pane.get('name') or pid}")
                        except Exception as ex:  # keep recording
                            log(f"answer failed: {ex}")

    def stop(self) -> None:
        self.stop_flag.set()
        self.join(timeout=5)


def wait_for_state(cmux: Cmux, workspace_id: str, state: str, timeout: float) -> str | None:
    """Pane id of the first pane in `state` (e.g. NeedsInput), or None after the timeout."""
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            for pane in cmux.run("pane", "list", "--workspace-id", workspace_id, check=False).get("panes") or []:
                if pane.get("activity") == state:
                    return pane.get("id")
        except Exception:
            pass
        time.sleep(0.4)
    return None


def record(args, frames_dir: Path) -> list[Segment]:
    if sys.platform != "win32":
        sys.exit("Recording needs Windows (the cmux window is captured with PrintWindow).")
    user32.SetProcessDPIAware()
    hwnd = find_cmux_window()
    if not hwnd:
        sys.exit("cmux isn't running: no visible cmuxw.exe window found. Start cmux (the installed build) and run this again.")
    exe = find_cmux_exe(args.cmux)
    if not exe:
        sys.exit("cmux.exe not found on PATH or in %LOCALAPPDATA%\\Programs\\cmux. Install the build or pass --cmux <path>.")
    cmux = Cmux(exe)
    try:
        status = cmux.run("status")
    except Exception as ex:
        sys.exit(f"cmux.exe can't reach the app: {ex}")
    log(f"cmux {status.get('version', '?')} found; window 0x{int(hwnd):x}; cli {exe}")

    for p in install_presets(args.agent_speed):
        log(f"preset installed: {p}")

    frames_dir.mkdir(parents=True, exist_ok=True)
    sizer = WindowSizer(hwnd) if not args.no_resize else None
    if sizer:
        sizer.apply()

    cap = Capturer(hwnd, frames_dir, args.capture_fps)
    answerer = Answerer(cmux, args.answer_after)
    segs: list[Segment] = []

    def live(caption: str, start: float, end: float, max_d: float, kb=None) -> Segment:
        s = Segment("live", caption=caption, start=start, end=end, max_duration=max_d,
                    kb=kb or [[0, 0, 1, 1], [0.02, 0.02, 0.96, 0.96]])
        log(f"chapter '{caption}': {start:.1f}-{end:.1f} s")
        return s

    def hold(seconds: float) -> None:
        time.sleep(seconds)

    cap.start()
    answerer.start()
    try:
        hold(1.0)
        # 2. Run many agents side by side.
        ws = cmux.run("workspace", "create", "--name", DEMO_WORKSPACE, "--preset", DEMO_WORKSPACE)
        ws_id, pane_ids = ws["id"], ws.get("paneIds") or []
        answerer.watch(ws_id)
        t_created = cap.now()
        hold(9.0)
        segs.append(live("Run many agents side by side", t_created + 0.5, cap.now(), 8.0,
                         kb=[[0, 0, 1, 1], [0.03, 0.03, 0.94, 0.94]]))

        # 3. Agent output, highlighted: zoom the api pane (the app's own Zoom Pane).
        t0 = cap.now()
        if pane_ids:
            cmux.run("focus", "--pane", pane_ids[0], check=False)
            cmux.run("palette", "run", "Zoom Pane", check=False)
        hold(8.5)
        segs.append(live("Agent output, highlighted", t0 + 0.3, cap.now(), 8.0,
                         kb=[[0, 0, 1, 1], [0.0, 0.06, 0.82, 0.82]]))
        if pane_ids:
            cmux.run("palette", "run", "Zoom Pane", check=False)

        # 4. Know who needs you: the first permission question (answered by the Answerer later).
        needs = wait_for_state(cmux, ws_id, "NeedsInput", timeout=40)
        t0 = cap.now()
        if not needs:
            log("no pane turned 'needs you' in time (is `cmux state` reaching the app?); recording anyway")
        hold(min(6.5, max(2.5, args.answer_after - 0.5)))
        segs.append(live("Know who needs you", t0 - 0.5, cap.now(), 7.0))

        # 5. Agent dashboard.
        hold(1.0)
        cmux.run("palette", "run", "Agent dashboard")
        t0 = cap.now()
        hold(10.0)
        segs.append(live("Agent dashboard", t0, cap.now(), 9.0,
                         kb=[[0, 0, 1, 1], [0.18, 0.0, 0.82, 0.82]]))
        cmux.run("palette", "run", "Agent dashboard", check=False)
        segs.append(Segment("card", card="teams", duration=6.0))

        # 7. Command blocks: a real PowerShell prompt with OSC 133 marks.
        ws2 = cmux.run("workspace", "create", "--name", DEMO_WORKSPACE_2, "--preset", DEMO_WORKSPACE_2)
        answerer.watch(ws2["id"])
        shell_pane = (ws2.get("paneIds") or [None])[0]
        hold(6.5)  # profile + the demo prompt + Clear-Host
        t0 = cap.now()
        if shell_pane:
            cmux.run("focus", "--pane", shell_pane, check=False)
            commands = [c for c in (DEMO / "shell" / "commands.txt").read_text(encoding="utf-8").splitlines()
                        if c.strip() and not c.startswith("#")]
            for command in commands:
                cmux.run("send", "--pane", shell_pane, "--text", command, "--enter", check=False)
                hold(3.0)
        hold(1.5)
        segs.append(live("Command blocks", t0 - 0.5, cap.now(), 13.0,
                         kb=[[0, 0, 1, 1], [0.08, 0.06, 0.62, 0.62]]))

        # 8. Search every pane.
        cmux.run("search-all", SEARCH_QUERY)
        t0 = cap.now()
        hold(7.5)
        segs.append(live("Search every pane", t0, cap.now(), 7.0,
                         kb=[[0, 0, 1, 1], [0.1, 0.0, 0.8, 0.8]]))
        cmux.run("palette", "run", "Search all panes", check=False)
        cmux.run("focus", "--workspace", ws_id, check=False)  # back to the agents
        hold(1.0)
    finally:
        answerer.stop()
        cap.stop()
        if sizer:
            sizer.restore()
        log(f"captured {cap.count} frames into {frames_dir}; answered {answerer.answers} question(s)")

    segments = [Segment("card", card="title", duration=4.5)] + segs + [
        Segment("card", card="restore", duration=5.0),
        Segment("card", card="outro", duration=4.5),
    ]
    save_timeline(frames_dir, segments)
    return segments


def save_timeline(frames_dir: Path, segments: list[Segment]) -> None:
    data = {"version": 1, "segments": [s.__dict__ for s in segments]}
    (frames_dir / "timeline.json").write_text(json.dumps(data, indent=2), encoding="utf-8")


def load_timeline(frames_dir: Path) -> list[Segment]:
    path = frames_dir / "timeline.json"
    if not path.exists():
        sys.exit(f"{path} not found: --frames-dir must be a folder written by an earlier recording.")
    data = json.loads(path.read_text(encoding="utf-8"))
    return [Segment(**s) for s in data["segments"]]


# ─────────────────────────────────────────────────────────────────────────────

def main() -> None:
    ap = argparse.ArgumentParser(description="Record and compose the cmux teaser video.")
    ap.add_argument("--dry-run", action="store_true", help="compose from title cards and placeholders only (no app needed)")
    ap.add_argument("--frames-dir", type=Path, help="re-compose from a recording's saved frames (no recording)")
    ap.add_argument("--out", type=Path, default=OUT_DEFAULT, help="output folder (default demo/out)")
    ap.add_argument("--cmux", help="path to cmux.exe (default: PATH, then %%LOCALAPPDATA%%\\Programs\\cmux)")
    ap.add_argument("--no-resize", action="store_true", help="capture the window at its current size")
    ap.add_argument("--capture-fps", type=float, default=8.0, help="window grabs per second (default 8)")
    ap.add_argument("--answer-after", type=float, default=7.0, help="seconds a question waits before the recorder answers it")
    ap.add_argument("--agent-speed", type=float, default=1.0, help="-Speed for the fake agents in the installed presets")
    args = ap.parse_args()

    if args.dry_run:
        segments, source = dry_run_segments(), None
    elif args.frames_dir:
        segments, source = load_timeline(args.frames_dir), FrameSource(args.frames_dir)
    else:
        frames_dir = args.out / time.strftime("frames-%Y%m%d-%H%M%S")
        segments = record(args, frames_dir)
        source = FrameSource(frames_dir)
        log(f"re-compose later with: python demo/record/record-teaser.py --frames-dir \"{frames_dir}\"")

    mp4, gif = compose(segments, source, args.out)
    verify(mp4, gif)


if __name__ == "__main__":
    main()
