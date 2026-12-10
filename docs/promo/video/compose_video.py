#!/usr/bin/env python3
"""Compose the Glass Platform promo from the raw screen recordings.

The old ``make_video.py`` cut four clips together with plain cross-fades.  This
script instead treats every window as a glass plate: it crops the recording,
masks it with rounded corners, puts it on a dark animated background and moves
it through a real perspective projection.  Close-ups are simple crop
animations, so the "3D" look comes from the camera, not from fake mockups.

Input
-----
Recordings downloaded from Google Drive live in ``--source-dir`` and are named
``Запись экрана 2026-12-10 HHMMSS.mp4``.  Only four of the eleven takes are
used; the unused ones are file dialogs and plain Windows settings pages.

Output
------
1920x1080, 30 fps, H.264/AAC, 20 s, no voice.

Usage
-----
    python3 compose_video.py --source-dir input --out render/promo.mp4
    python3 compose_video.py --preview 1.0,3.0,9.5

``--preview`` writes PNG stills to ``render/preview-*.png`` and does not encode
video, which is handy while tuning the camera moves.
"""

from __future__ import annotations

import argparse
import math
import os
import random
import shutil
import subprocess
import sys
import wave
from dataclasses import dataclass, field
from typing import Iterable

import numpy as np
from PIL import Image, ImageDraw, ImageEnhance, ImageFilter, ImageFont

HERE = os.path.dirname(os.path.abspath(__file__))

W, H, FPS = 1920, 1080, 30
DURATION = 20.0

INK = (238, 243, 251)
MUTED = (154, 170, 193)
DIM = (110, 126, 148)
TEAL = (89, 224, 208)
MAGENTA = (216, 107, 240)
BLUE = (86, 132, 255)

FONT_DIR = "/usr/share/fonts/truetype/dejavu"
FONT_BOLD = os.path.join(FONT_DIR, "DejaVuSans-Bold.ttf")
FONT_REG = os.path.join(FONT_DIR, "DejaVuSans.ttf")

# Source files, keyed by the timestamp in their Drive name.
SOURCES = {
    "104131": "Запись экрана 2026-12-10 104131.mp4",
    "104703": "Запись экрана 2026-12-10 104703.mp4",
    "111202": "Запись экрана 2026-12-10 111202.mp4",
    "112002": "Запись экрана 2026-12-10 112002.mp4",
}


# --------------------------------------------------------------------------
# small helpers
# --------------------------------------------------------------------------

def ffmpeg_bin() -> str:
    exe = shutil.which("ffmpeg")
    if exe:
        return exe
    try:
        import imageio_ffmpeg

        return imageio_ffmpeg.get_ffmpeg_exe()
    except Exception as exc:  # pragma: no cover - host dependent
        raise SystemExit(
            "ffmpeg not found. Install it or run: python3 -m pip install imageio-ffmpeg"
        ) from exc


def ease_out(p: float) -> float:
    p = max(0.0, min(1.0, p))
    return 1.0 - (1.0 - p) ** 3


def smooth(p: float) -> float:
    p = max(0.0, min(1.0, p))
    return p * p * (3.0 - 2.0 * p)


def lerp(a: float, b: float, p: float) -> float:
    return a + (b - a) * p


def lerp_rect(a: tuple[float, float, float, float], b: tuple[float, float, float, float], p: float):
    return tuple(lerp(x, y, p) for x, y in zip(a, b))


_font_cache: dict[tuple[str, int], ImageFont.FreeTypeFont] = {}


def font(path: str, size: int) -> ImageFont.FreeTypeFont:
    key = (path, size)
    if key not in _font_cache:
        _font_cache[key] = ImageFont.truetype(path, size)
    return _font_cache[key]


def tracked_width(draw: ImageDraw.ImageDraw, text: str, fnt, spacing: float) -> float:
    if not text:
        return 0.0
    return sum(draw.textlength(ch, font=fnt) for ch in text) + spacing * (len(text) - 1)


def draw_tracked(draw: ImageDraw.ImageDraw, xy, text: str, fnt, fill, spacing: float):
    x, y = xy
    for ch in text:
        draw.text((x, y), ch, font=fnt, fill=fill)
        x += draw.textlength(ch, font=fnt) + spacing


def vertical_gradient(size, top, bottom) -> Image.Image:
    w, h = size
    arr = np.zeros((h, w, 3), dtype=np.float32)
    for i in range(3):
        arr[:, :, i] = np.linspace(top[i], bottom[i], h, dtype=np.float32)[:, None]
    return Image.fromarray(np.clip(arr, 0, 255).astype(np.uint8), "RGB")


def diagonal_gradient(size, left, right) -> Image.Image:
    w, h = size
    yy, xx = np.mgrid[0:h, 0:w]
    p = (xx / max(1, w - 1) * 0.8 + yy / max(1, h - 1) * 0.2)
    arr = np.zeros((h, w, 3), dtype=np.float32)
    for i in range(3):
        arr[:, :, i] = left[i] + (right[i] - left[i]) * p
    return Image.fromarray(np.clip(arr, 0, 255).astype(np.uint8), "RGB")


def rounded_mask(size, radius: int, supersample: int = 2) -> Image.Image:
    w, h = size
    m = Image.new("L", (w * supersample, h * supersample), 0)
    d = ImageDraw.Draw(m)
    d.rounded_rectangle(
        [0, 0, w * supersample - 1, h * supersample - 1],
        radius=radius * supersample,
        fill=255,
    )
    return m.resize((w, h), Image.LANCZOS)


