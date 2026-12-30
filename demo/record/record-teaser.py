"""Record and compose a real-footage teaser video of Shepherd Term.

    python demo/record/record-teaser.py                 # record (separate demo instance), then compose
    python demo/record/record-teaser.py --dry-run       # title cards only (no app needed)
    python demo/record/record-teaser.py --frames-dir demo/out/frames-20261230-140000   # re-compose

Recording never touches your own Shepherd Term. It launches a separate, isolated instance from a build
(`ShepherdTerm --instance demo --home %TEMP%\\sterm-demo-home` plus its own `sterm-daemon --instance demo`):
other pipes (`sterm-demo`, `sterm-daemon-demo`), a fresh settings folder (Teams off, Agent Chat
closed, demo font size), and only the demo workspaces. The demo scripts and neutral project
folders are copied to C:\\Users\\Public\\sterm-demo (no user name in any path), every pane runs a
profile-less PowerShell with a generic prompt (`PS ~/shop-api> `), and the generated files are
checked for your user name and profile path before anything starts (pane texts again while
recording). The window is found by the PID the recorder started, resized to 1920x1080 and
captured with PrintWindow at ~8 fps; chapters start on state (pane text, agent states, finished
command blocks), not fixed delays. At the end only the processes the recorder started (by PID,
with their children) are stopped. It drives the app only through sterm.exe (pointed at the demo
instance; read-only state polls go straight to the demo pipe in the CLI's wire format) and never
sends keystrokes or input to any window.

Output: demo/out/sterm-teaser.mp4 (H.264, yuv420p, 30 fps) and demo/out/sterm-teaser-short.gif
(15 s). Needs Python 3.12 with Pillow, numpy, imageio and imageio-ffmpeg.
"""

from __future__ import annotations

import argparse
import bisect
import ctypes
import getpass
import json
import math
import os
import queue
import re
import shutil
import subprocess
import sys
import tempfile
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

DEMO_WORKSPACE = "Shepherd Term demo"
DEMO_WORKSPACE_2 = "Shepherd Term demo 2"
SEARCH_QUERY = "redis"

# Product names in one place (the project may be renamed): executables, build projects, the
# install folder, pipe prefixes and environment variables.
APP_EXE, CLI_EXE, DAEMON_EXE = "ShepherdTerm.exe", "sterm.exe", "sterm-daemon.exe"
BUILD_PROJECTS = {"app": ("ShepherdTerm", APP_EXE), "cli": ("ShepherdTerm.Cli", CLI_EXE), "daemon": ("ShepherdTerm.Daemon", DAEMON_EXE)}
CORE_DLL = "ShepherdTerm.Core.dll"
SOLUTION = "ShepherdTerm.sln"
INSTALL_DIR = "ShepherdTerm"                       # %LOCALAPPDATA%\Programs\<name>, %LOCALAPPDATA%\<name>
APP_PIPE, DAEMON_PIPE = "sterm", "sterm-daemon"   # + "-<instance>"
ENV = "STERM_"                              # STERM_INSTANCE, STERM_HOME, STERM_PIPE_TAG, ...
PIPE_ROOT = "\\\\.\\pipe\\"

