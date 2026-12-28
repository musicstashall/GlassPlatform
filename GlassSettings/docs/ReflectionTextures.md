# Reflections: PNG Tiles, SVG, and Canvas Generation

Current GlassSettings implementation. Sources live in the repository under
`Resources/GlassReflection` (indexed by `Resources/catalog.json`, generated via
`contributing/generate_resources_catalog.py`) and are downloaded on demand by
`OnlineResourceCatalogService` into `%LOCALAPPDATA%\GlassPlatform\Cache\Resources\GlassReflection`
only when OpenGlass is installed (`OpenGlassUiPolicy.IsFeatureExposedInUi()`).
A user-specific PNG canvas for OpenGlass is generated separately in
`%PROGRAMDATA%\OpenGlass\Presets\Textured\<SID>\<profile>.png`; passthrough
reflection/material/atlas selections are published into
`%PROGRAMDATA%\OpenGlass\Presets\Resources\<SID>\<Collection>\` with a protected
DACL (`S-1-5-90-0` read/execute) via `AppliedThemeResourceService` so `dwm.exe`
can read them without accessing `%LOCALAPPDATA%`. Turning a collection toggle
OFF deletes its working files from `%PROGRAMDATA%` (when the opposite HKCU/HKLM
hive is not using the collection) while keeping the `%LOCALAPPDATA%` cache
intact and staging in-memory backups for `SettingsSession.Revert`. Each
collection exposes a **Mine / All** scope selector (`ComboBox`): **Mine**
filters missing catalog entries against per-collection `.ignore`, while **All**
lists every catalog entry unconditionally (showing missing or hash-mismatched
entries with the download glyph `&#xE896;`). Batch resource synchronization runs
exclusively during application startup (after all background startup tasks
finish, checking every collection unconditionally regardless of toggle state and
respecting only per-collection `.ignore`, showing the progress bar and status
line whenever resources are being downloaded, then swapping the splash app icon
for the progress ring). On the Stylization page, clicking a cloud card downloads only that item, removes it
from `.ignore`, ignores repeat clicks on the card while downloading, and
displays a thin per-card progress bar. Downloads reconnect automatically with
exponential backoff and HTTP `Range` resumption on transient transport drops
(matching `GlassSetup`), while `DownloadHealthWatchdog` monitors live byte
throughput and cancels only on a genuine stall (15 s without data), sustained
crawl (< 16 KB/s for 12 s), or the absolute safety ceiling. Per-collection
`.ignore` files receive the Windows hidden attribute when they are read or updated.

