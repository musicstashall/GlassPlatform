# GlassSettings — Atlas Thumbnail Construction

The thumbnail in the collection card on the **Stylization** page (and the Window layer of the layered Stylization cascade) is a complete closed miniature window assembled from the active `DWMWindow` frame and shadow atlas: top title-bar frame, side window borders, bottom window frame, flush min/max/close caption buttons, and all four outer DWM drop shadows (`SHADOW_TOP`, `SHADOW_LEFT`, `SHADOW_RIGHT`, `SHADOW_BOTTOM`) fitted inside the preview canvas at **1:1** scale.

## Code locations

| Layer | File | Role |
|---|---|---|
| Native generator | `GlassSettings/Native/AtlasPreviewGenerator.{h,cpp}` | Parse `.layout` / theme API, load PNG, compose closed window + shadows (WIC) |
| C# orchestration | `GlassSettings/Services/ThemeImageCatalog.cs` | Preview size (`204×100`), native-layer call, decoding |
| XAML card | `GlassSettings/Controls/AtlasImageTile.{xaml,xaml.cs}` | Checkerboard (`210×106` inside `212×108` tile) + native preview image (`204×100`) |
| Collection grid | `GlassSettings/Pages/Dwm/DwmThemeDetailPage.{xaml,xaml.cs}` | `AtlasItems` layout (`AtlasGridTileWidth = 212`, `MaxAtlasTileColumns = 4`) |
| Layered cascade | `GlassSettings/Controls/StylizationLayeredPreview.{xaml,xaml.cs}` | Window layer (`213×65` window rect at uniform `(7, 7)` → `[7, 7, 220, 72]`; real `SHADOW_*` overflow via `WindowShadowBounds`/`WindowShadowClip` (`340×192`, `CornerRadius="6"`) clipping only outer left/top overhang to the card edge, no card border or `ThemeShadow`) |
| Build integration | `GlassSettings/GlassSettings.csproj` | `BuildGlassSettingsNative`, `CopyNativeDllToOutput`, and `UpToDateCheckInput` for `Native\*.{cpp,h,vcxproj}` + `GlassSettings.Native.dll` |
| Glass brush | `GlassSettings/Resources/PreviewBrushes.xaml` | `PreviewGlassFillBrush` (`#59AECCE6`, mirrored in `FillGlassSubstrate`) |

## Atlas inputs

- **PNG** — one sheet containing `DWMWindow` parts (either a `.png` file on disk or `TMT_DISKSTREAM` from the active `.msstyles` in `GlassSettings_GenerateCurrentThemeAtlasPreview`).
- **`.layout`** — text file with `partId;stateId;propId=v0,v1,v2,v3` records (leading whitespace and trailing `#` comments are ignored; negative margins are supported):
  - `propId=8002` (`TMT_ATLASRECT`) — part rectangle in the atlas;
  - `propId=3601` (`TMT_SIZINGMARGINS`) — 9-grid margins (`cxLeftWidth, cxRightWidth, cyTopHeight, cyBottomHeight`);
  - `propId=3602` (`TMT_CONTENTMARGINS`) — top/bottom corner cap width (`TOPFRAME.cxLeftWidth`) and glyph content insets (button backgrounds);
  - `RS1Compatibility=1` — part numbering above 10 is offset by `+1` (normalized to the Windows 10 scheme).

Only active `DWMWindow` frame and shadow parts (parts 1–91) are used. `INACTIVE/DARK/SQUEEGEE/SMALL*` are ignored. Key IDs are in `AtlasPreviewGenerator.h`:

| Part | ID | Purpose |
|---|---:|---|
| `FRAMETOP_ACTIVE` / `FRAMETOP_INACTIVE` | 46 / 44 | Top frame & title-bar strip |
| `FRAMELEFT` / `FRAMERIGHT` | 31 / 33 | Left and right window borders (between caption and bottom frame) |
| `FRAMEBOTTOM` | 1 | Bottom window frame strip |
| `SHADOW_TOP` / `SHADOW_LEFT` / `SHADOW_RIGHT` / `SHADOW_BOTTOM` | 47 / 32 / 34 / 2 | Active window outer drop shadows (uDWM `UpdatePinnedParts`) |
| `MAXBUTTON` / `MINBUTTON` / `CLOSEBUTTON` | 5 / 3 / 7 | Button background slots (left-end / middle / right-end) |
| `GLYPH_MIN96` / `GLYPH_MAX96` / `GLYPH_CLOSE96` | 23 / 19 / 11 | Button glyphs (96 DPI, with higher-DPI fallbacks) |

## Multi-state parts and uDWM 1 px trim

In `DWMWindow` (`uDWM.dll`), part rects are vertical strips with fixed state counts:

- **Frames** (`46`, `44`, `31`, `33`, `1`) and **shadows** (`47`, `32`, `34`, `2`): **2 states** (`Active`, `Inactive`).
- **Caption buttons** (`5`, `3`, `7`, fallbacks) and **glyphs** (`23`, `19`, `11`, fallbacks): **4 states** (`Normal`, `Hot`, `Pushed`, `Disabled`).

`GetAtlasStateRect` divides the strip height by the fixed state count and applies uDWM's standard `InflateRect(-1, -1)` trim (when `width > 2 && height > 2`), removing the 1 px UV-clamp atlas padding so pixel dimensions match `TMT_SIZINGMARGINS` and `TMT_CONTENTMARGINS` 1:1.

**Group-level button state selection:** the preview defaults to state `0` (`Normal`), matching a real active window (in Windows 10 all 3 button backgrounds are transparent and only glyphs show; in Windows 8.1 only Close has a red fill while Min/Max are glyphs). Only when **all 3 backgrounds and all 3 glyphs** have no visible alpha (`alpha < 8`) in state `0` (such as *The Red Theme*, where buttons appear only on hover) does the entire button group advance together to the first visible state (`1` = `Hot`).

## Window and shadow layout (`DrawWindowShadows` + `DrawFrameChrome`)

`CompositePreview` supports two sizing modes while keeping **1:1** 96 DPI Windows 10/11 DWM chrome metrics (`captionHeight = min(30, winH)`, `46 px` buttons, native border widths `cxLeft`/`cxRight`, native bottom height `cyBottom`):

- **Contained canvas (`shadowsOutsideTarget = false`, collection tiles `204×100`):** fits **all parts — frame, caption buttons, bottom border, and all 4 shadows — inside `[0..targetWidth, 0..targetHeight]`**.
- **Overflow shadows (`shadowsOutsideTarget = true`, layered cascade `213×65` at `(7, 7)` via `GlassSettings_GenerateAtlasPreviewWindow` / `GlassSettings_GenerateCurrentThemeAtlasPreviewWindow`):** `targetWidth×targetHeight` is the **window rectangle itself without shadows**; the output bitmap expands by the actual 1:1 visible shadow margins (`outShadowInsets`, capped at 64 px) so the real `SHADOW_*` strips extend outside the `213×65` window (`Canvas.Left = AtlasWindowOffsetX - ShadowLeft`, `Canvas.Top = AtlasWindowOffsetY - ShadowTop`) inside `WindowShadowBounds`/`WindowShadowClip` (`340×192`, `CornerRadius="6"`), clipping only left/top shadow overhang at the card perimeter while keeping right/bottom shadows fully visible inside `[0, 0, 250, 102]`.

Layout steps:

1. **Visible shadow measurement (`MeasureShadowVisibleExtent`):** scans each shadow part from its window-facing edge outward (`alpha >= 2`) so invisible `alpha == 0..1` PNG padding (for example, *Windows 10*'s nominal 25–26 px shadow strips whose visible fade is 14–20 px) does not steal window space or inflate overflow bounds. Horizontal extents `visL` and `visR` take the maximum across `SHADOW_LEFT`/`SHADOW_RIGHT` **and** the left/right corner segments (`nomL`/`nomR`) of `SHADOW_TOP` and `SHADOW_BOTTOM` so overflow bitmaps never hard-clip wider horizontal shadow corners.
2. **Shadow margins:**
   - In **contained mode**, when any shadow part has visible pixels, desired outer margins are `max((15, 19, 14, 20), (visL, visR, visT, visB))` for `(L, R, T, B)`. On the `204×100` collection canvas, every bundled atlas gets the exact same **`170×66`** window rect (`[15, 14, 185, 80]`) with 100% unclipped 1:1 shadows — keeping adjacent tiles visually uniform across the 4-column grid. On tight contained canvases, `minWinW = 3×46 + rightInset + cxLeft + 16` and `minWinH = 30 + 14 + rawBotH` are reserved and only the outer shadow band compresses smoothly.
   - In **overflow mode**, `use* = clamp(vis*, 0, 64)` (or `0` when `!hasAnyShadow`), `winRect = [useL, useT, useL + targetWidth, useT + targetHeight]`, and `outSize = (targetWidth + useL + useR) × (targetHeight + useT + useB)` — every side renders 1:1 without compression.
3. **Shadow pinning (`DrawWindowShadows`):** matches uDWM `CTopLevelWindow::UpdatePinnedParts`:
   - `SHADOW_LEFT` (`32`): `[winL - dstL, winT, winL, winB]` (9-grid via `3601`);
   - `SHADOW_RIGHT` (`34`): `[winR, winT, winR + dstR, winB]` (9-grid via `3601`);
   - `SHADOW_TOP` (`47`): `[winL - dstL, winT - dstT, winR + dstR, winT]` (3-part aligned at `winL`/`winR`);
   - `SHADOW_BOTTOM` (`2`): `[winL - dstL, winB, winR + dstR, winB + dstB]` (3-part aligned at `winL`/`winR`).
4. **Closed 8-part frame (`DrawFrameChrome`):** matches uDWM `CTopLevelWindow::GetNCAreaHelper`:
   - Both `TOPFRAME` (`46` / `44`) and `FRAMEBOTTOM` (`1`) are split horizontally by `cxCap = TOPFRAME.3602.cxLeftWidth` (`DrawHorizontalFrameStrip`) into `LeftCorner`, `Middle` (using residual horizontal `3601` `max(0, strip.3601 - cxCap)`), and `RightCorner` (using horizontal `3601` from `FRAMELEFT`/`FRAMERIGHT` and vertical `3601` from the strip).
   - Between `winT + captionHeight` and `winB - cyBottom`, `FRAMELEFT` (`31`) and `FRAMERIGHT` (`33`) frame the transparent client area.
5. **Rounded-corner handling (`DetectRoundedCornerShadowCuts` + `ClearRoundedCornerMask` + `FillTransparentCornerShadowNotches`):**
   - On Aero atlases with rounded corners (*Windows Vista Aero*, *Windows 7 Aero*, *Rounded Corners*), the baked outer shadow pixels inside `TOPFRAME` and `FRAMEBOTTOM` are preserved because they merge seamlessly into `SHADOW_*`; the corner masks clip only the glass substrate and reflection layer **before** shadows and chrome are drawn, preventing blue tint or reflection streaks from leaking behind the rounded arc.
   - On rounded atlases whose corner pixels are transparent `A=0` despite having `SHADOW_*` parts (*Windows 7 Basic*), `FillTransparentCornerShadowNotches` fills remaining `A=0` corner pixels with the average of the adjacent outer shadow pixels.
   - On shadowless custom atlases (`!hasAnyShadow`), `ClearRoundedCornerMask` runs after chrome rendering so baked dark triangles outside rounded corners are cleared cleanly.

## 9-grid and filtered blitting

- **`BlitNineGrid`** implements uDWM's `GetNineGridLayout`: when `marginStart + marginEnd > length`, both inner dividers collapse proportionally to `length * marginStart / (marginStart + marginEnd)`. When a source center row/column collapses to `0 px` while the destination center is non-empty (for example, *Rounded Corners* `TOPFRAME`), it clamps to the adjacent 1 px boundary row/column, matching GPU edge-clamping.
- **`BlitStretch`** clips safely to the preview bounds and works in premultiplied `32bpp PBGRA`:
  - exact 1:1 copy when `srcSize == dstSize` (keeps 1 px bevels razor-sharp);
  - area-averaging when downscaling by more than `2×` on either axis (smooth Aero glass highlights);
  - bilinear filtering otherwise.

## Caption buttons and glyphs

Buttons are laid out **flush right-to-left** with zero inter-button gaps, matching Windows 10 / OpenGlass DWM geometry:

- **Slot order** (left to right): `MIN` (background `part 5` + glyph `23`), `MAX` (background `part 3` + glyph `19`), `CLOSE` (background `part 7` + glyph `11`). In `DWMWindow`, `part 5` holds the rounded left-end background and `part 3` holds the flat middle background; legacy constant names `DWMW_MAXBUTTON` (`5`) and `DWMW_MINBUTTON` (`3`) are preserved in `AtlasPreviewGenerator.h` and mapped to slots in `CompositePreview`.
- **Geometry:** `rightInset = max(4, cxRight - 2)`, `buttonTop = winT + ((captionHeight >= 16) ? 1 : 0)`, `buttonHeight = max(1, captionHeight - (buttonTop - winT) - 1)`. Each button uses **1:1 Windows 10 width (`46 px`)** on both `213×65` cascade previews and `204×100` collection tiles (scaling down only when three buttons cannot physically fit between `cxLeft + 4` and `winW - rightInset`).
- **Background:** rendered with `BlitNineGrid` using the part's `TMT_SIZINGMARGINS` (`3601`) — no bounding-box trimming, so joined capsules and subtle edge offsets stay intact.
- **Glyph:** centered without trimming inside the button's `TMT_CONTENTMARGINS` (`3602`) content rectangle (falling back to zero margins if `availW ≤ 0` or `availH ≤ 0`), scaled down only when necessary (`scale ≤ 1.0`, never upscaled). Keeping the untrimmed glyph rect preserves the theme author's vertical baseline alignment across `-`, `□`, and `✕`.

## Image layers and composition

Native `CompositePreview` composes four layers bottom to top on a transparent `32bpp PBGRA` canvas (`204×100` contained for `AtlasImageTile`; `213×65` window rect + overflow shadow margins for `StylizationLayeredPreview`):

1. **Glass substrate + reflection** (collection tiles only, when `reflectionAlphaPercent > 0`) — translucent `#59AECCE6` tint (`FillGlassSubstrate`) + PNG resource `102` (type `"PNG"`) from `OpenGlass.dll` copied 1:1 strictly inside `[winL..winR, winT..winB]`, clipped to the rounded corner masks.
2. **Outer shadows** (`SHADOW_LEFT`, `SHADOW_RIGHT`, `SHADOW_TOP`, `SHADOW_BOTTOM`) pinned flush around `[winL, winT, winR, winB]`.
3. **Closed frame chrome** (`TOPFRAME` 3-part split + `FRAMELEFT` + `FRAMERIGHT` + `FRAMEBOTTOM` 3-part split), plus transparent corner-notch shadow fill (or shadowless outer-corner cleanup).
4. **Caption buttons + glyphs** (flush right-to-left, 9-grid backgrounds + content-centered glyphs).

The client area between the title bar, side borders, and bottom frame stays translucent so the checkerboard (in `AtlasImageTile`) or underlying cascade layers (in `StylizationLayeredPreview`) show through.

**`OpenGlass.dll` is required** when `reflectionAlphaPercent > 0` (collection tiles). Its path is resolved by `PlatformPaths.OpenGlassDllPath`. If the DLL is unavailable, collection tiles fall back to their placeholder state.

## XAML card (`AtlasImageTile`)

`AtlasImageTile` (`212×108`, inner clip `210×106`) layers:

1. `CheckerboardImage` — transparency indicator (`210×106`).
2. `PreviewRect` — centered container holding `PreviewImage` (`204×100`, `Stretch="None"`).

Because the native PNG renders both the corner-clipped `#59AECCE6` glass substrate and the atlas's own `SHADOW_*` drop shadows, `AtlasImageTile` no longer wraps `PreviewImage` in a full-bounds XAML `AcrylicSubstrate` rectangle or synthetic WinUI `ThemeShadow` (which would otherwise draw a blue box outside the shadows and create double shadows).

## Troubleshooting reference

| Symptom | Cause / resolution |
|---|---|
| Visual changes in `AtlasPreviewGenerator.cpp` do not appear after incremental VS Build/F5 | `GlassSettings.csproj` must list `Native\*.cpp;Native\*.h;Native\*.vcxproj` and `GlassSettings.Native.dll` as `<UpToDateCheckInput>` so VS Fast Up-To-Date Check triggers `BuildGlassSettingsNative` and `CopyNativeDllToOutput` |
| Horizontal shadows clipped at left/right corners or step visibly against side shadows | `visL`/`visR` must include the `nomL`/`nomR` corner segments of `SHADOW_TOP`/`SHADOW_BOTTOM`, and the atlas PNG's `SHADOW_LEFT`/`SHADOW_RIGHT` strips must match `SHADOW_TOP`/`SHADOW_BOTTOM` at the corner seams |
| 1 px dark/bright halo around buttons or misaligned 9-grid edges | Missing uDWM `InflateRect(-1, -1)` trim per state slice |
| Blue glass tint or dark triangles sticking out behind rounded Aero corners | Glass substrate/reflection not clipped by `DetectRoundedCornerShadowCuts` before drawing `SHADOW_*` and chrome, or XAML `AcrylicSubstrate` spanning the shadow margin |
| 1 px bright pinprick at top corners of *Windows 7 Basic* | `TOPFRAME` corner pixel is `A=0` without baked shadow → filled smoothly by `FillTransparentCornerShadowNotches` |
| Stretched bottom corners on `FRAMEBOTTOM` (*Vista Aero*, *Win7 Aero*, *Rounded Corners*) | `FRAMEBOTTOM` (`part 1`) drawn as a single 9-grid instead of splitting at `cxCap = TOPFRAME.3602.cxLeftWidth` |
| Transparent gap on the left of `TOPFRAME`/`FRAMEBOTTOM` (Crystalight / Win8) | Center slice used raw `strip.3601` instead of `max(0, strip.3601 - cxCap)` |
| Transparent body in `Rounded Corners` caption | `cyTopHeight == srcHeight` collapsed center row without 1 px edge-clamp |
| Rounded edge appears on middle button | `part 3` / `part 5` slots swapped → `part 5` left (`MIN`), `part 3` middle (`MAX`) |
| Gaps between buttons or misaligned `-` / `□` / `✕` baselines | Trimming opaque bbox (`ContentBBox`) instead of 9-grid + untrimmed `3602` glyph centering |
| Buttons all blank (*The Red Theme*) | All 3 buttons + glyphs transparent in `Normal` → group fallback to first visible state (`Hot`) |
| Only `CLOSE` has a fill (*Windows 8.1*) or none (*Windows 10*) | Expected — matches real active Windows DWM frames; do not promote individual buttons to `Hot` |

## Related

`CompositePreview` is also reused in the Stylization page's cascade (the Window layer for the current visual style is built via the theme API, without `.layout` / `.png` files on disk): [layered Stylization preview](GlassSettings-stylization-layered-preview.md).
