#!/usr/bin/env python3
"""Render title cards, lower thirds and the ambient bed for the Glass Platform promo.

Requires: Pillow, numpy.
    python3 -m venv .venv
    .venv/bin/pip install pillow numpy
    .venv/bin/python docs/promo/video/render_assets.py

Outputs go to docs/promo/video/assets/.
"""

from __future__ import annotations

import os
import wave

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

W, H = 1920, 1080
HERE = os.path.dirname(os.path.abspath(__file__))
ASSETS = os.path.join(HERE, "assets")

FONT_BOLD_CANDIDATES = [
    "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
    "C:/Windows/Fonts/segoeuib.ttf",
    "C:/Windows/Fonts/arialbd.ttf",
]
FONT_REG_CANDIDATES = [
    "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
    "C:/Windows/Fonts/segoeui.ttf",
    "C:/Windows/Fonts/arial.ttf",
]


def _pick_font(paths: list[str]) -> str:
    for path in paths:
        if os.path.isfile(path):
            return path
    return paths[0]


FONT_BOLD_PATH = _pick_font(FONT_BOLD_CANDIDATES)
FONT_REG_PATH = _pick_font(FONT_REG_CANDIDATES)

TEAL = (89, 224, 208)
MAGENTA = (216, 107, 240)
AMBER = (255, 180, 92)
TEXT = (238, 243, 251)
MUTED = (154, 170, 193)
DIM = (110, 125, 148)


def font(size: int, bold: bool = False) -> ImageFont.FreeTypeFont:
    path = FONT_BOLD_PATH if bold else FONT_REG_PATH
    return ImageFont.truetype(path, size)


def vgrad(w: int, h: int, top: tuple[int, int, int], bottom: tuple[int, int, int]) -> Image.Image:
    strip = Image.new("RGB", (1, h))
    px = strip.load()
    for y in range(h):
        t = y / max(1, h - 1)
        px[0, y] = tuple(int(top[i] + (bottom[i] - top[i]) * t) for i in range(3))
    return strip.resize((w, h), Image.BILINEAR)


def make_bg(seed: int) -> Image.Image:
    base = vgrad(W, H, (7, 9, 16), (12, 16, 28)).convert("RGBA")
    layer = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(layer)
    blobs = [
        (-180, 120, 620, 520, (30, 150, 190), 120),
        (1560, 60, 640, 520, (190, 60, 160), 105),
        (300, 980, 720, 420, (40, 90, 190), 95),
        (1500, 900, 620, 460, (230, 120, 50), 80),
        (900, 480, 520, 380, (90, 40, 160), 65),
    ]
    rng = np.random.default_rng(seed)
    for cx, cy, rx, ry, color, alpha in blobs:
        jx = int(rng.integers(-40, 40))
        jy = int(rng.integers(-40, 40))
        d.ellipse([cx - rx + jx, cy - ry + jy, cx + rx + jx, cy + ry + jy], fill=color + (alpha,))
    layer = layer.filter(ImageFilter.GaussianBlur(170))
    base = Image.alpha_composite(base, layer)

    # Vignette.
    mask = Image.new("L", (W, H), 0)
    ImageDraw.Draw(mask).ellipse([-W * 0.15, -H * 0.25, W * 1.15, H * 1.25], fill=255)
    mask = mask.filter(ImageFilter.GaussianBlur(320))
    inv = Image.eval(mask, lambda v: 255 - v).point(lambda v: int(v * 0.55))
    shade = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    shade.putalpha(inv)
    return Image.alpha_composite(base, shade)


def rounded_mask(w: int, h: int, radius: int) -> Image.Image:
    mask = Image.new("L", (w, h), 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, w - 1, h - 1], radius=radius, fill=255)
    return mask


def frost_panel(base: Image.Image, box: tuple[int, int, int, int], radius: int = 34, blur: int = 20) -> Image.Image:
    x0, y0, x1, y1 = box
    w, h = x1 - x0, y1 - y0
    crop = base.crop(box).filter(ImageFilter.GaussianBlur(blur))
    mask = rounded_mask(w, h, radius)

    panel = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    panel.paste(crop, (0, 0), mask)

    tint = Image.new("RGBA", (w, h), (255, 255, 255, 20))
    tint.putalpha(mask.point(lambda v: int(v * 20 / 255)))
    panel = Image.alpha_composite(panel, tint)

    # Soft top highlight and edge.
    d = ImageDraw.Draw(panel)
    d.rounded_rectangle([0, 0, w - 1, h - 1], radius=radius, outline=(255, 255, 255, 52), width=2)
    d.line([(radius, 2), (w - radius, 2)], fill=(255, 255, 255, 70), width=1)

    shadow = Image.new("RGBA", (w + 120, h + 120), (0, 0, 0, 0))
    sd = ImageDraw.Draw(shadow)
    sd.rounded_rectangle([60, 70, w + 60, h + 70], radius=radius + 10, fill=(0, 0, 0, 120))
    shadow = shadow.filter(ImageFilter.GaussianBlur(45))
    base.alpha_composite(shadow, (x0 - 60, y0 - 60))
    base.alpha_composite(panel, (x0, y0))
    return base