How GS keeps OpenGlass on its own image (one decision table for startup, hot-plug,
and Apply) is described in
[“OpenGlass Synchronization: One Rule for Startup, Hot-Plug, and Apply”](#openglass-synchronization-one-rule-for-startup-hot-plug-and-apply).
The terms profile/recipe/ready canvas are defined there as well.

## Sources and Collection

| Pivot | Source | Use |
|---|---|---|
| Textures | `Textured/*.png` | Small RGBA tiling cell, repeated to the virtual desktop size (LinenWeave uses a large 364×368 cell from a seamless user texture) |
| Patterns | `Pattern/*.svg` | Standalone vector composition rasterized to PNG |
| Other | Raster images in the `GlassReflection` root | Used as-is, without the generator or processing dialog; this category also contains the “Default” tile |

Legacy raster Pattern files are still supported by the previous path, but do not
receive SVG settings. The Tests directory is excluded from the collection.
Changing categories does not write to DWM; when the page loads, the category of
the active source is selected. **Configure** is available for the selected
texture/SVG, but not for the standard reflection or passthrough.
Source names must be unique across generated categories. The output name is the
source name with a `.png` extension; dimensions are not appended.

### Pixel Textures

At 100% scale, pixels are copied at their native size: a small tile is not
stretched across the screen, mirrored, or given an invented center crop. Any
remaining area at the right or bottom edge is filled by a partial repeat of the
cell. Only an explicit user scale changes the cell size, using rounding and
alpha-aware resampling: downscaling uses periodic area averaging of source blocks
(avoiding aliasing in fine weaves), while upscaling uses bilinear interpolation.
Softness is calculated with periodic cell boundaries; noise is added after tiling,
over the **entire** canvas.

Each pattern has one source, without a theme suffix. Source RGB does not determine
the result: the generator colors the alpha pattern using the picker color. The Dark
#000000 and Light #A0A0A0 presets use the same source with different colors.

#### Collection Contents and Tile-Building Methods

Approved-geometry microcells (alpha derived from geometry, RGB #000000): FrostWeave
21×18, DiagonalWeave 8×8, MicroBasket 8×8, FineDiagonal 9×9 (4.5 px period—two
periods per tile), DragonScale 8×8, MicroChevron 8×8, CrossStitch 8×8, TwillWeave
8×8, HexComb 4×6, CarbonWeave 16×16, PinDot 3×3, RippleRows 8×4, OffsetBricks 8×6,
DiamondLattice 6×6, PlainWeave 4×4, Herringbone 8×8, MicroGrid 4×4.

Cells derived from seamless user-provided sources (alpha represents the pattern;
background transparent unless noted otherwise; RGB #000000): LinenWeave 364×368,
CanvasWeave 200×181, JuteWeave 305×300, CausticCells 256×256 (alpha proportional
to the brightness of the light-colored walls), OrchardLines 350×363, PlasterGrain
797×800 and StuccoMist 800×800 (brightness deficit ×2.2), WormMaze 125×125,
FineWorms 114×125, InkDots 400×399, CoralMaze 480×478, FastFoodLines 375×375,
SilverBasket 21×21, StripeBasket 52×52, SilkHerring 216×180, ParquetLines 37×37,
OutlineSquares 472×422, ScratchLinen 313×313, WavyNet 267×267, CrossLinen 512×512,
ScratchGrid 489×488, SatinWaves 690×690, LiquidMetal 256×246, BranchLines 560×626,
FeatherSwirl 375×409, LeafHatch 208×208, BlossomWhirl 208×208. For line art and
halftone weaves, brightness deficit from 255 is used without a threshold, with a
white-based transparency mask and black as the sole color. SatinWaves and
LiquidMetal use monochrome originals; levels are stretched at the 0.5/99.5
percentiles and gamma-adjusted so the median is 0.5 (balancing black and white).
LiquidMetal is inverted before masking (the pattern consists of bright metallic
highlights); its white mask uses a 0.5 knee: values brighter than the median are
transparent, while darker values map linearly to 255. LeafHatch and BlossomWhirl
use a 208×208 sector cut from an exact 2×2 repeat. ParquetLines 37×37 and
StripeBasket 52×52 use unique pattern segments: periods are 37.25 px (a pair of
blocks) and 52 px (a pair of diagonal weaves), with phase chosen to minimize the
seam. Their pixel-exact grids are larger (149 and 208) because of stroke-phase
and brightness drift; the segment is cut along the pattern. SilverBasket uses one
82 px source period reduced to 21 px.

Tile construction and validation methods (rules):

1. Source periodicity window, in priority order: (a) exact translational period
   from autocorrelation—the window contains an integer number of periods; (b) for
   line art, choose starts/cuts up to 48 px by minimizing the absolute difference
   between edge lines (the white channel between motifs hides the seam); (c)
   otherwise, choose a representative seam percentile. No internal crop that
   breaks feature continuity is used.
2. Seam repair: if the window seam exceeds 1.6 times the median neighboring
   differences and its percentile is above 55, rotate the seam to the center and
   replace a 64 px band with a distant region using a cosine feather (similar to
   Photoshop healing), then rotate back. This makes the tile boundary continuous
   by construction. For smooth reliefs where clone healing leaves a blurred band,
   remove the seam jump with an edge-decaying exponential correction (SatinWaves).
3. Alpha: linearly map brightness with threshold/gain/inversion and a cap of 225;
   carve removes the background; detide removes speckle components ≤2 px. The
   result is a single alpha source; the generator supplies the color.
4. Periodic-signal resampling: exact area averaging with wraparound, using a
   destination-pixel footprint of 1/scale on each axis. For a non-integer period,
   duplicate the tile until it contains an integer number of periods. Rescale an
   approved texture by rebuilding from its source, not by resampling the finished
   tile; double resampling accumulates seam discontinuities at reduced sizes.
5. Seam phase: choose the tile rotation using exact pixel percentiles of row/column
   difference chains and their pairwise/quadruple averages (at 100/50/25% scale).
6. Acceptance: seam percentiles at 100/50/25% are indicators only (a bimodal
   difference distribution can produce outliers without a visible artifact).
   Visually inspect ±40 px around the seam in tiled output and inspect the tile at
   100/50/25%: there must be no squares, borders, or cut-off motifs. Tile side ≤1024 px.
7. Watermarked sources: thresholding removes a watermark over a light background,
   but not within dark areas. Partial removal is not used because remnants make
   the lettering more conspicuous. Either accept weak modulation deliberately or
   obtain a clean source and rebuild the texture through the same pipeline.

Legacy source-catalog directories and Dark/Lite or 01/02 names are not mapped.
Published canvases use `%PROGRAMDATA%\OpenGlass\Presets\Textured\<SID>\<profile>.png`;
`ResolveSource` maps one back to a gallery source only through an exact current-user
HKCU profile record. Output bytes are independently accepted only after PNG/header,
dimension and SHA256 validation. Color comes from ColorRgb, not the filename. Values
`0x000000`–`0xFFFFFF` are fixed RGB; reserved `0x01000000` and `0x02000000` sentinels
mean “follow current Windows accent” and “follow current light/dark app theme,” respectively.
The symbolic mode stays in the HKCU recipe. Accent renders with the live accent; theme
mode follows the live `AppsUseLightTheme` value and resolves to #000000 for dark or
#A0A0A0 for light (a static `AppMode` in a `.theme` file does not override it).
`RenderedAccentRgb` and
`RenderedThemeIsDark` stamp the values used by the canvas so only a stale dynamic-color
canvas is rebuilt. Fixed custom RGB is not changed by theme/accent events. Existing
DWM paths are not rewritten based on a filename or directory alone.
A legacy flat `%PROGRAMDATA%\OpenGlass\Presets\Textured\<profile>.png` is a
migration candidate only when the current user's HKCU profile record names that exact
path. Its bytes are copied only if PNG dimensions and the recorded SHA256 match;
otherwise GlassSettings renders a replacement from the valid saved recipe. Unrecorded
or hash-mismatched legacy bytes are never used as a source.

### Vector Patterns

The collection contains standalone SVG compositions: SilkWave, FoldedVeil,
PrismGlints, LiquidCaustics, IceFracture, TopoContours, WaveInterference,
StarField, PentaStars, ScratchGrunge, PaperLayers, LineWaves, ThinRays, SoftRays,
GoldHexagons, HexGrid, BokehDrift, BokehGlow, BokehDust, GlassPlates, NeonFrames,
NeonTiles, LightStreaks, HexHalftone, GlassBars, and TriangleMosaic. They contain
no embedded raster images. StarField uses four-ray glints with radial cores;
PentaStars uses five-point stars, with three large glowing stars with dark cores
and smaller stars with flat alpha and varied rotation.

SVG artwork is rasterized to the virtual desktop canvas and tinted from the recipe;
source RGB does not select the output color. The SVG `viewBox` and
`preserveAspectRatio` determine rasterization. Current compositions use 1920×1080
with `none` to fill the canvas. Added gradients specify geometry explicitly
(`x1/y1/x2/y2`, `cx/cy/r`, `gradientUnits="userSpaceOnUse"`) because some renderers
otherwise substitute a solid fill. User scaling is centered; scaling down leaves
transparent margins. Softness is clipped at canvas edges and does not wrap around.

The renderer is SVG.NET (`Svg` 3.4.7, System.Drawing, Windows). Its supported
profile is limited to paths, simple shapes, groups, gradients, clipPath, fills, and
opacity. DTDs, processing instructions, CSS, scripts, fonts/text, image, use/href,
filters, and external resources are forbidden. The XML resolver is disabled;
positive element/attribute allowlists are checked before SVG.NET receives input.
Limits: 256 KiB source, 512 elements, depth 32. SVGs outside Pattern are excluded
from material collections and atlases. SVG is never passed directly to OpenGlass.

## Processing Dialog

The hosted dialog's target width follows the preview aspect ratio: preferred
preview height × virtual desktop width-to-height ratio + 64 DIP for margins,
clamped to 480–1120 DIP. For a single monitor, the height is 280 DIP (at 16:9,
about 562 DIP wide); for multiple monitors it is 210 DIP, so two side-by-side
monitors yield about 811 DIP rather than 1060. This is only a preferred size:
the Viewbox is not constrained to it and continues growing up to 280 DIP if the
dialog is wider. Width is not derived from the root window or monitor width; the
shell only clamps it to the available space. When topology changes live, the
preferred width is recalculated through `HostedDialogHostContext.UpdateMaxWidth`;
it is not a hard maximum. The settings column is capped at 340 DIP instead of
stretching to fill all available space. A proportional desktop preview spans the
top (up to 280 DIP high), with the master toggle below it.
Below, the **Image** and **Noise** Pivot groups are on the left, and **Color** is
on the right: four `AccentRecentColorSwatch` preset tiles (the same control used
on the Colors page: dark, light, current Windows accent, and custom color), color
history, and a **View Colors** button. Choosing the Windows-accent tile stores the
symbolic `0x01000000` mode; choosing either dark/light tile stores the symbolic
`0x02000000` theme-following mode, not an RGB snapshot. The current theme determines
which matching dark/light swatch is selected and whether the mode resolves to #000000
or #A0A0A0. Theme/accent watcher events update the corresponding dynamic swatch, picker
RGB, and live preview. Editing RGB in the picker switches to fixed color; alpha-only
edits keep either dynamic mode. Other swatches and recent colors remain fixed RGB.
After a custom picker gesture ends, one dialog-local draft tile shows its color; later
custom picker gestures update that same tile. It is added to persistent recent/custom
history only when that custom color is still selected at Apply; otherwise the draft is
discarded. The picker opens the standard `GlassAlphaColorPicker` Flyout (hue, brightness,
HEX, and alpha). At
body widths of at least 960 DIP, the button is hidden and the same picker instance
moves into the right column beside vertical presets; at narrower widths it returns
to the Flyout. Picker dimensions/template are unchanged. The Flyout closes with the
parent dialog; changes persist only on **Apply**. Pivot headings use size 14. The selected group is remembered for the
process lifetime, including after cancel or closing with the X, and restored after
Pivot Loaded. Numeric fields use `GlassSettingsNumberBoxStyle` and inline −/+ controls.

| Setting | Range / behavior |
|---|---|
| Scale | 25–200%, default 100% |
| Color / brightness / hue | Picker RGB, default #000000; pattern alpha is preserved |
| Opacity | Picker alpha 0–255 maps to the existing 0–100% setting and applies to artwork and noise |
| Edge softness | 0–20 px, default 0; alpha-aware color filtering avoids dark halos |
| Noise type | None / Soft / Film / Speckled / Block / Fine-grained |
| Noise intensity | 0–100%, default 0; layer strength |
| Grain density | 0–100%, default 50; fraction of active grains, not grain size |

**No noise** disables intensity/density controls and excludes them from rendering,
while retaining their values. Image settings still apply. **Apply processing** disables
all effects but preserves settings: textures tile natively and SVG is rasterized
without additional effects. The **Dark theme** and **Light theme** swatches replace
a separate Default action: they enable processing and restore the full recipe
(scale 100%, softness/noise 0, no noise, density 50) with #000000/#A0A0A0 and 100%
alpha. They remain available as reset actions during bypass; picker/tab editing is
disabled while bypass is active. **Cancel/X** discards the preview and draft tile,
without changing the published canvas or persistent color history. **Apply** is the
sole commit point: the dialog persists the bounded color history and returns the
symbolic recipe to the existing serialized page pipeline, which generates and
publishes the canvas.

### Virtual Desktop and Wallpaper Preview

`ReflectionDesktopPreview` uses real `DisplayArea.OuterBounds`, preserving monitor
positions, negative coordinates, and the virtual desktop's aspect ratio. Adjacent
monitors appear as adjacent rectangles; vertical or offset arrangements retain
their actual layout. The shared Canvas scales proportionally in a Viewbox rather
than stretching to fixed 16:9. Reflection is one canvas/bitmap for the entire
desktop, not a repeated SVG per monitor. The canvas has a separate frame and
shadow; each monitor has its own rounded frame inset within its region. Topology
is captured when the dialog opens, and later configuration changes rebuild the
preview without closing the dialog.

The preview uses the shared `DesktopEnvironmentWatcher.Current`,
`DesktopWallpaperImageCache.BeginLoad/LoadTask/GetDisplaySourceOrLoad`, and
`WallpaperPreviewCrossfade` (500 ms). MainWindow owns cache invalidation; the dialog
does not add a watcher, polling, registry/file reads for wallpaper, or a decoder.
The shared COM adapter `DesktopWallpaperCom.ReadMonitorWallpapers` and
`DesktopWallpaperImageCache.GetMonitorDisplaySourcesAsync` provide a bitmap per
monitor, including different photos. Shared read/decode helpers and invalidation
are used, and COM pointers are released. If COM is unavailable, the shared display
bitmap is used; an empty per-monitor path means a solid background, not a stale
photo. Windows Span/Tile/Center fit is not reproduced exactly: each photo uses
UniformToFill on its monitor.

Each monitor region uses a flat layer order: **wallpaper → glass → reflection**.
There are no insets, offsets, cascades, separate cards, or labels between these
layers. `FlatGlassPreviewLayer` uses the same `CompositionWallpaperPipelineBuilder`
and active Vista/Win7 state (`CompositionPreviewRegistryStates.BuildRuntimeActive`)
as the Styling page: blur → Win7 afterglow → tint → opaque overlay. It does not
introduce a new blur/blending algorithm. Snapshot-to-WriteableBitmap conversion is
also shared. Preview reflection opacity (`0.5 × runtime intensity`) is factored
into `RuntimeReflectionOpacity`; this preview multiplier is not baked into the PNG.
No material/atlas is added to the dialog.

Wallpaper events refresh the bitmap and glass; wallpaper crossfade starts only
after glass is ready. Reflection PNG is not rerendered. Theme/accent changes also
refresh the actual glass appearance. Subscriptions are removed on close, and stale async updates
and crossfades are canceled.

Live rendering uses the actual virtual screen dimensions, not 384×216, so tile and
grain scale match the final PNG. Rendering is serialized with a separate semaphore,
debounce, and revision guard; rapid picker changes do not queue parallel large PNGs.
This costs more on large monitor configurations than rendering a small thumbnail.
Nothing is published before **Apply**. Collection thumbnails retain a flat #909090
background and native 148×92 texture tiling; atlases are unchanged.

The spoiler header follows the [shared adaptive-layout policy](GlassSettings-adaptive-layout.md):
**Configure** is left of the slider, with a 120–200 px track. After the table wraps
below the title, it uses a shared width budget. If the sum of minimum widths does
not fit, `StackFixedActionBelowSlider` moves the button below the slider to a third
row; it returns in reverse order with 1 px hysteresis. Thresholds use the shared
table; this page has no separate resize pipeline.

### Noise Types

Noise is an independent achromatic layer across the entire canvas, including
transparent pixels; it does not inherit artwork color. Field g ∈ [−1, 1] defines
brightness 127.5×(1+g), while alpha is |g|×intensity/100×0.35×type coefficient.
Nearly neutral grains are transparent rather than forming a uniform gray fill.
Source-over composition in straight BGRA precedes global opacity. Rendering is
deterministic.

| Stored ID | Type | Character |
|---|---|---|
| −1 | None | Skip noise regardless of intensity/density; default |
| 0 | Soft | Smooth interpolation of a uniform field, characteristic 2 px step |
| 1 | Film | Mix of 2/1 px scales, Box–Muller Gaussian samples, clipped at ±2.5σ |
| 2 | Speckled | Individually offset round grains on a 3 px grid; 2×2 subpixel coverage |
| 3 | Block | Deliberate 2×2 px square fragments |
| 4 | Fine-grained | Independent pixels in six brightness levels, no interpolation |

Types remain distinct: sharing interpolation between Soft/Film does not mean they
have the same distribution or spectrum. Film is a stylization, not a physical film
model. Density selects candidate grains using a separate hash; coverage depends on
shape and overlap and need not equal the setting.

The five active noise types are balanced using sqrt(mean(g^4)) over a 96×96 field
at full density, accounting for the combined effect of brightness and alpha.
Stronger types are attenuated to the weakest; they are not amplified or clipped.
This does not guarantee equal perception on every background or at every density.

Fine-grained noise uses a generated field matching the six-level distribution
observed in `NoiseAsset_256x256_PNG.png` (brightness 0/51/102/153/204/255 with
counts 1311/9094/22034/22214/9351/1532; mean 128.30, σ=52.83, horizontal
correlation ≈−0.018). The source image itself is not tiled. This does not claim an
exact match to OpenGlass material, which has a different compositing context.

## Generation, Publishing, and Display Profiles

The shared versioned runtime ABI is in `GlassShared/include/ReflectionProfileApi.h`;
its implementation is **GlassSettings.Native**, not GlassCompat or a separate
required DLL. GS calls Capture through P/Invoke. Native enumerates full rectangles
with EnumDisplayMonitors in a PMv2 context, reads per-monitor DPI, sorts geometry,
and hashes coordinates relative to a common origin. Physical IDs are excluded;
changing the primary display without changing relative layout does not change the
key. The snapshot is limited to 32 monitors. Key format:
`<width>x<height>_DPI<first>_<topology hash>`. For mixed-DPI setups, the complete DPI
set is included in the hash; the first DPI is not treated as a common DPI.

1. `PrepareAsync` serializes generation with SemaphoreSlim. Size comes from the
   shared Native snapshot; each side is limited to 16384 and area to 33554432 pixels.
   The profile key remains geometry/DPI-only; SID is not added to it or the ABI.
2. The source SHA256 is checked before and after rendering. A current SID canvas is
   reused only when its HKCU record, recipe, dimensions and output hash match.
3. Temporary files are confined to a unique `%TEMP%\GlassPlatform-Reflection-*`
   directory, removed in `finally`. The output is
   `%PROGRAMDATA%\OpenGlass\Presets\Textured\<SID>\<profile>.png`: one canvas per
   display profile per user. Other SID directories and profiles are never cleaned up.
   Each SID directory gets a protected DACL granting Full Control to that SID,
   SYSTEM, and Administrators, plus Read/Execute to Window Manager (`S-1-5-90-0`)
   so the injected OpenGlass DWM process can open the PNG.
4. Under mutex `Local\GlassPlatform.ReflectionProfiles`, topology is rechecked,
   the current profile's Ready state is cleared while preserving its recipe, and the
   PNG is atomically replaced. State is saved and Ready=1 is set last. Failure never
   marks the profile ready. Previous profiles remain stored.
5. Explicit Apply writes to DWM through the page operation pipeline under the same
   mutex and revalidates that the published PNG matches the current profile.

HKCU path: `Software\StanislavKa\GlassPlatform\GlassSettings\Textured\Profiles\<profile>`.
Values: `State` (JSON: Version=2, Ready, Source, Output, Width, Height, SourceHash,
OutputHash, Settings, Profile, and optional RenderedAccentRgb / RenderedThemeIsDark),
`Ready` (DWORD), `Output`, and `OutputHash` (REG_SZ). Settings includes ScalePercent,
OpacityPercent, Softness, NoisePercent, NoiseType, NoiseDensity, Enabled, and ColorRgb.
`ColorRgb=0x01000000` means “follow Windows accent”; `0x02000000` means “follow the
current Windows theme” (dark → #000000, light → #A0A0A0); other values are 24-bit
fixed RGB. The optional render stamps record the accent RGB or light/dark boolean used
for the current PNG. Older records without a matching stamp remain readable and are
rebuilt if they use the corresponding dynamic sentinel. NoiseSize is ignored and
normalized to 1.
Read-time validation checks the current SID path, readiness, key, dimensions, PNG
signature/IHDR and SHA256. A legacy flat output is copied only when the current user's
exact per-profile HKCU record points to it and its PNG and hash validate. If validation
fails, a usable saved recipe is rendered again; an unrecorded common-root file is
never adopted. The ABI and profile-key format are unchanged.

### Automatic Switching When GS Is Not Running

Only a GlassCompat host process matching the **native OS architecture** optionally
loads `<its own directory>\GlassSettings\GlassSettings.Native.dll`: using an
absolute path, restricted DLL search, reparse-point rejection, loaded-module path
validation, V1 exports, and snapshot version checks. WOW64 hosts and injected
instances do not perform switching. Missing, incompatible, or unloadable Native
is a normal soft-skip: platform installation without GS remains supported, and
installer dependencies/policy are unchanged.

Startup schedules both reconciliation and a theme/accent refresh, including when OG
is already running. The existing top-level host window forwards display/DPI/device,
`WM_THEMECHANGED`, `WM_SYSCOLORCHANGE`, `WM_SETTINGCHANGE`,
`WM_DWMCOLORIZATIONCOLORCHANGED`, and the profile-changed message (including
synchronously delivered messages). The Native helper debounces each signal for 750 ms
and processes it on the next existing host tick (normally within 2 s); the host does
not create a registry watcher. The helper and GS use the same profile decision rule;
see [“OpenGlass Synchronization: One Rule for Startup, Hot-Plug, and Apply”](#openglass-synchronization-one-rule-for-startup-hot-plug-and-apply).

The current profile's ready canvas is accepted only from the current process user's
SID directory, after validating its path, Ready state, PNG signature/IHDR/dimensions,
and SHA256. The Native helper never recognizes or adopts the old flat shared path;
legacy migration is performed by GlassSettings only from the exact HKCU profile
record and verified bytes. Other-user SID paths and unrecorded legacy files are never
treated as ours. Explicitly selecting Default in GS relinquishes management.

When a ready, verified canvas has `Settings.ColorRgb` equal to the accent or theme
sentinel, Native reads the current value (`AccentPalette[3]` with the same registry
fallback order as GS, or `AppsUseLightTheme`). If its render stamp is stale, it uses
WIC to recolor the current PNG while preserving its alpha/texture, stages and hashes
a replacement, and under `Local\\GlassPlatform.ReflectionProfiles` updates both
`OutputHash` copies and the relevant render stamp with `Ready=0` during publication.
It only handles enabled dynamic modes: fixed custom RGB, `CustomColor`, and color
history are untouched. After publication, the helper reconciles the DWM value and
signals `kReloadRenderFlagGlassCore` plus targeted `WM_THEMECHANGED` to DWM; it does
not restart OG or broadcast a colorization wave. Thus the host can update the applied
canvas while the GlassSettings UI is closed.

This host path refreshes an existing verified profile canvas; it does not invoke the
full Settings source renderer when a profile has no ready PNG or its source canvas is
corrupt. In that case the existing reconcile policy still clears an owned stale DWM
value rather than adopting unverified bytes, and GS can regenerate from the saved
source recipe when opened. A no-op `None` decision does not trigger a reload unless
the dynamic PNG was actually republished.

GS uses the existing DesktopEnvironmentWatcher for display, theme, accent, and
wallpaper signals. An open Configure dialog **stays open** when the profile key
changes: the preview is rebuilt in place, and editor values remain unapplied drafts.
Theme/accent events refresh the matching dynamic mode in the picker and preview; a
fixed custom RGB stays unchanged. On the DWM page, a ready dynamic-color canvas is
re-rendered only when its stored accent or theme stamp is stale. The watcher already
debounces/fingerprints the event for 110 ms, so canvas regeneration starts immediately
after that signal; a 250 ms settle retry catches a Windows value that finishes updating
later. This removes the former one-second pre-render wait. If the updated file is the
currently applied path, GS notifies OpenGlass after publication; unchanged canvases are
not refreshed. Additional key checks at Primary, generation, and Apply close race
windows. A subdued resolution/DPI-set badge appears at the preview's bottom right.

## Permissions and ProgramData Security

GlassSettings **does not elevate automatically**. It creates each user's
`Presets\Textured\<SID>` directory with a protected DACL granting Full Control to
that SID, SYSTEM, and Administrators, and Read/Execute to Window Manager
(`S-1-5-90-0`). Newly published PNGs inherit those rights so the injected OpenGlass
DWM process can read them. It does not change the common `Textured` root's ACL or
any other user's directory. Failure to create or secure the SID directory is a
normal generation error; there is no LocalAppData fallback or hidden UAC launch.

Generation requires the process account to have:

- Read access to source resources and write/delete access to the user's TEMP.
- Permission to create/write State under the specified section of its **own HKCU**.
- Traverse access to ProgramData/OpenGlass/Presets and permission to create its SID
  subdirectory under `Textured` (or to create the missing `Textured` root).
- For an existing SID directory, permission to publish/replace its own canvas and
  protect that directory's DACL. A foreign or reparse-point directory is not used.
- OpenGlass/DWM processes reading the output need Read and traverse access. The
  SID-directory DACL grants Read/Execute to the Window Manager group (`S-1-5-90-0`)
  and Full Control to SYSTEM for system components.

The common root's permissions still matter: it must not grant untrusted users broad
Modify or `DELETE_CHILD` access that would let them replace another SID directory.
The current OpenGlass Resources MSI does not explicitly configure ACLs for
`Presets\Textured`: **do not assume the installer grants the required create access
or protects sibling directories**. Check inherited permissions for each installation
and provision the shared root appropriately. The app changes only the current SID
child DACL, never the shared root, binaries, Setup directories, or source collection.
Running from a build does not remove these requirements.

The common ProgramData root remains shared, but newly published canvases are separate
by canonical SID and display-profile key; different users no longer replace one
another's canvases. Profiles and recipes remain in each user's HKCU. The old flat
shared directory is left untouched except for a verified per-user copy; unverified
files are not assigned or deleted. The named mutex serializes publication and Native
reconciliation within a logon session; atomic replacement and hashes protect readers
from partial files. Rolling back a DWM snapshot does not restore an old canvas. If
topology changes while the page is open, GS regenerates from the last-applied recipe.
When the page is closed, Native only reconciles canvases in the current SID directory;
it does not render or migrate legacy flat outputs. A verified legacy profile is
migrated by GS when the reflection page opens. Without a matching HKCU record, a flat
file remains an external path and is not adopted, rewritten, or deleted.

## Code and Verification

Key files: `DwmThemeDetailPage.xaml(.cs)`, `ReflectionSettingsDialog.cs`,
`ReflectionTextureService.cs`, `ReflectionRenderSettings.cs`,
`ReflectionProfilePolicy.cs`, `ReflectionCanvasPath.cs`,
`ReflectionCanvasDirectorySecurity.cs`, `ReflectionPixelEffects.cs`,
`SvgReflectionRenderer.cs`, `ReflectionDesktopPreview.cs`, `PlatformPaths.cs`, shared ABI
`GlassShared/include/ReflectionProfileApi.h`, and native helper
`GlassSettings/Native/ReflectionProfilesNative.cpp`.

Portable checks, run from the repository root:

```sh
python3 GlassSetup/tests/reflection_profiles_contract.py
python3 GlassSetup/tests/reflection_textures_contract.py
python3 GlassSetup/tests/svg_reflections_contract.py
python3 GlassSetup/tests/reflection_settings_contract.py
python3 GlassSetup/tests/spoiler_header_controls_contract.py
python3 GlassSetup/tests/openglass_resources_contract.py
```

Pure pixel-level C# tests (without WinUI or registry access):
`dotnet run --project GlassSetup/tests/ReflectionPixels/ReflectionPixels.csproj`.
Contracts and syntax parsing do not replace compilation or runtime testing. This
project and the Windows runtime were not run in the current environment, which
has no .NET SDK. Release validation still requires Windows x64/x86 builds, SVG.NET
restore, preview/PNG checks in OpenGlass, header resize, reopening the dialog,
cancel behavior, HKCU, AccessDenied/deletion/cleanup, PNG and SVG limits,
multiple monitors, SID-directory ACLs (including attempted cross-user replacement), and same-user concurrent publication.

### Runtime behavior and operational limits

The preview uses the shared `DesktopEnvironmentWatcher`, wallpaper cache, and
composition pipeline; it does not create a separate registry watcher or poll for
changes. Wallpaper updates refresh the cached per-monitor images and glass layer;
reflection PNGs are not regenerated for wallpaper, theme, or accent changes.
Subscriptions and pending async work are canceled when the dialog closes or its
preview is rebuilt. Rendering is serialized and revision-checked so stale work
cannot replace a newer preview.

Display topology changes do not close an open Configure dialog. The preview is
rebuilt in place while editor values remain unapplied drafts; Apply validates that
the captured profile is still current. If rebuilding fails, Apply is disabled and
an error is shown. A new dialog opening reads the recipe for the current profile.

The preview canvas is downsampled for UI display only; the published ProgramData
PNG remains full-size. Do not assign a `CompositionGeometricClip` directly to an
XAML-owned visual: on WinUI 3.2.1 this is known to trigger compositor
`E_NOINTERFACE` / FailFast. Use XAML `RectangleGeometry` clipping for monitor
surfaces. Validate this behavior on Windows; it was not reproduced in the current
environment.

### OpenGlass Synchronization: One Rule for Startup, Hot-Plug, and Apply

GlassSettings keeps OpenGlass aligned with the current display profile. On page
startup, topology change, and explicit Apply, both GS and the optional Native helper
use the same decision policy: `Shared::ReflectionProfiles::Decide` in
`GlassShared/include/ReflectionProfileApi.h`, mirrored by
`ReflectionProfilePolicy.Decide` in
`GlassSettings/Services/ReflectionProfilePolicy.cs`.

Terms:

- **Profile**: `<width>x<height>_DPI<first>_<16 hex>`, derived from full monitor
  rectangles and DPI. Monitor order and physical IDs do not affect the key.
- **Current configuration**: the profile key freshly captured using
  `EnumDisplayMonitors` in a PMv2 context.
- **Recipe**: the current user's HKCU `Textured\Profiles\<key>` record containing
  source, source SHA256, processing settings, and the generated PNG for that profile.
- **Ready canvas**: a PNG in `%PROGRAMDATA%\OpenGlass\Presets\Textured\<SID>`
  passing validation (`Ready=1`, `Version=2`, dimensions match the profile, and file
  SHA256 matches `OutputHash`). SID is not part of `<key>` or the Native ABI.

| State | Action |
|---|---|
| Current-SID profile canvas is ready and already applied | **None**; nothing to synchronize |
| Current-SID profile canvas is ready but another image is applied | **Adopt** the current profile canvas |
| No current-SID canvas exists, our current-SID PNG is applied, and a valid current recipe exists | **Regenerate** from that recipe and apply |
| No current-SID canvas exists, our current-SID PNG is applied, but recipe/source is unavailable | **Clear** our value; OpenGlass uses system reflection |
| Nothing is applied and no current-SID canvas exists | **None**; do not generate |
| A third-party image is applied and no current-SID canvas exists | **None**; do not overwrite or remove it |
| A flat legacy path has an exact HKCU profile record and its PNG/hash validate | GS copies it into this SID directory; Native does not adopt the flat file |
| The flat path is recorded but its bytes fail validation and the recipe is usable | GS renders from the recipe; the legacy bytes are discarded from consideration |
| A flat legacy file has no exact HKCU profile record | Treat it as external; never adopt, copy, or delete it by filename/location |

The target state is the validated canvas for the current profile, unless that exact
canvas is already applied. Our stale value is cleared when regeneration is
impossible; third-party images are preserved until a current-profile canvas is
ready. Once it is ready, it takes precedence so OpenGlass does not display an image
that GS cannot account for.

After a value changes, `ReloadRenderService.NotifyThemeChanged` refreshes OpenGlass
(Native sends targeted `WM_THEMECHANGED` to the `Dwm` window). The reflection
baseline is synchronized so automatic Adopt/Clear/Regenerate is not shown as an
unsaved edit. DWM is written first, then ownership (`Managed`, `ManagedOutput`), so
the next `Read()` resolves against the new profile.

On page startup, GS processes a current profile's recorded legacy flat output: it
copies it only after the exact HKCU record, PNG dimensions and output hash validate;
otherwise it renders again from a usable recipe. It can also regenerate a missing
current-SID canvas when that canvas is the active value. For other missing canvases,
the page offers **Generate Canvas** when a valid recipe exists and otherwise reports
that the source is unavailable. The button calls `ReflectionTextureService.PrepareAsync`
with the saved recipe and then runs the same synchronization policy.

GS entry points include `SynchronizeReflectionProfileAsync` (used by `OnLoaded` and
`RebindReflectionToDisplayAsync`), `ReflectionRenderState.ReadProfileRecord`,
`ReadForOutput`, `ReadRecipeForOutput`, `CanRegenerate`, `AdoptReadyProfile()`, and
`ClearAppliedProfile(active)`. Native uses the shared decision table and recognizes
only the current SID directory. It can recolor and republish an existing verified
canvas for dynamic accent/theme modes without GS, but it does not run the full source
renderer or migrate legacy flat files. It clears a stale current-SID value when a
verified canvas is unavailable; an old flat path remains external until GS verifies
its HKCU record. `Clear` does not delete published PNGs or other profile recipes.
This synchronization does not cancel manual texture selection or Apply; it only adopts
a ready profile canvas.

### Raster Textured Categories (Name Prefixes)

The gallery sorts tiles by filename, so raster textures use category prefixes:

- `Plant`: PlantBlossomWhirl, PlantBranchLines, PlantFeatherSwirl, PlantLeafHatch.
- `Fabric`: FabricCanvasWeave, FabricLinenWeave, FabricJuteWeave.
- `Texture`: TextureCarbonWeave, TextureCrossStitch, TextureDiagonalWeave,
  TextureDiamondLattice, TextureDragonScale, TextureFineDiagonal, TextureFrostWeave,
  TextureHerringbone, TextureHexComb, TextureMicroBasket, TextureMicroGrid,
  TextureOffsetBricks, TextureParquetLines, TexturePinDot, TexturePlainWeave,
  TextureRippleRows, TextureSilverBasket, TextureStripeBasket, TextureSilkHerring,
  TextureTwillWeave.
- `Liquid`: LiquidCausticCells, LiquidCoralMaze, LiquidFineWorms, LiquidInkDots,
  LiquidMetal, LiquidSatinWaves, LiquidWormMaze.
- `Metal`: MetalCrossLinen, MetalScratchGrid, MetalScratchLinen.
- `Collage`: CollageFastFoodLines, CollageOrchardLines.
- `Plaster`: PlasterGrain, PlasterStuccoMist.

OutlineSquares and WavyNet have no category prefix. Existing DWM selections that
refer to a previous Source path can show “source not found” after a source rename
until the texture is selected again.

### Gallery Image Cache and Splash-Screen Preloading

`ThemeImageCatalog` returns gallery items without decoded `Image` data; the shared
`ReflectionImageCache` supplies images (`GlassSettings/Services/ReflectionImageCache.cs`).
This keeps catalog creation on the UI thread from decoding every cover each time
the page opens.

Cache behavior:

- Key: `(full path, length, last-write UTC)`, so a replaced file (such as a new
  profile canvas) does not return the old image.
- Images are created from in-memory bytes (`BitmapImage.SetSource`), not
  `new Uri(path)`. WinUI does not hold the source file open, allowing deletion from
'the gallery context menu.
- Separate caches hold full-size sources and 148×92 thumbnails; texture and SVG
  thumbnails are rasterized once per file version.
- Capacity is at most 96 entries and 64 MiB of source bytes, evicted in insertion
  order. `Invalidate(path)` is called by both the page and catalog after deletion.

Preloading starts in `MainWindow.PrepareShellUnderSplashAsync` via
`ReflectionImageCache.BeginPreload` (fire-and-forget, `Low` priority, with a pause
between files). Directory traversal runs in `Task.Run`; thumbnails and covers are
decoded under the splash screen, so the first page visit and tab switches can use
cached images. Only the currently applied profile canvas is loaded full-size.
Preloading is idempotent and reuses the same cache entries.

The **Default** and system-material tiles are markers (`ThemeImageStyle`): the tile
resolves their images through `ImageStyle`, and the catalog does not decode them.
The property is named `ImageStyle`, not `Style`, because `FrameworkElement.Style`
would bind the base style instead of the marker.

Deletion failures are reported through `Dialog_DeleteThemeImageFailed`. Applying an
image runs under `WindowBusyOverlayService.Push(showProgress: true)`; the gallery
and **Configure** button are disabled while work is in progress. A nesting counter
keeps the overlay visible until the last application completes and is reset when
leaving the page so it cannot remain visible on the next page.