def solve_homography(dst, src):
    """Coefficients mapping destination points to source points for PIL."""
    matrix = []
    for (x, y), (u, v) in zip(dst, src):
        matrix.append([x, y, 1, 0, 0, 0, -u * x, -u * y])
        matrix.append([0, 0, 0, x, y, 1, -v * x, -v * y])
    a = np.asarray(matrix, dtype=np.float64)
    b = np.asarray(src, dtype=np.float64).reshape(8)
    return tuple(np.linalg.solve(a, b).tolist())


def project_card(cw: int, ch: int, plate: tuple[int, int, int, int], yaw: float,
                 pitch: float, roll: float, target_w: float, center, f: float = 2000.0,
                 camera: float = 2000.0):
    """Project a card and return its destination quad plus the plate's bbox.

    ``plate`` is (left, top, right, bottom) inside the card in pixels.  The
    result is normalised so the plate is ``target_w`` wide and its centre is at
    ``center``.  Perspective is deliberately mild: enough to read as 3D, not
    enough to make UI text crawl.
    """
    yaw, pitch, roll = map(math.radians, (yaw, pitch, roll))
    cy, sy = math.cos(yaw), math.sin(yaw)
    cp, sp = math.cos(pitch), math.sin(pitch)
    cr, sr = math.cos(roll), math.sin(roll)

    def project(x, y):
        x -= cw / 2.0
        y -= ch / 2.0
        # rotate Y, then X, then Z
        x, z = x * cy, -x * sy
        y, z = y * cp - z * sp, y * sp + z * cp
        x, y = x * cr - y * sr, x * sr + y * cr
        s = f / (z + camera)
        return x * s, y * s

    card_pts = [project(0, 0), project(cw, 0), project(cw, ch), project(0, ch)]
    l, t, r, b = plate
    plate_pts = [project(l, t), project(r, t), project(r, b), project(l, b)]

    xs = [p[0] for p in plate_pts]
    ys = [p[1] for p in plate_pts]
    pw = max(xs) - min(xs)
    ph = max(ys) - min(ys)
    s = target_w / max(1e-6, pw)
    px = (min(xs) + max(xs)) / 2.0
    py = (min(ys) + max(ys)) / 2.0
    tx, ty = center

    def place(p):
        return ((p[0] - px) * s + tx, (p[1] - py) * s + ty)

    card_quad = [place(p) for p in card_pts]
    plate_quad = [place(p) for p in plate_pts]
    return card_quad, plate_quad, (pw * s, ph * s)


def warp_card(card: Image.Image, quad, supersample: bool = False) -> Image.Image:
    cw, ch = card.size
    coeffs = solve_homography(quad, [(0, 0), (cw, 0), (cw, ch), (0, ch)])
    return card.transform(
        (W, H), Image.PERSPECTIVE, coeffs, resample=Image.BICUBIC, fillcolor=(0, 0, 0, 0)
    )


# --------------------------------------------------------------------------
# sources
# --------------------------------------------------------------------------

class Sources:
    """Extract 30 fps JPEG frames for each needed take, once."""

    def __init__(self, root: str, cache: str):
        self.root = root
        self.cache = cache
        self.ff = ffmpeg_bin()
        self.ranges: dict[str, tuple[float, int]] = {}

    def prepare(self, key: str, t0: float, t1: float) -> str:
        tag = f"{key}-{t0:.2f}-{t1:.2f}"
        outdir = os.path.join(self.cache, tag)
        if not os.path.isdir(outdir) or not os.listdir(outdir):
            os.makedirs(outdir, exist_ok=True)
            src = os.path.join(self.root, SOURCES[key])
            if not os.path.exists(src):
                raise SystemExit(f"source clip not found: {src}")
            cmd = [
                self.ff, "-hide_banner", "-loglevel", "error",
                "-ss", f"{t0:.3f}", "-i", src, "-t", f"{t1 - t0:.3f}",
                "-vf", f"fps={FPS}", "-q:v", "2",
                os.path.join(outdir, "%05d.jpg"),
            ]
            subprocess.run(cmd, check=True)
        n = len(os.listdir(outdir))
        self.ranges[tag] = (t0, n)
        return tag

    def frame(self, tag: str, t: float) -> Image.Image:
        t0, n = self.ranges[tag]
        idx = int(round((t - t0) * FPS)) + 1
        idx = max(1, min(n, idx))
        path = os.path.join(self.cache, tag, f"{idx:05d}.jpg")
        return Image.open(path).convert("RGB")


# --------------------------------------------------------------------------
# timeline
# --------------------------------------------------------------------------

@dataclass
class Caption:
    start: float
    end: float
    kicker: str
    title: str
    sub: str


@dataclass
class Shot:
    name: str
    start: float
    end: float
    source: str | None = None
    src_t0: float = 0.0
    src_t1: float = 0.0
    crop0: tuple[float, float, float, float] = (0, 0, 0, 0)
    crop1: tuple[float, float, float, float] | None = None
    plate_w: int = 0
    plate_h: int = 0
    target_w: float = 1500
    top: float = 90
    captions: list[Caption] = field(default_factory=list)
    zoom_at: float | None = None
    zoom_len: float = 1.4
    still_t: float | None = None
    sweep: bool = True
    macro_blur: bool = False
    radius: int = 18

    def local(self, global_t: float) -> float:
        return max(0.0, min(self.end - self.start, global_t - self.start))

    def source_frame(self, global_t: float, sources: Sources) -> Image.Image:
        if self.still_t is not None:
            t = self.still_t
        else:
            local = self.local(global_t)
            t = min(self.src_t1, self.src_t0 + local)
        return sources.frame(self._tag, t)

    def _ensure(self, sources: Sources):
        if not hasattr(self, "_tag"):
            if self.source is None:
                raise RuntimeError("shot without source")
            self._tag = sources.prepare(self.source, self.src_t0, self.src_t1)