# Where the demo kit runs from: a shared folder whose path has no user name in it.
DEMO_ROOT = Path(r"C:\Users\Public\sterm-demo")
DEMO_INSTANCE = "demo"
# Marker files: the recorder only ever deletes folders it created itself.
ROOT_MARKER = ".sterm-demo-root"
HOME_MARKER = ".sterm-demo-home"
# Sidebar width in the app (MainWindow.xaml SidebarColumn), in DIPs.
SIDEBAR_DIP = 280
# Cascadia's advance width per em (1200/2048): cell width = font size x this.
CELL_EM = 0.586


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
    tw, _ = text_size(d, "Shepherd Term", big)
    d.text(((W - tw) // 2, 230), "Shepherd Term", font=big, fill=ACCENT)
    bottom = d.textbbox(((W - tw) // 2, 230), "Shepherd Term", font=big)[3]  # real ink bottom (bbox has a top offset)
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
            "Shepherd Term saves your layout as you work. After a restart, a crash or a reboot,",
            "every pane comes back in its folder, and the agent that ran there is ready",
            "to resume at the prompt.",
        ],
        footer="claude --resume 4f1c…   (typed for you, Enter is yours)",
    )(t)


def card_outro(_t: float) -> Image.Image:
    img = background()
    d = ImageDraw.Draw(img)
    big = font("bold", 150)
    tw, th = text_size(d, "Shepherd Term", big)
    d.text(((W - tw) // 2, 290), "Shepherd Term", font=big, fill=ACCENT)
    url = "github.com/TalRemez/shepherd-term"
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
            {"type": "TextBlock", "text": "Shepherd Term • Shepherd Term demo • api • 14:02", "isSubtle": True, "size": "Small", "spacing": "Medium"},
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
        "Shepherd Term posts the question to Microsoft Teams.",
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
    d.text((sx0 + 92, sy0 + 112), "Shepherd Term", font=font("regular", 20), fill=(210, 210, 235))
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
        sent = "✓ Sent to Shepherd Term"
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
    ("card", "Shepherd Term — a terminal multiplexer for AI coding agents", "title", 4.5),
    ("live", "Run many agents side by side", None, 8.0),
    ("live", "Agent output, highlighted", None, 8.0),
    ("live", "Know who needs you", None, 7.0),
    ("live", "Agent dashboard", None, 9.0),
    # The Teams card (card_teams) is left out while Teams is experimental; add it back when it ships.
    ("live", "Command blocks", None, 13.0),
    ("live", "Search every pane", None, 7.0),
    ("card", "Restart-proof: sessions resume", "restore", 5.0),
    ("card", "github.com/TalRemez/shepherd-term", "outro", 4.5),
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
    mp4 = out_dir / "sterm-teaser.mp4"
    gif = out_dir / "sterm-teaser-short.gif"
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
# Windows: find, resize and capture the Shepherd Term window (PrintWindow)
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
    kernel32.WaitNamedPipeW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD]
    kernel32.WaitNamedPipeW.restype = wintypes.BOOL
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


def find_window_of_pid(pid: int) -> int | None:
    """The largest visible, titled top-level window of process `pid` (never any other process)."""
    found: list[tuple[int, int]] = []

    @ctypes.WINFUNCTYPE(wintypes.BOOL, HWND, wintypes.LPARAM)
    def callback(hwnd, _lparam):
        if not user32.IsWindowVisible(hwnd) or user32.GetWindow(hwnd, 4):  # GW_OWNER
            return True
        owner = wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
        if owner.value == pid and user32.GetWindowTextLengthW(hwnd) > 0:
            r = wintypes.RECT()
            user32.GetWindowRect(hwnd, ctypes.byref(r))
            found.append(((r.right - r.left) * (r.bottom - r.top), hwnd))
        return True

    user32.EnumWindows(callback, 0)
    return max(found)[1] if found else None


def window_pid(hwnd) -> int:
    pid = wintypes.DWORD()
    user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
    return pid.value


def pipe_exists(name: str) -> bool:
    """Is a server listening on \\\\.\\pipe\\<name>? (WaitNamedPipe with 1 ms: no connection is made.)"""
    if kernel32.WaitNamedPipeW(PIPE_ROOT + name, 1):
        return True
    return ctypes.get_last_error() != 2  # ERROR_FILE_NOT_FOUND = no such pipe; busy = exists


def system_scale() -> float:
    try:
        user32.SetProcessDPIAware()  # a DPI-unaware process is always told 96
        return user32.GetDpiForSystem() / 96.0
    except Exception:
        return 1.0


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
    """Resizes the window (the demo instance's own) so its visible part is 1920x1080."""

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
# The isolated demo instance: binaries, environment, neutral files, privacy check
# ─────────────────────────────────────────────────────────────────────────────

class PrivacyError(RuntimeError):
    pass


class PrivacyGuard:
    """Fails loudly when text that ends up on screen contains the user's name or profile path."""

    def __init__(self):
        names = {getpass.getuser(), os.environ.get("USERNAME", "")}
        profile = os.environ.get("USERPROFILE") or str(Path.home())
        self.needles = {n.lower() for n in names if len(n) >= 3}
        for p in {profile, str(Path.home())}:
            if p:
                self.needles.add(p.lower())
                self.needles.add(p.lower().replace("\\", "/"))
        self.findings: list[str] = []

    def hits(self, text: str) -> list[str]:
        low = text.lower()
        return sorted(n for n in self.needles if n in low)

    def check(self, what: str, text: str, fatal: bool = True) -> None:
        found = self.hits(text)
        if not found:
            return
        # Never print the matching text itself (it is the personal data); say where it is.
        msg = f"PRIVACY: {what} contains the user name or profile path ({len(found)} kind(s) of match)"
        self.findings.append(msg)
        if fatal:
            raise PrivacyError(msg)
        log(msg)

    def check_tree(self, root: Path) -> None:
        for path in sorted(root.rglob("*")):
            if path.is_file():
                self.check(f"{path}", path.read_text(encoding="utf-8-sig", errors="replace"))


def _has_instance_support(directory: Path) -> bool:
    """The build in `directory` knows <ENV>INSTANCE (older builds would use the default pipes!)."""
    core = directory / CORE_DLL
    return core.exists() and f"{ENV}INSTANCE".encode("utf-16-le") in core.read_bytes()


def find_binaries(args) -> dict[str, Path]:
    """App, CLI and daemon executables: --bin, else this checkout's build (Release, then Debug), else the install."""
    candidates: list[dict[str, Path]] = []
    if args.bin:
        b = Path(args.bin)
        candidates.append({key: b / exe for key, (_, exe) in BUILD_PROJECTS.items()})
    else:
        for config in ("Release", "Debug"):
            found = {}
            for key, (project, exe) in BUILD_PROJECTS.items():
                hits = sorted((REPO / "src" / project / "bin" / config).glob(f"*/{exe}"))
                if hits:
                    found[key] = hits[0]
            if len(found) == 3:
                candidates.append(found)
        installed = Path(os.environ.get("LOCALAPPDATA", "")) / "Programs" / INSTALL_DIR
        candidates.append({key: installed / exe for key, (_, exe) in BUILD_PROJECTS.items()})
    for bins in candidates:
        if all(p.exists() for p in bins.values()):
            unsupported = [str(p.parent) for p in bins.values() if not _has_instance_support(p.parent)]
            if unsupported:
                log(f"skipping {bins['app'].parent}: build without --instance support")
                continue
            return bins
    sys.exit(f"No build with --instance support found. Build it (dotnet build {SOLUTION} -c Release) or pass --bin <dir>.")


def demo_environment(home: Path, bins: dict[str, Path], agent_speed: float) -> dict[str, str]:
    """Environment for every process the recorder starts (app, daemon, CLI; the shells inherit it)."""
    env = dict(os.environ)
    # Never inherit a webhook or a parent agent session into the demo (the demo has Teams off anyway).
    for name in list(env):
        if name.upper() in {ENV + n for n in ("TEAMS_WEBHOOK_URL", "PANE_ID", "SURFACE_ID", "WORKSPACE_ID")}:
            env.pop(name)
    env[ENV + "INSTANCE"] = DEMO_INSTANCE
    env[ENV + "PIPE_TAG"] = DEMO_INSTANCE
    env[ENV + "HOME"] = str(home)
    # Read by demo/shell/demo-prompt.ps1 (`claude` -> fake agent -StermPath).
    env["STERM_DEMO_CLI"] = str(bins["cli"])
    if agent_speed != 1.0:
        env["STERM_DEMO_SPEED"] = f"{agent_speed:g}"
    env["PATH"] = str(bins["cli"].parent) + os.pathsep + env.get("PATH", "")
    return env


def _wipe_owned(folder: Path, marker: str) -> None:
    if not folder.exists():
        return
    if not (folder / marker).exists() and any(folder.iterdir()):
        sys.exit(f"{folder} exists and wasn't created by the recorder (no {marker}); move it away and retry.")
    shutil.rmtree(folder)


def prepare_demo_root() -> Path:
    """Copies agents/, shell/ and projects/ to C:\\Users\\Public\\sterm-demo (fresh each run)."""
    _wipe_owned(DEMO_ROOT, ROOT_MARKER)
    DEMO_ROOT.mkdir(parents=True)
    (DEMO_ROOT / ROOT_MARKER).write_text("created by demo/record/record-teaser.py\n", encoding="utf-8")
    for sub in ("agents", "shell", "projects"):
        shutil.copytree(DEMO / sub, DEMO_ROOT / sub)
    return DEMO_ROOT


def neutral_shell() -> str:
    return f'powershell.exe -NoLogo -NoProfile -NoExit -ExecutionPolicy Bypass -File "{DEMO_ROOT}\\shell\\demo-prompt.ps1"'


def demo_font_size(cols: int) -> int:
    """Font size (DIPs) so each top pane (half the width next to the sidebar) has about `cols` columns."""
    scale = system_scale()
    pane_px = (W - SIDEBAR_DIP * scale - 16) / 2
    size = math.floor(pane_px / (cols * CELL_EM * scale))
    return max(8, min(16, size))


def prepare_home(home: Path, font_size: int) -> list[Path]:
    """A fresh data folder for the demo instance: settings + the two presets. Returns written files."""
    resolved = home.resolve()
    default_home = (Path(os.environ.get("LOCALAPPDATA", "")) / INSTALL_DIR).resolve()
    if resolved == default_home or default_home in resolved.parents:
        sys.exit(f"--home {home} is the real data folder (or inside it); use a separate folder.")
    _wipe_owned(home, HOME_MARKER)
    (home / "layouts").mkdir(parents=True)
    (home / HOME_MARKER).write_text("created by demo/record/record-teaser.py\n", encoding="utf-8")

    settings = {
        "teamsNotificationsEnabled": False,          # nothing ever leaves the machine
        "teamsMessageCardEnabled": False,
        "agentChatVisibleOnStartup": False,          # all width for the panes
        "restoreSessionOnStartup": False,
        "confirmOnClose": False,
        "checkForUpdatesAutomatically": False,       # no update banner in the footage
        "fontSize": font_size,
        "defaultShell": neutral_shell(),             # also the first workspace's shell
        "attentionPlaySound": False,
        "agentStatusPopWindow": False,
    }
    written = [home / "settings.json"]
    written[0].write_text(json.dumps(settings, indent=2), encoding="utf-8")

    def subst(value):
        if isinstance(value, str):
            return value.replace("{demo}", str(DEMO_ROOT))
        if isinstance(value, list):
            return [subst(v) for v in value]
        if isinstance(value, dict):
            return {k: subst(v) for k, v in value.items()}
        return value

    for src in sorted((DEMO / "layouts").glob("*.json")):
        dst = home / "layouts" / src.name
        dst.write_text(json.dumps(subst(json.loads(src.read_text(encoding="utf-8"))), indent=2), encoding="utf-8")
        written.append(dst)
    return written


# ─────────────────────────────────────────────────────────────────────────────
# Shepherd Term CLI (always pointed at the demo instance)
# ─────────────────────────────────────────────────────────────────────────────

class Sterm:
    def __init__(self, exe: Path, env: dict[str, str]):
        self.exe, self.env = str(exe), env

    def run(self, *args: str, check: bool = True, timeout: float = 15) -> dict:
        # --instance first: even a CLI that ignored the environment can't reach the default pipe.
        p = subprocess.run([self.exe, "--instance", DEMO_INSTANCE, *args], capture_output=True, text=True,
                           encoding="utf-8", errors="replace", timeout=timeout, env=self.env,
                           creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        out = (p.stdout or "").strip()
        try:
            data = json.loads(out) if out else {}
        except json.JSONDecodeError:
            data = {"raw": out}
        if check and (p.returncode != 0 or (isinstance(data, dict) and (data.get("error") or data.get("ok") is False))):
            raise RuntimeError(f"Shepherd Term {' '.join(args)} failed ({p.returncode}): {out or p.stderr.strip()}")
        return data if isinstance(data, dict) else {"value": data}

    def query(self, command: str, args: dict[str, str], timeout: float = 6.0) -> dict:
        """
        A request sent straight to the demo instance's pipe in the CLI's wire format (one JSON line
        each way): the state polls (PANE.LIST / PANE.TEXT) and typing (PANE.SEND, same handler and
        sanitizing as `sterm send`). Starting sterm.exe takes 1-2 s, too slow for those; everything
        else goes through sterm.exe (`run`). Only ever the demo pipe.
        """
        path = PIPE_ROOT + f"{APP_PIPE}-{DEMO_INSTANCE}"
        result: dict = {}

        def exchange():
            deadline = time.monotonic() + timeout
            while True:
                try:
                    pipe = open(path, "r+b", buffering=0)
                    break
                except OSError:
                    if time.monotonic() > deadline:
                        return
                    kernel32.WaitNamedPipeW(path, 200)  # all instances busy: wait for one
            with pipe:
                pipe.write((json.dumps({"command": command, "args": args}) + "\n").encode("utf-8"))
                data = b""
                while not data.endswith(b"\n"):
                    chunk = pipe.read(65536)
                    if not chunk:
                        break
                    data += chunk
            reply = json.loads(data.decode("utf-8-sig") or "{}")
            result.update(reply if isinstance(reply, dict) else {"value": reply})

        worker = threading.Thread(target=exchange, daemon=True)
        worker.start()
        worker.join(timeout)
        return result

    def send(self, pane_id: str, text: str) -> dict:
        """`sterm send --pane <id> --text <text> --enter`, as the same request on the demo pipe (no 1-2 s CLI start)."""
        try:
            return self.query("PANE.SEND", {"paneId": pane_id, "text": text, "enter": "true"})
        except Exception:
            return {}

    def panes(self, workspace_id: str) -> list[dict]:
        try:
            return self.query("PANE.LIST", {"workspaceId": workspace_id}).get("panes") or []
        except Exception:
            return []

    def text(self, pane_id: str, last: int = 60) -> dict:
        try:
            return self.query("PANE.TEXT", {"paneId": pane_id, "last": str(last)})
        except Exception:
            return {}


class DemoInstance:
    """The app + daemon the recorder started; stopped (with their children) by PID only."""

    def __init__(self, bins: dict[str, Path], home: Path, env: dict[str, str]):
        self.bins, self.home, self.env = bins, home, env
        self.daemon: subprocess.Popen | None = None
        self.app: subprocess.Popen | None = None

    def start(self, timeout: float = 40) -> None:
        app_pipe, daemon_pipe = f"{APP_PIPE}-{DEMO_INSTANCE}", f"{DAEMON_PIPE}-{DEMO_INSTANCE}"
        for pipe in (app_pipe, daemon_pipe):
            if pipe_exists(pipe):
                sys.exit(f"{PIPE_ROOT}{pipe} already exists: another demo instance is running. Close it first.")
        flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
        opts = ["--instance", DEMO_INSTANCE, "--home", str(self.home)]
        self.daemon = subprocess.Popen([str(self.bins["daemon"]), *opts], env=self.env, creationflags=flags,
                                       cwd=str(DEMO_ROOT / "projects"),
                                       stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        log(f"daemon started: pid {self.daemon.pid} ({self.bins['daemon']})")
        self._wait(lambda: pipe_exists(daemon_pipe), 15, f"daemon pipe {daemon_pipe}")
        self.app = subprocess.Popen([str(self.bins["app"]), *opts], env=self.env, cwd=str(DEMO_ROOT / "projects"),
                                    stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        log(f"app started: pid {self.app.pid} ({self.bins['app']})")
        self._wait(lambda: pipe_exists(app_pipe), timeout, f"app pipe {app_pipe}")

    def _wait(self, cond, timeout: float, what: str) -> None:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if cond():
                return
            for proc in (self.daemon, self.app):
                if proc is not None and proc.poll() is not None:
                    raise RuntimeError(f"{what}: process {proc.pid} exited with code {proc.returncode}")
            time.sleep(0.2)
        raise RuntimeError(f"timed out waiting for {what}")

    def window(self, timeout: float = 30) -> int:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            hwnd = find_window_of_pid(self.app.pid)
            if hwnd:
                return hwnd
            time.sleep(0.3)
        raise RuntimeError(f"no window of pid {self.app.pid} after {timeout:.0f} s")

    def stop(self) -> None:
        # Our own Popen handles: the PIDs can't have been reused while we hold them. /T also ends
        # the shells the daemon started (and anything they started); nothing else is touched.
        for name, proc in (("app", self.app), ("daemon", self.daemon)):
            if proc is None or proc.poll() is not None:
                continue
            subprocess.run(["taskkill", "/PID", str(proc.pid), "/T", "/F"], capture_output=True,
                           creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            try:
                proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                pass
            log(f"{name} (pid {proc.pid}) stopped")


class Answerer(threading.Thread):
    """Answers the fake agents' permission questions (`sterm send`) once they have waited a while."""

    def __init__(self, sterm: Sterm, wait: float):
        super().__init__(daemon=True)
        self.sterm, self.wait = sterm, wait
        self.workspaces: list[str] = []
        self.first_seen: dict[str, float] = {}
        self.answered_at: dict[str, float] = {}
        self.stop_flag = threading.Event()
        self.paused = threading.Event()  # set = let questions wait (dashboard with 2+ waiting panes)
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
                now = time.monotonic()
                for pane in self.sterm.panes(ws):
                    pid = pane.get("id")
                    if pane.get("activity") != "NeedsInput":
                        self.first_seen.pop(pid, None)
                        continue
                    seen = self.first_seen.setdefault(pid, now)
                    if self.paused.is_set():
                        continue
                    # The state turns "working" only once the agent's own `sterm state` call
                    # arrived (sterm.exe takes 1-2 s to start): don't answer the same question twice.
                    if now - seen >= self.wait and now - self.answered_at.get(pid, -99) > 15:
                        self.sterm.send(pid, "1")
                        self.answered_at[pid] = now
                        self.answers += 1
                        log(f"answered {pane.get('name') or pid}")

    def stop(self) -> None:
        self.stop_flag.set()
        self.join(timeout=5)


def wait_until(cond, timeout: float, interval: float = 0.4):
    """Polls `cond()` until it returns something truthy; returns it, or None after the timeout."""
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            value = cond()
        except Exception:
            value = None
        if value:
            return value
        time.sleep(interval)
    return None


TOOL_LINE = re.compile(r"⏺ \w+\(")


def record(args, frames_dir: Path) -> list[Segment]:
    if sys.platform != "win32":
        sys.exit("Recording needs Windows (the Shepherd Term window is captured with PrintWindow).")
    user32.SetProcessDPIAware()
    bins = find_binaries(args)
    home = Path(os.path.expandvars(args.home))
    guard = PrivacyGuard()

    # 1. Neutral files, checked before anything starts.
    prepare_demo_root()
    font_size = args.font_size or demo_font_size(args.cols)
    written = prepare_home(home, font_size)
    guard.check_tree(DEMO_ROOT)
    for path in written:
        guard.check(str(path), path.read_text(encoding="utf-8"))
    commands = [c for c in (DEMO / "shell" / "commands.txt").read_text(encoding="utf-8").splitlines()
                if c.strip() and not c.startswith("#")]
    guard.check("shell/commands.txt", "\n".join(commands))
    log(f"demo kit in {DEMO_ROOT}; home {home}; font size {font_size} (scale {system_scale():.2f}); privacy check passed")

    env = demo_environment(home, bins, args.agent_speed)
    instance = DemoInstance(bins, home, env)
    sterm = Sterm(bins["cli"], env)
    cap: Capturer | None = None
    answerer = Answerer(sterm, args.answer_after)
    segs: list[Segment] = []
    pane_ids: dict[str, list[str]] = {}

    def scan_panes(what: str) -> None:
        for ws_panes in pane_ids.values():
            for pid in ws_panes:
                text = "\n".join(sterm.text(pid, last=400).get("lines") or [])
                guard.check(f"pane text ({what})", text, fatal=False)

    def live(caption: str, start: float, end: float, max_d: float, kb=None) -> Segment:
        s = Segment("live", caption=caption, start=start, end=end, max_duration=max_d,
                    kb=kb or [[0, 0, 1, 1], [0.02, 0.02, 0.96, 0.96]])
        log(f"chapter '{caption}': {start:.1f}-{end:.1f} s")
        return s

    def needs_input(ws_id: str) -> list[str]:
        return [p.get("id") for p in sterm.panes(ws_id) if p.get("activity") == "NeedsInput"]

    try:
        instance.start()
        status = sterm.run("status")
        if status.get("instance") != DEMO_INSTANCE or status.get("pid") != instance.app.pid:
            raise RuntimeError(f"{CLI_EXE} reached the wrong app (instance={status.get('instance')!r}, "
                               f"pid={status.get('pid')!r}, expected {DEMO_INSTANCE!r}/{instance.app.pid}); stopping.")
        hwnd = instance.window()
        if window_pid(hwnd) != instance.app.pid:
            raise RuntimeError("window/pid mismatch")
        log(f"demo instance up: Shepherd Term {status.get('version', '?')}, pid {instance.app.pid}, window 0x{int(hwnd):x}")
        initial = [w.get("id") for w in (sterm.run("workspace", "list", check=False).get("value") or [])]

        # Pre-flight, before a single frame is captured: the instance's first pane must run the
        # neutral shell (generic prompt with OSC 133 marks) and show nothing personal.
        first_panes = [p.get("id") for p in sterm.panes(initial[0])] if initial else []
        if not first_panes:
            raise RuntimeError("the demo instance has no pane to check the shell with")
        probe = wait_until(lambda: (lambda t: t if t.get("atPrompt") else None)(sterm.text(first_panes[0], 20)), 30)
        if not probe or not any(line.startswith("PS ~") for line in probe.get("lines") or []):
            raise RuntimeError("the first pane doesn't show the neutral demo prompt (PS ~>); is the shell setting applied?")
        guard.check("first pane (pre-flight)", "\n".join(probe.get("lines") or []))

        frames_dir.mkdir(parents=True, exist_ok=True)
        WindowSizer(hwnd).apply()
        time.sleep(1.0)

        # 2. Run many agents side by side. Created just before the capture starts: the app keeps at
        #    least one workspace, so its initial plain one can only be closed once the demo exists,
        #    and that switch shouldn't be in the footage.
        ws = sterm.run("workspace", "create", "--name", DEMO_WORKSPACE, "--preset", DEMO_WORKSPACE)
        ws_id, ids = ws["id"], ws.get("paneIds") or []
        pane_ids[ws_id] = ids
        for old in initial:
            if old and old != ws_id and sterm.run("focus", "--workspace", old, check=False).get("ok"):
                sterm.run("palette", "run", "Close Workspace", check=False)
        sterm.run("focus", "--workspace", ws_id, check=False)

        cap = Capturer(hwnd, frames_dir, args.capture_fps)
        cap.start()
        # Questions wait until the dashboard has shown two of them (chapters 4-5).
        answerer.paused.set()
        answerer.watch(ws_id)
        answerer.start()
        t_created = cap.now()

        # 3. Agent output, highlighted: once a pane printed its first tool line, zoom it while output flows.
        def first_tool_pane():
            for pid in ids:
                if any(TOOL_LINE.search(line) for line in sterm.text(pid, 30).get("lines") or []):
                    return pid
            return None
        tool_pane = wait_until(first_tool_pane, 30)
        if not tool_pane:
            log("no ⏺ tool line within 30 s; continuing with the first pane")
            tool_pane = ids[0] if ids else None
        while cap.now() - t_created < 9.0:
            time.sleep(0.1)
        segs.append(live("Run many agents side by side", t_created + 0.8, t_created + 9.0, 8.0,
                         kb=[[0, 0, 1, 1], [0.03, 0.03, 0.94, 0.94]]))
        if tool_pane:
            sterm.run("focus", "--pane", tool_pane, check=False)
            sterm.run("palette", "run", "Zoom Pane", check=False)
        t0 = cap.now()
        time.sleep(6.5)
        segs.append(live("Agent output, highlighted", t0 + 0.4, cap.now(), 6.5,
                         kb=[[0, 0, 1, 1], [0.0, 0.04, 0.85, 0.85]]))
        if tool_pane:
            sterm.run("palette", "run", "Zoom Pane", check=False)
        scan_panes("agents")

        # 4. Know who needs you: the first permission question (not answered yet).
        first = wait_until(lambda: needs_input(ws_id), 45)
        if not first:
            log("no pane turned 'needs you' in time (is `sterm state` reaching the app?); recording anyway")
        t0 = cap.now()
        time.sleep(6.0)
        segs.append(live("Know who needs you", t0 - 0.5, cap.now(), 6.5))

        # 5. Agent dashboard, captured when two or more panes need input. The sidebar steps aside
        #    meanwhile, so the panes next to the dashboard column stay wide enough not to wrap.
        sterm.run("palette", "run", "Toggle Sidebar", check=False)
        sterm.run("palette", "run", "Agent dashboard", check=False)
        t_open = cap.now()
        two = wait_until(lambda: len(needs_input(ws_id)) >= 2, 40)
        t_two = cap.now()
        if not two:
            log("fewer than 2 panes needed input within 40 s; dashboard captured anyway")
        time.sleep(6.0)
        segs.append(live("Agent dashboard", max(t_open, t_two - 2.0), cap.now(), 8.0,
                         kb=[[0, 0, 1, 1], [0.15, 0.0, 0.85, 0.85]]))
        sterm.run("palette", "run", "Agent dashboard", check=False)
        sterm.run("palette", "run", "Toggle Sidebar", check=False)
        answerer.paused.clear()
        # (Teams card chapter left out while Teams is experimental.)

        # 7. Command blocks: commands really run at a prompt with OSC 133 marks; wait for each to finish.
        ws2 = sterm.run("workspace", "create", "--name", DEMO_WORKSPACE_2, "--preset", DEMO_WORKSPACE_2)
        ids2 = ws2.get("paneIds") or []
        pane_ids[ws2["id"]] = ids2
        answerer.watch(ws2["id"])
        shell_pane = ids2[0] if ids2 else None
        t0 = cap.now()
        if shell_pane:
            sterm.run("focus", "--pane", shell_pane, check=False)
            if not wait_until(lambda: sterm.text(shell_pane, 5).get("atPrompt"), 30):
                log("the shell pane never reported a prompt (OSC 133); typing anyway")
            time.sleep(0.8)
            t0 = cap.now()
            for command in commands:
                done = len([b for b in sterm.text(shell_pane, 5).get("blocks") or [] if b.get("finished")])
                sterm.send(shell_pane, command)

                def finished(before=done):
                    info = sterm.text(shell_pane, 5)
                    blocks = [b for b in info.get("blocks") or [] if b.get("finished")]
                    return info if len(blocks) > before and info.get("atPrompt") else None
                info = wait_until(finished, 20, 0.25)
                if not info:
                    log(f"command didn't finish in 20 s: {command}")
                time.sleep(1.2)  # let the viewer read the output
            blocks = sterm.text(shell_pane, 5).get("blocks") or []
            codes = [b.get("exitCode") for b in blocks if b.get("finished")]
            log(f"command blocks: exit codes {codes}")
            if not any(c not in (0, None) for c in codes):
                log("WARNING: no failed (✗) block recorded")
        time.sleep(2.0)
        segs.append(live("Command blocks", t0 - 0.5, cap.now(), 13.0,
                         kb=[[0, 0, 1, 1], [0.12, 0.05, 0.62, 0.62]]))
        scan_panes("command blocks")

        # 8. Search every pane.
        sterm.run("search-all", SEARCH_QUERY)
        t0 = cap.now()
        time.sleep(7.0)
        segs.append(live("Search every pane", t0, cap.now(), 7.0,
                         kb=[[0, 0, 1, 1], [0.1, 0.0, 0.8, 0.8]]))
        sterm.run("palette", "run", "Search all panes", check=False)
        sterm.run("focus", "--workspace", ws_id, check=False)
        time.sleep(1.0)
        scan_panes("end")
    finally:
        answerer.stop()
        if cap is not None:
            cap.stop()
        instance.stop()
        if cap is not None:
            log(f"captured {cap.count} frames into {frames_dir}; answered {answerer.answers} question(s)")

    if guard.findings:
        for f in guard.findings:
            log(f)
        raise PrivacyError("personal data showed up in a pane while recording; frames kept in "
                           f"{frames_dir} for inspection, nothing composed")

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
    ap = argparse.ArgumentParser(description="Record and compose the Shepherd Term teaser video.")
    ap.add_argument("--dry-run", action="store_true", help="compose from title cards and placeholders only (no app needed)")
    ap.add_argument("--frames-dir", type=Path, help="re-compose from a recording's saved frames (no recording)")
    ap.add_argument("--out", type=Path, default=OUT_DEFAULT, help="output folder (default demo/out)")
    ap.add_argument("--bin", help="folder with ShepherdTerm.exe, sterm.exe and sterm-daemon.exe (default: this checkout's "
                                  "Release, then Debug build, then %%LOCALAPPDATA%%\\Programs\\ShepherdTerm)")
    ap.add_argument("--home", default=str(Path(tempfile.gettempdir()) / "sterm-demo-home"),
                    help="data folder of the demo instance, recreated each run (default %%TEMP%%\\sterm-demo-home)")
    ap.add_argument("--cols", type=int, default=92, help="columns per top pane the font size is chosen for (default 92)")
    ap.add_argument("--font-size", type=int, default=0, help="terminal font size in the demo settings (default: from --cols)")
    ap.add_argument("--capture-fps", type=float, default=8.0, help="window grabs per second (default 8)")
    ap.add_argument("--answer-after", type=float, default=7.0, help="seconds a question waits before the recorder answers it")
    ap.add_argument("--agent-speed", type=float, default=1.0, help="-Speed for the fake agents (STERM_DEMO_SPEED)")
    args = ap.parse_args()
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")

    if args.dry_run:
        segments, source = dry_run_segments(), None
    elif args.frames_dir:
        segments, source = load_timeline(args.frames_dir), FrameSource(args.frames_dir)
    else:
        frames_dir = args.out / time.strftime("frames-%Y%m%d-%H%M%S")
        try:
            segments = record(args, frames_dir)
        except PrivacyError as ex:
            sys.exit(f"STOPPED: {ex}")
        source = FrameSource(frames_dir)
        log(f"re-compose later with: python demo/record/record-teaser.py --frames-dir \"{frames_dir}\"")

    mp4, gif = compose(segments, source, args.out)
    verify(mp4, gif)


if __name__ == "__main__":
    main()