def draw_tracked(d: ImageDraw.ImageDraw, xy: tuple[int, int], s: str, f: ImageFont.FreeTypeFont,
                 fill: tuple[int, int, int, int] | tuple[int, int, int], tracking: float = 0) -> None:
    x, y = xy
    for ch in s:
        d.text((x, y), ch, font=f, fill=fill)
        x += d.textlength(ch, font=f) + tracking


def tracked_width(d: ImageDraw.ImageDraw, s: str, f: ImageFont.FreeTypeFont, tracking: float = 0) -> float:
    return sum(d.textlength(ch, font=f) for ch in s) + tracking * max(0, len(s) - 1)


def accent_line(d: ImageDraw.ImageDraw, x: int, y: int, w: int, h: int = 3) -> None:
    for i in range(w):
        t = i / max(1, w - 1)
        color = tuple(int(TEAL[j] + (MAGENTA[j] - TEAL[j]) * t) for j in range(3))
        d.line([(x + i, y), (x + i, y + h)], fill=color + (255,))


def intro() -> Image.Image:
    img = make_bg(1)
    frost_panel(img, (110, 150, 1810, 930))
    d = ImageDraw.Draw(img)

    draw_tracked(d, (214, 252), "WINDOWS 10 / 11", font(28), (143, 166, 198, 255), 9)
    draw_tracked(d, (204, 310), "GLASS", font(184, True), TEXT + (255,), -2)
    draw_tracked(d, (204, 486), "PLATFORM", font(184, True), TEXT + (255,), -2)
    accent_line(d, 214, 700, 640, 4)
    d.text((214, 736), "Стекло для всего окна", font=font(46), fill=(214, 225, 240, 255))
    draw_tracked(d, (1516, 858), "GNU GPL v3", font(23), DIM + (255,), 3)
    return img.convert("RGB")


def outro() -> Image.Image:
    img = make_bg(7)
    frost_panel(img, (230, 230, 1690, 850))
    d = ImageDraw.Draw(img)

    word = "GLASS PLATFORM"
    f_word = font(58, True)
    tw = tracked_width(d, word, f_word, 4)
    draw_tracked(d, (int((W - tw) / 2), 322), word, f_word, (206, 218, 235, 255), 4)

    accent_line(d, int(W / 2 - 190), 424, 380, 3)

    site = "glass-platform.ru"
    f_site = font(96, True)
    sw = d.textlength(site, font=f_site)
    d.text(((W - sw) / 2, 476), site, font=f_site, fill=TEXT + (255,))

    repo = "github.com/musicstashall/GlassPlatform"
    f_repo = font(30)
    rw = d.textlength(repo, font=f_repo)
    d.text(((W - rw) / 2, 636), repo, font=f_repo, fill=(178, 194, 216, 255))

    foot = "GNU GPL v3  ·  Windows 10 / 11"
    f_foot = font(25)
    fw = d.textlength(foot, font=f_foot)
    d.text(((W - fw) / 2, 694), foot, font=f_foot, fill=DIM + (255,))
    return img.convert("RGB")


CAPTIONS = [
    ("01", "ОКНО ЦЕЛИКОМ", "рамка, фон, контролы и текст"),
    ("02", "МЕНЮ И ПОДСКАЗКИ", "единый стиль без исключений"),
    ("03", "ПАНЕЛЬ ЗАДАЧ И «ПУСК»", "Windows 11"),
    ("04", "GLASSSETTINGS", "настройка в реальном времени"),
]


def caption(index: int, title: str, subtitle: str) -> Image.Image:
    img = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    f_index = font(22, True)
    f_title = font(40, True)
    f_sub = font(26)

    title_w = d.textlength(title, font=f_title)
    sub_w = d.textlength(subtitle, font=f_sub)
    panel_w = int(max(title_w, sub_w) + 190)
    x0, y0 = 96, 842
    x1, y1 = x0 + panel_w, y0 + 150
    radius = 26

    panel = Image.new("RGBA", (panel_w, 150), (0, 0, 0, 0))
    pd = ImageDraw.Draw(panel)
    pd.rounded_rectangle([0, 0, panel_w - 1, 149], radius=radius, fill=(8, 12, 20, 208))
    pd.rounded_rectangle([0, 0, panel_w - 1, 149], radius=radius, outline=(255, 255, 255, 38), width=1)
    img.alpha_composite(panel, (x0, y0))

    # Accent bar, clipped by the panel's rounded corners.
    bar = Image.new("RGBA", (panel_w, 150), (0, 0, 0, 0))
    bd = ImageDraw.Draw(bar)
    for y in range(150):
        t = y / 149
        color = tuple(int(TEAL[j] + (MAGENTA[j] - TEAL[j]) * t) for j in range(3))
        bd.line([(0, y), (5, y)], fill=color + (255,))
    bar.putalpha(rounded_mask(panel_w, 150, radius))
    img.alpha_composite(bar, (x0, y0))

    d = ImageDraw.Draw(img)
    d.text((x0 + 34, y0 + 30), index, font=f_index, fill=TEAL + (255,))
    d.text((x0 + 92, y0 + 22), title, font=f_title, fill=TEXT + (255,))
    d.text((x0 + 92, y0 + 82), subtitle, font=f_sub, fill=(178, 194, 216, 255))
    return img


