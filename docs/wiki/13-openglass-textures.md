# 13 · OpenGlass reflection textures: PNG tiles, SVG, and canvas generation

Source reflections are stored in the **OpenGlass Resources** package (`OpenGlass/Resources/GlassReflection`), but DWM receives a full-size straight-BGRA PNG canvas sized for the virtual desktop (based on the monitor snapshot), not a tiny tile. `GlassSettings` generates it at `%PROGRAMDATA%\\OpenGlass\\Presets\\Textured\\<SID>\\<profile>.png`.

```mermaid
flowchart LR
  SRC["Source<br/>Textured/*.png · Pattern/*.svg"] --> REC["Recipe<br/>HKCU · Textured/Profiles/profile<br/>source + SHA-256 + settings + accent mode"]
  REC --> CHECK{"Profile canvas<br/>ready? Ready=1, Version=2,<br/>dimensions and OutputHash match"}
  CHECK -->|"No"| BUILD["ReflectionTextureService.PrepareAsync<br/>1 Colorize RGB<br/>2 Alpha-aware scale<br/>3 Periodic blur<br/>4 Native tiling<br/>5 Noise (whole canvas) + color alpha"]
  CHECK -->|"Yes"| APPLY["CustomThemeReflection → profile PNG"]
  BUILD --> TMP["%TEMP% · GlassPlatform-Reflection-*<br/>(removed in finally)"]
  TMP --> PUB["Publish under mutex<br/>%PROGRAMDATA% · OpenGlass/Presets/Textured/<SID>/<profile>.png"]
  PUB --> APPLY
  APPLY -->|"DWM path changed"| NOTIFY["WM_THEMECHANGED (0x031A)"]
  classDef key fill:#d299221a,stroke:#d29922;
  class CHECK,PUB key;
```

## Source categories

| Pivot category | Directory | Canvas-generation method |
|---|---|---|
| **Textures** | `Textured/*.png` | Minimal RGBA tile drawn in black; pattern is in alpha. At 100%, copy at native pixels without stretching; right/bottom edges repeat partially |
| **Patterns** | `Pattern/*.svg` | `1920×1080` vector composition, `preserveAspectRatio="none"`, rasterized by `SVG.NET 3.4.7`; center-scaled with transparent padding |
| **Other** | `GlassReflection` root | Ready-made raster images passed through, without generator or “Configure” dialog |

## Display profile and synchronization

The profile key is `<width>x<height>_DPI<first>_<16 hex>`, calculated from full monitor rectangles and DPI; monitor order and physical IDs do not affect the key. The canonical Windows SID scopes each published file, while recipes remain in that user's HKCU. A ready canvas is a PNG in that SID directory with `Ready=1`, `Version=2`, matching profile dimensions, and a file SHA-256 equal to the recipe's `OutputHash`. In `Settings.ColorRgb`, `0x01000000` means “follow current Windows accent” and `0x02000000` means “follow current Windows app theme” from the live `AppsUseLightTheme` value (dark → #000000, light → #A0A0A0). Both sentinels remain symbolic in the recipe; `RenderedAccentRgb` / `RenderedThemeIsDark` record the values used for the PNG.

| State | Action |
|---|---|
| Canvas ready and already applied | **None** |
| Canvas ready, another image is applied (our PNG for another profile or a foreign image) | **Adopt** |
| Canvas missing, our PNG applied, recipe valid | **Regenerate** |
| Canvas missing, our PNG applied, recipe missing or source unavailable | **Clear** |
| Nothing applied, no canvas | **None** |
| Foreign image applied, no canvas | **None** (do not overwrite the user's selection) |

If the recipe uses either dynamic sentinel, GlassSettings rebuilds the profile
canvas when the stored accent/theme stamp no longer matches Windows. A theme-following
color resolves to #000000 in dark mode and #A0A0A0 in light mode; fixed custom RGB is
unchanged. When the same output path is currently applied, it notifies OpenGlass only
after the new PNG is published. A ready, already-applied canvas with current stamps
gets **no** no-op refresh. The page starts regeneration as soon as the watcher has
completed its 110 ms debounce/fingerprint, then retries after a short 250 ms settle
window (instead of waiting one second before starting). The platform helper recognizes
only the current process user's SID directory and does not render or migrate legacy
flat files. In
**Regenerate** it removes the stale value; `GlassSettings` generates the canvas.
Legacy flat canvases are copied only by GS after the exact HKCU profile reference and
PNG/hash validate.

## Noise and limits

Each pattern is supplied as one black (`#000000`) file, with the entire pattern in alpha. The generator replaces RGB with the selected color while preserving alpha. The accent preset stores the symbolic sentinel instead of snapshotting its current RGB; other preset/history colors are fixed. Noise is added **after** tiling as a deterministic achromatic field `g ∈ [−1, 1]` in `source-over` mode (straight BGRA).

| ID | Grain type | Distribution |
|---|---|---|
| `−1` | None | Skip generation regardless of field values |
| `0` | Soft | Interpolated uniform field, `2 px` step |
| `1` | Film | `2 px` and `1 px` scales; Box–Muller capped at `±2.5σ` |
| `2` | Dotted | Circular grains on a `3 px` grid, `2×2` subpixel coverage |
| `3` | Block | Square `2×2 px` fractions without edge blur |
| `4` | Fine grain | Independent pixels, 6 intensity levels, `σ ≈ 52.83` |

`SVG.NET 3.4.7` accepts a whitelist (paths, shapes, groups, gradients, `clipPath`). DTD, CSS, scripts, fonts, `image`, `use/href`, and filters are prohibited. Limits: `256 KiB`, 512 elements, depth 32; canvas limit `16384 px` / 33,554,432 px². OpenGlass always receives a finished PNG, never SVG.

GlassSettings creates `Presets\\Textured\\<SID>` with a protected DACL: that SID, SYSTEM, and Administrators have Full Control, while the Window Manager group (`S-1-5-90-0`) has Read/Execute so injected OpenGlass DWM can load the PNG. The shared `Presets\\Textured` root must still permit safe child creation and traversal; the installer does not explicitly configure that directory. Reparse points are rejected and the recipe's output SHA-256 is checked on read. Legacy flat files are copied only after an exact per-user HKCU profile reference and hash validation.

Source: [docs.html · section 13](https://glass-platform.ru/docs.html) · ← [12](12-build-signing) · [Home](Home)