SHOTS: list[Shot] = [
    Shot("intro", 0.0, 2.0, target_w=1400, top=80),
    Shot(
        "explorer", 2.0, 5.4,
        source="104131", src_t0=0.6, src_t1=4.0,
        crop0=(250, 122, 1435, 743),
        plate_w=1435, plate_h=743, target_w=1400, top=90,
        captions=[
            Caption(0.05, 1.35, "01 / ПРОВОДНИК", "ОКНО ЦЕЛИКОМ",
                    "рамка, фон, контролы и текст"),
            Caption(1.55, 3.30, "01 / ИНТЕГРАЦИЯ", "МЕНЮ И ПОДСКАЗКИ",
                    "единый стиль без исключений"),
        ],
    ),
    Shot(
        "start", 5.4, 7.0,
        source="104703", src_t0=6.0, src_t1=7.5,
        crop0=(635, 265, 778, 800),
        plate_w=778, plate_h=800, target_w=760, top=65, radius=12,
        captions=[Caption(0.05, 1.50, "02 / ПУСК", "ПАНЕЛЬ ЗАДАЧ И «ПУСК»",
                          "Windows 11 · стекло на всём")],
    ),
    Shot(
        "taskbar", 7.0, 8.4,
        source="111202", src_t0=12.8, src_t1=13.2, still_t=13.0,
        crop0=(520, 1028, 930, 50),
        plate_w=930, plate_h=50, target_w=1500, top=640, radius=12,
        captions=[Caption(0.05, 1.35, "02 / ПАНЕЛЬ ЗАДАЧ", "СВЕТЛАЯ ТЕМА",
                          "панель задач и «Пуск» · Windows 11")],
    ),
    Shot(
        "settings", 8.4, 12.4,
        source="111202", src_t0=9.8, src_t1=12.4,
        crop0=(380, 225, 1153, 650),
        plate_w=1153, plate_h=650, target_w=1340, top=60, radius=10,
        captions=[
            Caption(0.05, 3.75, "03 / GLASSSETTINGS", "GLASSSETTINGS",
                    "настройка в реальном времени"),
        ],
    ),
    Shot(
        "detail", 12.4, 13.6,
        source="111202", src_t0=12.7, src_t1=13.1, still_t=12.8,
        crop0=(650, 700, 875, 90),
        plate_w=875, plate_h=90, target_w=1500, top=590, radius=8,
        captions=[Caption(0.05, 1.15, "03 / ДЕТАЛИ", "УГЛЫ · ГРАНИ · ДЕТАЛИ",
                          "мелкое скругление")],
        sweep=True,
    ),
    Shot(
        "processes", 13.6, 17.4,
        source="112002", src_t0=19.2, src_t1=21.9,
        crop0=(950, 410, 750, 560),
        plate_w=750, plate_h=560, target_w=1040, top=70, radius=12,
        captions=[Caption(0.15, 3.65, "04 / ПРОЦЕССЫ", "ПРОЦЕССЫ",
                          "стекло для каждого приложения")],
    ),
    Shot("outro", 17.4, 20.0, target_w=1320, top=160),
]


# --------------------------------------------------------------------------
# text layers
# --------------------------------------------------------------------------