def ambient(path: str, seconds: float = 22.0) -> None:
    sr = 48000
    n = int(sr * seconds)
    t = np.arange(n, dtype=np.float64) / sr

    # Chord bed: Am9 -> Fmaj7 -> Cmaj9 -> G6.
    chords = [
        [110.00, 130.81, 164.81, 196.00],
        [87.31, 110.00, 130.81, 164.81],
        [130.81, 164.81, 196.00, 246.94],
        [98.00, 123.47, 146.83, 164.81],
    ]
    seg = seconds / len(chords)
    left = np.zeros(n)
    right = np.zeros(n)

    for ci, notes in enumerate(chords):
        start = ci * seg
        end = min(seconds, start + seg + 1.6)
        env = np.zeros(n)
        a = int(start * sr)
        b = int(end * sr)
        if b <= a:
            continue
        tt = np.arange(b - a) / sr
        attack = 1.8
        release = 1.8
        e = np.ones_like(tt)
        ai = int(attack * sr)
        ri = int(release * sr)
        if ai > 0:
            e[:min(ai, len(e))] = np.linspace(0, 1, min(ai, len(e)))
        if ri > 0:
            e[-min(ri, len(e)):] *= np.linspace(1, 0, min(ri, len(e)))
        env[a:b] = e

        for f in notes:
            for detune, out in ((-0.0007, left), (0.0007, right)):
                w = 2 * np.pi * f * (1 + detune)
                phase = (ci * 1.7 + f / 1000.0) % (2 * np.pi)
                sig = (
                    np.sin(w * t + phase)
                    + 0.28 * np.sin(2 * w * t + phase * 0.5)
                    + 0.10 * np.sin(3 * w * t + phase * 0.25)
                )
                lfo = 0.85 + 0.15 * np.sin(2 * np.pi * 0.045 * t + ci)
                out += sig * env * lfo * (0.22 / len(notes))

    # Air: filtered noise and a very quiet high shimmer.
    rng = np.random.default_rng(11)
    noise = rng.normal(0, 1, n)
    kernel = np.ones(220) / 220
    air = np.convolve(noise, kernel, mode="same") * 0.10
    shimmer = np.sin(2 * np.pi * 2637.0 * t) * (0.5 + 0.5 * np.sin(2 * np.pi * 0.06 * t)) * 0.006
    left += air + shimmer
    right += np.roll(air, 311) + shimmer

    # Simple multi-tap space.
    def space(x: np.ndarray) -> np.ndarray:
        out = x.copy()
        for delay, gain in ((0.113, 0.24), (0.197, 0.17), (0.311, 0.11), (0.467, 0.07)):
            d = int(delay * sr)
            out[d:] += x[:-d] * gain
        return out

    left = space(left)
    right = space(right)

    # Fade in/out.
    fade_in = int(2.0 * sr)
    fade_out = int(3.0 * sr)
    left[:fade_in] *= np.linspace(0, 1, fade_in)
    right[:fade_in] *= np.linspace(0, 1, fade_in)
    left[-fade_out:] *= np.linspace(1, 0, fade_out)
    right[-fade_out:] *= np.linspace(1, 0, fade_out)

    stereo = np.stack([left, right], axis=1)
    peak = float(np.max(np.abs(stereo)))
    if peak > 0:
        stereo = stereo / peak * 0.72
    pcm = (stereo * 32767).astype("<i2")

    with wave.open(path, "wb") as wf:
        wf.setnchannels(2)
        wf.setsampwidth(2)
        wf.setframerate(sr)
        wf.writeframes(pcm.tobytes())


def main() -> None:
    os.makedirs(ASSETS, exist_ok=True)
    intro().save(os.path.join(ASSETS, "intro.png"))
    outro().save(os.path.join(ASSETS, "outro.png"))
    for i, (num, title, sub) in enumerate(CAPTIONS, 1):
        caption(num, title, sub).save(os.path.join(ASSETS, f"caption-{i:02d}.png"))
    ambient(os.path.join(ASSETS, "ambient.wav"))
    print("assets written to", ASSETS)


if __name__ == "__main__":
    main()
