#!/usr/bin/env python3
"""Assemble the 19-second Glass Platform promo from four screen recordings.

Put the clips next to this script:

    input/01-explorer.mp4
    input/02-menu.mp4
    input/03-taskbar.mp4
    input/04-settings.mp4

Then run:

    python3 make_video.py

ffmpeg is required. If it is not in PATH:

    python3 -m pip install imageio-ffmpeg

Output: out/glassplatform-promo.mp4 (1920x1080, 30 fps, H.264/AAC).
"""

from __future__ import annotations

import argparse
import glob
import os
import shutil
import subprocess

HERE = os.path.dirname(os.path.abspath(__file__))
ASSETS = os.path.join(HERE, "assets")

# Segment durations. Sum - 5 * XFADE = 19.35 s.
DUR = {
    "intro": 2.20,
    "shot1": 4.20,
    "shot2": 3.90,
    "shot3": 3.90,
    "shot4": 3.90,
    "outro": 3.00,
}
XFADE = 0.35
TOTAL = sum(DUR.values()) - 5 * XFADE

CAPTIONS = ["caption-01.png", "caption-02.png", "caption-03.png", "caption-04.png"]
PATTERNS = ["01-*", "02-*", "03-*", "04-*"]
NAMES = ["01-explorer", "02-menu", "03-taskbar", "04-settings"]


def ffmpeg_bin() -> str:
    exe = shutil.which("ffmpeg")
    if exe:
        return exe
    try:
        import imageio_ffmpeg
        return imageio_ffmpeg.get_ffmpeg_exe()
    except Exception as exc:  # pragma: no cover - depends on the host
        raise SystemExit(
            "ffmpeg not found. Install it or run: python3 -m pip install imageio-ffmpeg"
        ) from exc


def find_clip(input_dir: str, pattern: str, fallback: str) -> str:
    for ext in ("mp4", "mkv", "mov", "webm", "m4v"):
        path = os.path.join(input_dir, f"{fallback}.{ext}")
        if os.path.isfile(path):
            return path
    matches = sorted(glob.glob(os.path.join(input_dir, pattern)))
    matches = [m for m in matches if m.lower().endswith((".mp4", ".mkv", ".mov", ".webm", ".m4v"))]
    if not matches:
        raise SystemExit(
            f"Missing clip for {fallback}. Put {fallback}.mp4 (or .mkv/.mov/.webm) in {input_dir}"
        )
    return matches[0]


def build(input_dir: str, output: str) -> None:
    clips = [find_clip(input_dir, p, n) for p, n in zip(PATTERNS, NAMES)]

    for name in ("intro.png", "outro.png", "ambient.wav", *CAPTIONS):
        if not os.path.isfile(os.path.join(ASSETS, name)):
            raise SystemExit(f"Missing asset {name}. Run render_assets.py first.")

    cmd: list[str] = [ffmpeg_bin(), "-y", "-hide_banner", "-loglevel", "warning"]

    # 0: intro still, 1-4: clips, 5: outro still, 6-9: caption stills, 10: audio.
    cmd += ["-loop", "1", "-t", f"{DUR['intro']:.2f}", "-i", os.path.join(ASSETS, "intro.png")]
    for clip in clips:
        cmd += ["-i", clip]
    cmd += ["-loop", "1", "-t", f"{DUR['outro']:.2f}", "-i", os.path.join(ASSETS, "outro.png")]
    for cap in CAPTIONS:
        cmd += ["-loop", "1", "-t", f"{DUR['shot1']:.2f}", "-i", os.path.join(ASSETS, cap)]
    cmd += ["-i", os.path.join(ASSETS, "ambient.wav")]

    f: list[str] = []

    f.append(
        f"[0:v]scale=1920:1080,fps=30,trim=duration={DUR['intro']:.2f},"
        f"setpts=PTS-STARTPTS,settb=AVTB,format=yuv420p,fade=t=in:st=0:d=0.40[v0]"
    )
    for i in range(4):
        idx = i + 1
        cap_idx = 6 + i
        dur = DUR[f"shot{i + 1}"]
        f.append(
            f"[{idx}:v]scale=1920:1080:force_original_aspect_ratio=increase,"
            f"crop=1920:1080,setsar=1,fps=30,tpad=stop_mode=clone:stop_duration=2,"
            f"trim=duration={dur:.2f},setpts=PTS-STARTPTS,settb=AVTB,format=yuv420p[v{idx}]"
        )
        f.append(
            f"[{cap_idx}:v]format=rgba,fade=t=in:st=0.35:d=0.35:alpha=1,"
            f"fade=t=out:st={dur - 0.75:.2f}:d=0.40:alpha=1[cap{idx}]"
        )
        f.append(f"[v{idx}][cap{idx}]overlay=0:0:format=auto,format=yuv420p[vc{idx}]")

    f.append(
        f"[5:v]scale=1920:1080,fps=30,trim=duration={DUR['outro']:.2f},"
        f"setpts=PTS-STARTPTS,settb=AVTB,format=yuv420p[v5]"
    )

    offsets = []
    acc = DUR["intro"]
    for i in range(4):
        offsets.append(acc - XFADE)
        acc = acc + DUR[f"shot{i + 1}"] - XFADE
    offsets.append(acc - XFADE)

    f.append(f"[v0][vc1]xfade=transition=fade:duration={XFADE}:offset={offsets[0]:.2f}[x1]")
    f.append(f"[x1][vc2]xfade=transition=fade:duration={XFADE}:offset={offsets[1]:.2f}[x2]")
    f.append(f"[x2][vc3]xfade=transition=fade:duration={XFADE}:offset={offsets[2]:.2f}[x3]")
    f.append(f"[x3][vc4]xfade=transition=fade:duration={XFADE}:offset={offsets[3]:.2f}[x4]")
    f.append(f"[x4][v5]xfade=transition=fade:duration={XFADE}:offset={offsets[4]:.2f}[x5]")
    f.append(f"[x5]fade=t=out:st={TOTAL - 0.45:.2f}:d=0.45[vout]")

    f.append(
        f"[10:a]atrim=duration={TOTAL:.2f},afade=t=in:st=0:d=1.5,"
        f"afade=t=out:st={TOTAL - 2.0:.2f}:d=2.0,volume=0.45[a]"
    )

    cmd += [
        "-filter_complex", ";".join(f),
        "-map", "[vout]", "-map", "[a]",
        "-t", f"{TOTAL:.2f}",
        "-c:v", "libx264", "-preset", "slow", "-crf", "18",
        "-pix_fmt", "yuv420p", "-r", "30",
        "-c:a", "aac", "-b:a", "192k",
        "-movflags", "+faststart",
        output,
    ]

    os.makedirs(os.path.dirname(os.path.abspath(output)), exist_ok=True)
    print("ffmpeg:", cmd[0])
    print("clips:", *clips, sep="\n  ")
    print(f"duration: {TOTAL:.2f}s")
    subprocess.run(cmd, check=True)
    print("written:", output)


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input-dir", default=os.path.join(HERE, "input"))
    ap.add_argument("--out", default=os.path.join(HERE, "out", "glassplatform-promo.mp4"))
    args = ap.parse_args()
    build(os.path.abspath(args.input_dir), os.path.abspath(args.out))


if __name__ == "__main__":
    main()