def render_caption(cap: Caption) -> Image.Image:
    s = 2
    w, h = 1500, 210
    im = Image.new("RGBA", (w * s, h * s), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    x, y = 0, 0
    # accent bar
    bar = Image.new("RGB", (5 * s, 74 * s), 0)
    bd = ImageDraw.Draw(bar)
    for yy in range(74 * s):
        p = yy / max(1, 74 * s - 1)
        col = tuple(int(lerp(TEAL[i], MAGENTA[i], p)) for i in range(3))
        bd.line([(0, yy), (5 * s, yy)], fill=col)
    im.alpha_composite(bar.convert("RGBA"), (x, y + 18 * s))

    kx = x + 26 * s
    draw_tracked(d, (kx, y), cap.kicker.upper(), font(FONT_BOLD, 19 * s), TEAL, 2.4 * s)
    d.text((kx, y + 30 * s), cap.title, font=font(FONT_BOLD, 54 * s), fill=INK)
    d.text((kx, y + 102 * s), cap.sub, font=font(FONT_REG, 27 * s), fill=MUTED)
    im = im.resize((w, h), Image.LANCZOS)
    return im


_caption_cache: dict[tuple, Image.Image] = {}


def caption_layer(cap: Caption) -> Image.Image:
    key = (cap.kicker, cap.title, cap.sub)
    if key not in _caption_cache:
        _caption_cache[key] = render_caption(cap)
    return _caption_cache[key]


def paste_caption(base: Image.Image, cap: Caption, local: float):
    x0 = 96
    y0 = 892
    fade_in, fade_out = 0.38, 0.28
    a = 1.0
    if local < cap.start:
        a = 0.0
    elif local < cap.start + fade_in:
        a = smooth((local - cap.start) / fade_in)
    elif local > cap.end - fade_out:
        a = 1.0 - smooth((local - (cap.end - fade_out)) / fade_out)
    if local >= cap.end:
        a = 0.0
    if a <= 0:
        return
    layer = caption_layer(cap)
    dy = int((1.0 - a) * 16)
    if a < 0.999:
        layer = layer.copy()
        alpha = layer.getchannel("A").point(lambda v: int(v * a))
        layer.putalpha(alpha)
    base.alpha_composite(layer, (x0, y0 + dy))


# --------------------------------------------------------------------------
# background
# --------------------------------------------------------------------------

def make_background_base(scale: int = 4):
    w, h = W // scale, H // scale
    top = np.array([7, 9, 16], dtype=np.float32)
    bottom = np.array([12, 16, 30], dtype=np.float32)
    arr = np.zeros((h, w, 3), dtype=np.float32)
    for i in range(3):
        arr[:, :, i] = np.linspace(top[i], bottom[i], h)[:, None]
    yy, xx = np.mgrid[0:h, 0:w]
    vign = 1.0 - 0.55 * (((xx - w / 2) / (w / 2)) ** 2 + ((yy - h / 2) / (h / 2)) ** 2)
    arr *= np.clip(vign, 0.25, 1.0)[..., None]
    return arr


BG_BASE = make_background_base()
BG_BLOBS = [
    # (colour, amplitude, base x, base y, radius x, radius y, speed, phase)
    ((0.22, 0.80, 0.78), 0.55, 0.22, 0.30, 0.36, 0.42, 0.11, 0.0),
    ((0.72, 0.30, 0.86), 0.50, 0.80, 0.38, 0.34, 0.40, -0.08, 1.7),
    ((0.18, 0.38, 0.95), 0.42, 0.62, 0.78, 0.42, 0.34, 0.07, 3.1),
    ((0.95, 0.48, 0.28), 0.18, 0.10, 0.85, 0.30, 0.22, -0.05, 4.6),
]

_VIGNETTE_FULL = None


def vignette_full() -> np.ndarray:
    global _VIGNETTE_FULL
    if _VIGNETTE_FULL is None:
        yy, xx = np.mgrid[0:H, 0:W]
        v = 1.0 - 0.30 * (((xx - W / 2) / (W / 2)) ** 2 + ((yy - H / 2) / (H / 2)) ** 2)
        _VIGNETTE_FULL = np.clip(v, 0.45, 1.0).astype(np.float32)
    return _VIGNETTE_FULL


_GRAIN = None


def grain() -> np.ndarray:
    global _GRAIN
    if _GRAIN is None:
        rng = np.random.default_rng(7)
        _GRAIN = rng.normal(0, 3.2, (H, W, 1)).astype(np.float32)
    return _GRAIN


def background(t: float) -> Image.Image:
    h, w = BG_BASE.shape[:2]
    yy, xx = np.mgrid[0:h, 0:w]
    arr = BG_BASE.copy()
    for col, amp, bx, by, rx, ry, spd, ph in BG_BLOBS:
        cx = (bx + 0.05 * math.sin(t * spd * 2 * math.pi + ph)) * w
        cy = (by + 0.05 * math.cos(t * spd * 2 * math.pi + ph * 1.3)) * h
        g = np.exp(-((((xx - cx) / (rx * w)) ** 2 + ((yy - cy) / (ry * h)) ** 2) * 2.2))
        c = np.array(col, dtype=np.float32) * 255
        arr = 1.0 - (1.0 - arr / 255.0) * (1.0 - (c[None, None, :] / 255.0) * (g[..., None] * amp))
        arr *= 255.0
    img = Image.fromarray(np.clip(arr, 0, 255).astype(np.uint8), "RGB").resize((W, H), Image.BILINEAR)
    a = np.asarray(img, dtype=np.float32)
    a *= vignette_full()[..., None]
    off = int(t * 9) % H
    a += np.roll(grain(), off, axis=0)
    return Image.fromarray(np.clip(a, 0, 255).astype(np.uint8), "RGB")


# --------------------------------------------------------------------------
# particles
# --------------------------------------------------------------------------

def _particles():
    rng = random.Random(12)
    out = []
    for i in range(34):
        out.append((
            rng.uniform(0, W), rng.uniform(0, H), rng.uniform(0.8, 3.2),
            rng.uniform(0.15, 0.55), rng.uniform(0, 6.28), rng.uniform(6, 20),
            rng.uniform(10, 46), rng.choice([TEAL, MAGENTA, (220, 230, 255)]),
        ))
    return out


PARTS = _particles()


def draw_particles(base: Image.Image, t: float, front: bool = False):
    layer = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(layer)
    for i, (x, y, sz, a, ph, spd, drift, col) in enumerate(PARTS):
        is_front = (i % 5 == 0)
        if is_front != front:
            continue
        yy = (y - t * spd) % (H + 120) - 60
        xx = x + math.sin(t * 0.35 + ph) * drift
        alpha = int(255 * a * (0.45 if front else 1.0))
        s = sz * 2.4
        pts = [(xx, yy - s), (xx + s * 0.75, yy), (xx, yy + s), (xx - s * 0.75, yy)]
        d.polygon(pts, fill=col + (max(4, alpha // 6),), outline=col + (alpha,))
    base.alpha_composite(layer)


# --------------------------------------------------------------------------
# cards (intro / outro)
# --------------------------------------------------------------------------

def card_base(size, radius=28) -> Image.Image:
    w, h = size
    fill = diagonal_gradient((w, h), (18, 28, 48), (42, 22, 52)).convert("RGBA")
    mask = rounded_mask((w, h), radius)
    card = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    card.paste(fill, (0, 0), mask)
    # top sheen and border
    d = ImageDraw.Draw(card)
    d.rounded_rectangle([0, 0, w - 1, h - 1], radius=radius, outline=(255, 255, 255, 40), width=2)
    sheen = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    sd = ImageDraw.Draw(sheen)
    for yy in range(h // 3):
        a = int(15 * (1.0 - yy / (h / 3)) ** 2)
        sd.line([(0, yy), (w, yy)], fill=(255, 255, 255, a))
    card.alpha_composite(Image.composite(sheen, Image.new("RGBA", (w, h), (0, 0, 0, 0)), mask))
    return card


def shadow_for(size, radius, margin, opacity=150, blur=34, offset=(0, 18)):
    w, h = size
    sw, sh = w + margin * 2, h + margin * 2
    m = Image.new("L", (sw, sh), 0)
    d = ImageDraw.Draw(m)
    d.rounded_rectangle(
        [margin, margin + offset[1], margin + w, margin + h + offset[1]],
        radius=radius, fill=opacity,
    )
    m = m.filter(ImageFilter.GaussianBlur(blur))
    layer = Image.new("RGBA", (sw, sh), (0, 0, 0, 0))
    layer.putalpha(m)
    return layer


def make_intro_card() -> Image.Image:
    s = 2
    w, h = 1420, 744
    card = card_base((w * s, h * s), radius=30 * s)
    d = ImageDraw.Draw(card)

    draw_tracked(d, (90 * s, 76 * s), "WINDOWS 10 / 11", font(FONT_BOLD, 23 * s), MUTED, 4.2 * s)
    d.text((84 * s, 136 * s), "GLASS", font=font(FONT_BOLD, 196 * s), fill=(255, 255, 255, 245))
    d.text((84 * s, 330 * s), "PLATFORM", font=font(FONT_BOLD, 196 * s), fill=INK)

    bar = diagonal_gradient((520 * s, 4 * s), TEAL, MAGENTA).convert("RGBA")
    card.alpha_composite(bar, (90 * s, 572 * s))
    d.text((90 * s, 600 * s), "Стекло для всего окна", font=font(FONT_REG, 43 * s), fill=INK)
    draw_tracked(d, (90 * s, 676 * s), "GNU GPL V3  ·  OPEN SOURCE", font(FONT_BOLD, 19 * s), DIM, 3.4 * s)

    card = card.resize((w, h), Image.LANCZOS)
    margin = 54
    out = Image.new("RGBA", (w + margin * 2, h + margin * 2), (0, 0, 0, 0))
    out.alpha_composite(shadow_for((w, h), 30, margin, opacity=165, blur=38), (0, 0))
    out.alpha_composite(card, (margin, margin))
    return out


def make_outro_card() -> Image.Image:
    s = 2
    w, h = 1220, 604
    card = card_base((w * s, h * s), radius=28 * s)
    d = ImageDraw.Draw(card)
    f = font(FONT_BOLD, 28 * s)
    title = "GLASS PLATFORM"
    tw = tracked_width(d, title, f, 6 * s)
    draw_tracked(d, ((w * s - tw) / 2, 66 * s), title, f, INK, 6 * s)

    bar = diagonal_gradient((300 * s, 4 * s), TEAL, MAGENTA).convert("RGBA")
    card.alpha_composite(bar, ((w * s - 300 * s) // 2, 120 * s))

    f = font(FONT_BOLD, 94 * s)
    site = "glass-platform.ru"
    tw = d.textlength(site, font=f)
    d.text(((w * s - tw) / 2, 176 * s), site, font=f, fill=(255, 255, 255))

    f = font(FONT_REG, 29 * s)
    gh = "github.com/musicstashall/GlassPlatform"
    tw = d.textlength(gh, font=f)
    d.text(((w * s - tw) / 2, 326 * s), gh, font=f, fill=MUTED)

    f = font(FONT_BOLD, 19 * s)
    lic = "GNU GPL V3   ·   WINDOWS 10 / 11"
    tw = tracked_width(d, lic, f, 3.2 * s)
    draw_tracked(d, ((w * s - tw) / 2, 404 * s), lic, f, DIM, 3.2 * s)

    card = card.resize((w, h), Image.LANCZOS)
    margin = 50
    out = Image.new("RGBA", (w + margin * 2, h + margin * 2), (0, 0, 0, 0))
    out.alpha_composite(shadow_for((w, h), 28, margin, opacity=165, blur=36), (0, 0))
    out.alpha_composite(card, (margin, margin))
    return out


INTRO_CARD = None
OUTRO_CARD = None


# --------------------------------------------------------------------------
# plate rendering
# --------------------------------------------------------------------------

@dataclass
class Plate:
    card: Image.Image
    plate_rect: tuple[int, int, int, int]

    @property
    def size(self):
        l, t, r, b = self.plate_rect
        return (r - l, b - t)


def build_plate(im: Image.Image, pw: int, ph: int, radius: int, margin: int,
                sweep_p: float | None) -> Plate:
    im = im.resize((pw, ph), Image.LANCZOS)
    im = ImageEnhance.Contrast(im).enhance(1.045)
    im = ImageEnhance.Color(im).enhance(1.04)
    im = im.filter(ImageFilter.UnsharpMask(radius=1.6, percent=58, threshold=2))

    if sweep_p is not None:
        arr = np.asarray(im, dtype=np.float32)
        hh, ww = arr.shape[:2]
        yy, xx = np.mgrid[0:hh, 0:ww]
        dd = xx / ww * 0.78 + yy / hh * 0.22
        center = -0.15 + 1.35 * sweep_p
        band = np.exp(-(((dd - center) / 0.13) ** 2))
        arr = arr + band[..., None] * 235.0 * 0.20
        im = Image.fromarray(np.clip(arr, 0, 255).astype(np.uint8), "RGB")

    mask = rounded_mask((pw, ph), radius)
    rgba = im.convert("RGBA")
    rgba.putalpha(mask)

    cw, ch = pw + margin * 2, ph + margin * 2
    card = Image.new("RGBA", (cw, ch), (0, 0, 0, 0))
    card.alpha_composite(shadow_for((pw, ph), radius, margin, opacity=170, blur=32, offset=(0, 16)), (0, 0))
    card.alpha_composite(rgba, (margin, margin))

    d = ImageDraw.Draw(card)
    d.rounded_rectangle(
        [margin, margin, margin + pw - 1, margin + ph - 1],
        radius=radius, outline=(255, 255, 255, 42), width=2,
    )
    # inner top highlight
    d.line([(margin + radius, margin + 1), (margin + pw - radius, margin + 1)],
           fill=(255, 255, 255, 55), width=1)
    return Plate(card, (margin, margin, margin + pw, margin + ph))


_FOCUS_MASK: dict[tuple[int, int], Image.Image] = {}


def focus_mask(size):
    if size not in _FOCUS_MASK:
        w, h = size
        yy, xx = np.mgrid[0:h, 0:w]
        d = np.sqrt(((xx - w * 0.48) / (w * 0.62)) ** 2 + ((yy - h * 0.46) / (h * 0.66)) ** 2)
        m = np.clip((1.15 - d) / 0.55, 0, 1)
        m = (m * 255).astype(np.uint8)
        _FOCUS_MASK[size] = Image.fromarray(m, "L").filter(ImageFilter.GaussianBlur(8))
    return _FOCUS_MASK[size]


def apply_macro_blur(im: Image.Image, amount: float) -> Image.Image:
    if amount <= 0.01:
        return im
    blurred = im.filter(ImageFilter.GaussianBlur(2.6 * amount))
    return Image.composite(im, blurred, focus_mask(im.size))


def plate_for_shot(shot: Shot, t: float, sources: Sources) -> Plate:
    local = shot.local(t)
    frame = shot.source_frame(t, sources)
    crop = shot.crop0
    if shot.crop1 is not None and shot.zoom_at is not None:
        p = ease_out((local - shot.zoom_at) / max(0.01, shot.zoom_len))
        crop = lerp_rect(shot.crop0, shot.crop1, p)
    l, tp, w, h = crop
    frame = frame.crop((int(round(l)), int(round(tp)), int(round(l + w)), int(round(tp + h))))

    sweep = None
    if shot.sweep and local < 0.85:
        sweep = local / 0.85
    if shot.zoom_at is not None:
        zp = (local - shot.zoom_at) / max(0.01, shot.zoom_len)
        if 0.0 < zp < 1.0:
            sweep = max(sweep or 0.0, 1.0 - abs(zp - 0.35)) if sweep is not None else None
    radius = shot.radius
    margin = 54 if shot.plate_w > 1000 else 34
    plate = build_plate(frame, shot.plate_w, shot.plate_h, radius, margin, sweep)

    if shot.macro_blur and shot.zoom_at is not None:
        p = (local - shot.zoom_at) / max(0.01, shot.zoom_len)
        if p > 0.35:
            plate.card = apply_macro_blur(plate.card, smooth((p - 0.35) / 0.65))
    return plate


# --------------------------------------------------------------------------
# camera
# --------------------------------------------------------------------------

def camera_for_shot(shot: Shot, t: float):
    local = shot.local(t)
    dur = shot.end - shot.start
    p = ease_out(local / max(0.01, min(1.4, dur * 0.55)))
    breathe = 0.9 * math.sin(local * 0.7 + 0.4) + 0.5 * math.sin(local * 1.31 + 1.7)

    if shot.name == "intro":
        yaw = -24 * (1 - p)
        pitch = 7 * (1 - p)
        roll = -2.2 * (1 - p)
        center = (960, 540)
    elif shot.name == "explorer":
        yaw = -13 * (1 - p) + 1.1 * breathe
        pitch = 4.5 * (1 - p) + 0.5 * breathe
        roll = -1.2 * (1 - p)
        center = (960, 540)
        if shot.zoom_at is not None and local > shot.zoom_at:
            zp = ease_out((local - shot.zoom_at) / shot.zoom_len)
            yaw = lerp(yaw, 7.0, zp * 0.65)
            pitch = lerp(pitch, -2.2, zp * 0.65)
            center = (lerp(960, 930, zp), lerp(540, 520, zp))
    elif shot.name == "start":
        yaw = 19 * (1 - p) + 0.8 * breathe
        pitch = -5 * (1 - p)
        roll = 1.4 * (1 - p)
        center = (960, 530)
    elif shot.name == "taskbar":
        yaw = -9 * (1 - p) + 0.8 * breathe
        pitch = 4.0 * (1 - p)
        roll = 0.0
        center = (960, 650)
    elif shot.name == "settings":
        yaw = 13 * (1 - p) + 0.8 * breathe
        pitch = -3.2 * (1 - p)
        roll = 0.7 * (1 - p)
        center = (960, 520)
    elif shot.name == "detail":
        yaw = -11 * (1 - p) + 0.8 * breathe
        pitch = 5.5 * (1 - p)
        roll = -1.0 * (1 - p)
        center = (960, 500)
    elif shot.name == "processes":
        yaw = -14 * (1 - p) + 0.9 * breathe
        pitch = 4.0 * (1 - p)
        roll = -0.8 * (1 - p)
        center = (960, 540)
        if shot.zoom_at is not None and local > shot.zoom_at:
            zp = ease_out((local - shot.zoom_at) / shot.zoom_len)
            yaw = lerp(yaw, 5.5, zp * 0.7)
            pitch = lerp(pitch, -2.0, zp * 0.7)
            center = (lerp(960, 975, zp), lerp(540, 530, zp))
    elif shot.name == "outro":
        yaw = 10 * (1 - p)
        pitch = -3 * (1 - p)
        roll = 0.8 * (1 - p)
        center = (960, 540)
    else:
        yaw = pitch = roll = 0
        center = (960, 540)

    return yaw, pitch, roll, center


# --------------------------------------------------------------------------
# frame assembly
# --------------------------------------------------------------------------

BOTTOM_SCRIM = None


def bottom_scrim():
    global BOTTOM_SCRIM
    if BOTTOM_SCRIM is None:
        a = np.zeros((H, W, 4), dtype=np.uint8)
        for y in range(760, H):
            p = (y - 760) / (H - 760)
            a[y, :, 3] = int(170 * (p ** 1.6))
        a[:, :, 0:3] = 0
        BOTTOM_SCRIM = Image.fromarray(a, "RGBA")
    return BOTTOM_SCRIM


FLASH = None


def flash_layer():
    global FLASH
    if FLASH is None:
        yy, xx = np.mgrid[0:H, 0:W]
        d = np.sqrt(((xx - W / 2) / (W * 0.55)) ** 2 + ((yy - H / 2) / (H * 0.65)) ** 2)
        g = np.clip(1.0 - d, 0, 1) ** 1.5
        arr = np.zeros((H, W, 4), dtype=np.uint8)
        arr[:, :, 0] = 235
        arr[:, :, 1] = 250
        arr[:, :, 2] = 255
        arr[:, :, 3] = (g * 255).astype(np.uint8)
        FLASH = Image.fromarray(arr, "RGBA")
    return FLASH


CUTS = [2.0, 5.4, 7.0, 8.4, 12.4, 13.6, 17.4]


def flash_strength(t: float) -> float:
    v = 0.0
    for i, c in enumerate(CUTS):
        dt = t - c
        if -0.03 <= dt <= 0.30:
            amp = 0.62 if c in (8.4, 13.2) else 0.38
            if i == 0:
                amp = 0.55
            v = max(v, amp * max(0.0, 1.0 - dt / 0.30))
    return v


def find_shot(t: float) -> Shot:
    for s in SHOTS:
        if s.start <= t < s.end:
            return s
    return SHOTS[-1]


def render_frame(t: float, sources: Sources) -> Image.Image:
    shot = find_shot(t)
    bg = background(t).convert("RGBA")
    draw_particles(bg, t, front=False)

    if shot.name in ("intro", "outro"):
        plate = None
        card = INTRO_CARD if shot.name == "intro" else OUTRO_CARD
        yaw, pitch, roll, center = camera_for_shot(shot, t)
        margin = 54 if shot.name == "intro" else 50
        pw, ph = (card.width - margin * 2, card.height - margin * 2)
        push = 1.0 + 0.025 * smooth(shot.local(t) / (shot.end - shot.start))
        quad, _, _ = project_card(
            card.width, card.height,
            (margin, margin, margin + pw, margin + ph),
            yaw, pitch, roll, shot.target_w * push, center,
        )
        warped = warp_card(card, quad)
        bg.alpha_composite(warped)
    else:
        plate = plate_for_shot(shot, t, sources)
        yaw, pitch, roll, center = camera_for_shot(shot, t)
        push = 1.0 + 0.045 * smooth(shot.local(t) / (shot.end - shot.start))
        quad, _, _ = project_card(
            plate.card.width, plate.card.height,
            plate.plate_rect, yaw, pitch, roll, shot.target_w * push, center,
        )
        warped = warp_card(plate.card, quad)
        bg.alpha_composite(warped)

    draw_particles(bg, t, front=True)
    bg.alpha_composite(bottom_scrim(), (0, 0))

    for cap in shot.captions:
        paste_caption(bg, cap, shot.local(t))

    f = flash_strength(t)
    if f > 0:
        fl = flash_layer().copy()
        fl.putalpha(fl.getchannel("A").point(lambda v: int(v * f)))
        bg.alpha_composite(fl, (0, 0))

    if shot.name == "outro":
        p = shot.local(t) / (shot.end - shot.start)
        fade = max(0.0, min(1.0, (p - 0.78) / 0.22))
        if fade > 0:
            black = Image.new("RGBA", (W, H), (4, 5, 9, int(255 * fade)))
            bg = Image.alpha_composite(bg, black)

    return bg.convert("RGB")


# --------------------------------------------------------------------------
# audio
# --------------------------------------------------------------------------

def build_audio(path: str, duration: float):
    sr = 48000
    ambient = os.path.join(HERE, "assets", "ambient.wav")
    if os.path.exists(ambient):
        with wave.open(ambient, "rb") as wf:
            n = wf.getnframes()
            data = np.frombuffer(wf.readframes(n), dtype=np.int16).astype(np.float32) / 32768.0
            ch = wf.getnchannels()
        data = data.reshape(-1, ch)
        if ch == 1:
            data = np.repeat(data, 2, axis=1)
        data = data[:, :2]
    else:
        data = np.zeros((1, 2), dtype=np.float32)

    need = int(duration * sr)
    if len(data) < need:
        reps = int(math.ceil(need / len(data)))
        data = np.tile(data, (reps, 1))
    data = data[:need].copy()
    data *= 0.40

    rng = np.random.default_rng(21)
    # gentle low-passed whooshes on the cuts
    for i, c in enumerate([2.0, 5.4, 8.4, 13.2, 17.4]):
        ln = int(0.55 * sr)
        start = int((c - 0.28) * sr)
        if start < 0:
            continue
        noise = rng.normal(0, 1, (ln, 2)).astype(np.float32)
        # one-pole low pass
        alpha = 0.06
        for k in range(1, ln):
            noise[k] = noise[k - 1] + alpha * (noise[k] - noise[k - 1])
        env = np.sin(np.linspace(0, math.pi, ln)) ** 2
        whoosh = noise * env[:, None] * 0.022
        whoosh[:, 0] *= 0.9 if i % 2 else 1.0
        end = min(need, start + ln)
        data[start:end] += whoosh[: end - start]

    # sub hit at the start and before the outro
    for c in (0.35, 17.5):
        ln = int(1.1 * sr)
        start = int(c * sr)
        t = np.arange(ln) / sr
        env = np.exp(-t * 3.6)
        hit = np.sin(2 * math.pi * 48 * t) * env * 0.05
        end = min(need, start + ln)
        data[start:end] += hit[: end - start, None]

    # fades
    fi, fo = int(0.7 * sr), int(1.1 * sr)
    data[:fi] *= np.linspace(0, 1, fi)[:, None]
    data[-fo:] *= np.linspace(1, 0, fo)[:, None]

    peak = float(np.max(np.abs(data)))
    if peak > 0:
        data *= 0.32 / peak

    with wave.open(path, "wb") as wf:
        wf.setnchannels(2)
        wf.setsampwidth(2)
        wf.setframerate(sr)
        wf.writeframes((np.clip(data, -1, 1) * 32767).astype(np.int16).tobytes())


# --------------------------------------------------------------------------
# main
# --------------------------------------------------------------------------

def main(argv: Iterable[str] | None = None):
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--source-dir", default=os.path.join(HERE, "input"))
    ap.add_argument("--cache", default=os.path.join(HERE, "render", "cache"))
    ap.add_argument("--out", default=os.path.join(HERE, "render", "glass-platform-promo.mp4"))
    ap.add_argument("--preview", default="", help="comma separated timestamps for PNG stills")
    ap.add_argument("--from", dest="t_from", type=float, default=0.0)
    ap.add_argument("--to", dest="t_to", type=float, default=DURATION)
    args = ap.parse_args(list(argv) if argv is not None else None)

    global INTRO_CARD, OUTRO_CARD
    INTRO_CARD = make_intro_card()
    OUTRO_CARD = make_outro_card()

    os.makedirs(args.cache, exist_ok=True)
    os.makedirs(os.path.dirname(os.path.abspath(args.out)), exist_ok=True)

    sources = Sources(args.source_dir, args.cache)
    for shot in SHOTS:
        if shot.source is not None:
            shot._ensure(sources)

    if args.preview:
        times = [float(x) for x in args.preview.split(",") if x.strip()]
        for t in times:
            im = render_frame(t, sources)
            p = os.path.join(os.path.dirname(os.path.abspath(args.out)), f"preview-{t:05.2f}.png")
            im.save(p)
            print(p)
        return

    audio = os.path.join(os.path.dirname(os.path.abspath(args.out)), "audio.wav")
    build_audio(audio, DURATION)

    ff = ffmpeg_bin()
    cmd = [
        ff, "-hide_banner", "-loglevel", "error", "-y",
        "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", f"{W}x{H}", "-r", str(FPS), "-i", "-",
        "-ss", f"{args.t_from:.3f}", "-i", audio,
        "-t", f"{args.t_to - args.t_from:.3f}",
        "-c:v", "libx264", "-preset", "slow", "-crf", "17",
        "-pix_fmt", "yuv420p", "-profile:v", "high", "-level", "4.2",
        "-x264-params", "keyint=60:min-keyint=30",
        "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart",
        "-shortest", args.out,
    ]
    proc = subprocess.Popen(cmd, stdin=subprocess.PIPE)
    assert proc.stdin is not None
    n0 = int(round(args.t_from * FPS))
    n1 = int(round(args.t_to * FPS))
    try:
        for i in range(n0, n1):
            t = i / FPS
            im = render_frame(t, sources)
            proc.stdin.write(im.tobytes())
            if i % 30 == 0:
                print(f"  {t:5.2f} / {args.t_to:.2f} s", flush=True)
    finally:
        proc.stdin.close()
        code = proc.wait()
    if code != 0:
        raise SystemExit(f"ffmpeg exited with {code}")
    print(args.out)


if __name__ == "__main__":
    main()
