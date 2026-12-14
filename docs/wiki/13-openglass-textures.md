# 13 · OpenGlass reflection textures: PNG tiles, SVG, and canvas generation

Source reflections live in the repository under `Resources/GlassReflection` (indexed by `Resources/catalog.json`) and are cached on demand by `GlassSettings` in `%LOCALAPPDATA%\GlassPlatform\Cache\Resources\GlassReflection` when OpenGlass is installed. DWM receives a full-size straight-BGRA PNG canvas sized for the virtual desktop (based on the monitor snapshot), not a tiny tile. `GlassSettings` generates it at `%PROGRAMDATA%\OpenGlass\Presets\Textured\<SID>\<profile>.png` (and publishes passthrough reflection/material/atlas selections into `%PROGRAMDATA%\OpenGlass\Presets\Resources\<SID>\<Collection>\` with a protected DACL readable by `S-1-5-90-0`).

```mermaid
flowchart LR
  SRC["Source<br/>Textured/*.png · Pattern/*.svg"] --> REC["Recipe<br/>HKCU · Textured/Profiles/profile<br/>source + SHA-256 + settings + accent/theme mode"]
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
unchanged. The existing page watcher still starts its full source render after its
110 ms debounce/fingerprint and retries after a short 250 ms settle window.

Independently of the page, the native GlassCompat host forwards theme, system-color,
settings, DWM colorization, display/DPI/device and profile-change messages to
`GlassSettings.Native`. On startup and those signals, Native checks a verified ready
canvas for an enabled accent/theme sentinel. If its stamp is stale, WIC updates RGB in
the existing PNG while preserving its alpha/texture, then re-hashes and atomically
publishes it under the same profile mutex, updating the JSON `OutputHash` and render
stamp. It then reconciles `CustomThemeReflection`, signals the GlassCore live-reload
path, and posts targeted `WM_THEMECHANGED` to DWM; the UI may stay closed. `CustomColor`
and color history are not mode switches and are never rewritten. The host path only
recolors a verified existing profile canvas; a missing/corrupt canvas still follows
**Regenerate/Clear** policy, and full source rendering remains in GlassSettings.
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
