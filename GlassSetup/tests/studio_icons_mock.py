#!/usr/bin/env python3
"""Portable checks for the studio icons (stage 9).

No Windows and no rasterizer is needed: the `.ico` containers are parsed directly
and the sources are checked as text.

Contract:
- `Assets/app.svg` (application) and `Assets/glassproj.svg` (project files) share
  one base — the two glass plates measured from `GlassSettings/Assets/app.ico` —
  and differ only in the mark drawn on top: a scope reticle for the application,
  an aperture for project files;
- `tools/build-icons.mjs` (a local build directory that Git does not carry)
  renders both from SVG into ICO containers with the sizes 16…256, PNG frames for
  the large sizes and 32-bit DIB frames for the small ones, so both classic and
  modern consumers can read them; when the tool is absent its source checks are
  skipped and said so, the built icons and the wiring are checked anyway;
- the application icon is embedded in the executable and copied next to it, and
  `.glassproj` uses its own icon in the per-user association.
"""
from __future__ import annotations

import struct
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


APP_SVG = read("GlassUIStudio/Assets/app.svg")
PROJ_SVG = read("GlassUIStudio/Assets/glassproj.svg")
TOOL_PATH = ROOT / "tools" / "build-icons.mjs"
TOOL = TOOL_PATH.read_text(encoding="utf-8") if TOOL_PATH.exists() else None
CSPROJ = read("GlassUIStudio/GlassUIStudio.csproj")
MAIN = read("GlassUIStudio/MainWindow.xaml.cs")
ASSOC = read("GlassUIStudio/Services/StudioFileAssociation.cs")
DOCS = read("GlassUIStudio/docs/StudioUi.md")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


# --- 1. ICO containers -----------------------------------------------------
def ico_entries(path: Path) -> list[tuple[int, int, int, bytes]]:
    data = path.read_bytes()
    reserved, kind, count = struct.unpack_from("<HHH", data, 0)
    assert reserved == 0 and kind == 1, f"{path} is not an icon"
    entries = []
    for index in range(count):
        width, height, colors, _, planes, bits, size, offset = struct.unpack_from("<BBBBHHII", data, 6 + index * 16)
        entries.append((width or 256, height or 256, offset, data[offset:offset + size], bits))
    return entries


for name in ("app.ico", "glassproj.ico"):
    path = ROOT / "GlassUIStudio" / "Assets" / name
    check(path.exists(), f"{name} must be built")
    entries = ico_entries(path)
    sizes = sorted(width for width, _, _, _, _ in entries)
    check(sizes == [16, 20, 24, 32, 40, 48, 64, 96, 128, 256],
          f"{name} must carry all sizes, got {sizes}")
    png_frames = [e for e in entries if e[3][:8] == b"\x89PNG\r\n\x1a\n"]
    dib_frames = [e for e in entries if e[3][:8] != b"\x89PNG\r\n\x1a\n"]
    check({e[0] for e in png_frames} == {128, 256},
          f"{name}: PNG frames must be the large sizes")
    check(len(dib_frames) == 8, f"{name}: small sizes must be 32-bit DIB frames")
    for width, height, _, blob, bits in dib_frames:
        header_size, reported_w, reported_h, _, reported_bits = struct.unpack_from("<IiiHH", blob, 0)
        check(header_size == 40, f"{name}: {width}px frame must be a BITMAPINFOHEADER")
        check(reported_w == width and reported_h == height * 2,
              f"{name}: {width}px frame must describe width and doubled height")
        check(reported_bits == 32 and bits == 32, f"{name}: {width}px frame must be 32-bit")
    for width, _, _, blob, _ in png_frames:
        stored_w = struct.unpack_from(">I", blob, 16)[0]
        stored_h = struct.unpack_from(">I", blob, 20)[0]
        check((stored_w, stored_h) == (width, width), f"{name}: PNG frame {width}px must match")


# --- 2. Sources: one base, two marks ---------------------------------------
for name, svg in (("app.svg", APP_SVG), ("glassproj.svg", PROJ_SVG)):
    check('width="256" height="256" viewBox="0 0 256 256"' in svg, f"{name} must be a 256px source")
    check('fill="#377E9C"' in svg and 'fill-opacity="0.73"' in svg,
          f"{name} must carry the back plate of the GlassSettings base")
    check('fill="#745797"' in svg and 'fill-opacity="0.7"' in svg,
          f"{name} must carry the front plate of the GlassSettings base")
    check('stroke="#8DC0D6"' in svg and 'stroke="#D4BDED"' in svg,
          f"{name} must keep the light rims of the base")
    check(svg.count('d="M 98.65 21.65') == 2 and svg.count('d="M 157.40 57.90') == 2,
          f"{name}: both plates must be filled and rimmed")

check('stroke="#ffffff" stroke-width="13"' in APP_SVG, "the application mark must be the crosshair")
check('<path d="M12 124h76M178 124h66M133 8v72M133 168v80"/>' in APP_SVG,
      "the crosshair must reach the icon edges")
check('cx="133" cy="124" r="29"' in APP_SVG, "the crosshair must have its ring")
check('stroke-width="19"' in PROJ_SVG, "the project mark must be the bold aperture")
check(PROJ_SVG.count('A43 43 0 0 1') == 4, "the aperture must be four arcs")
check('r="68" fill="none" stroke="#ffffff" stroke-opacity="0.25"' in PROJ_SVG,
      "the aperture must keep its pale outer ring")
check('stroke-width="13"' not in PROJ_SVG, "the project icon must not reuse the crosshair")
check('M12 124h76' not in PROJ_SVG, "the project icon must not contain the crosshair")
check('M152.5 161' not in APP_SVG, "the application icon must not contain the aperture")
check("scope" in APP_SVG.lower() and "aperture" in PROJ_SVG.lower(),
      "each source must name its mark in a comment")


# --- 3. Build tool and wiring ---------------------------------------------
# `/tools/` is a local build directory and is ignored by Git, so a fresh clone
# has no build-icons.mjs at all. The built containers above are the artifact
# that ships; the renderer's source can only be checked where it exists, and a
# missing local tool must not turn this set red.
if TOOL is None:
    print("studio_icons_mock: tools/build-icons.mjs is not present "
          "(local-only /tools/), its source checks are skipped")
else:
    check('const SIZES = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];' in TOOL,
          "the tool must build every size")
    check('const PNG_FROM = 128;' in TOOL, "large frames must be PNG")
    check('join(assets, "app.svg")' in TOOL and 'join(assets, "glassproj.svg")' in TOOL,
          "the tool must build both icons from their SVG sources")
    check("writeUInt16LE(1, 2)" in TOOL, "the tool must write an icon container")
    check("inflateSync" in TOOL, "the tool must decode the rendered PNG frames")
    check("header.writeInt32LE(size * 2, 8)" in TOOL, "the tool must write DIB masks correctly")

check("<ApplicationIcon>Assets\\app.ico</ApplicationIcon>" in CSPROJ,
      "the executable must carry the application icon")
check('<Content Include="Assets\\glassproj.ico">' in CSPROJ,
      "the project icon must be copied next to the executable")
check('Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico")' in MAIN and
      "appWindow.SetIcon(iconPath);" in MAIN,
      "the window must take the application icon")
check('Path.Combine(AppContext.BaseDirectory, "Assets", "glassproj.ico")' in ASSOC and
      "File.Exists(icon) ? icon : exe" in ASSOC,
      "the association must use the project icon when it is present")

check("app.svg" in DOCS and "glassproj.svg" in DOCS, "the icons must be documented")

print(f"studio_icons_mock: {checks} checks passed")
