# GlassSettings — Atlas Thumbnail Construction

The thumbnail in the collection card on the **Stylization** page (and the Window layer of the layered Stylization cascade) is a miniature window assembled from the active `DWMWindow` frame atlas: top title-bar frame, side window borders, and flush min/max/close caption buttons on a transparent background (checkerboard and glass show through the client area).

## Code locations

| Layer | File | Role |
|---|---|---|
| Native generator | `GlassSettings/Native/AtlasPreviewGenerator.{h,cpp}` | Parse `.layout` / theme API, load PNG, compose preview (WIC) |
| C# orchestration | `GlassSettings/Services/ThemeImageCatalog.cs` | Preview size, native-layer call, decoding |
| XAML card | `GlassSettings/Controls/AtlasImageTile.{xaml,xaml.cs}` | Checkerboard + glass + image (`170×38`) |
| Layered cascade | `GlassSettings/Controls/StylizationLayeredPreview.{xaml,xaml.cs}` | Window layer (`220×72`, no baked reflection) |
| Glass brush | `GlassSettings/Resources/PreviewBrushes.xaml` | `PreviewGlassFillBrush` |

## Atlas inputs

- **PNG** — one sheet containing `DWMWindow` parts (either a `.png` file on disk or `TMT_DISKSTREAM` from the active `.msstyles` in `GlassSettings_GenerateCurrentThemeAtlasPreview`).
- **`.layout`** — text file with `partId;stateId;propId=v0,v1,v2,v3` records (leading whitespace and trailing `#` comments are ignored; negative margins are supported):
  - `propId=8002` (`TMT_ATLASRECT`) — part rectangle in the atlas;
  - `propId=3601` (`TMT_SIZINGMARGINS`) — 9-grid margins (`cxLeftWidth, cxRightWidth, cyTopHeight, cyBottomHeight`);
  - `propId=3602` (`TMT_CONTENTMARGINS`) — top-corner cap width (`TOPFRAME.cxLeftWidth`) and glyph content insets (button backgrounds);
  - `RS1Compatibility=1` — part numbering above 10 is offset by `+1` (normalized to the Windows 10 scheme).

Only the active `DWMWindow` frame (parts 1–91) is used. `INACTIVE/SHADOW/DARK/SQUEEGEE/SMALL*` are ignored. Key IDs are in `AtlasPreviewGenerator.h`:

| Part | ID | Purpose |
|---|---:|---|
| `FRAMETOP_ACTIVE` / `FRAMETOP_INACTIVE` | 46 / 44 | Top frame & title-bar strip |
| `FRAMELEFT` / `FRAMERIGHT` | 31 / 33 | Left and right window borders (below caption) |
| `MAXBUTTON` / `MINBUTTON` / `CLOSEBUTTON` | 5 / 3 / 7 | Button background slots (left-end / middle / right-end) |
| `GLYPH_MIN96` / `GLYPH_MAX96` / `GLYPH_CLOSE96` | 23 / 19 / 11 | Button glyphs (96 DPI, with higher-DPI fallbacks) |

## Multi-state parts and uDWM 1 px trim

In `DWMWindow` (`uDWM.dll`), part rects are vertical strips with fixed state counts:

- **Frames** (`46`, `44`, `31`, `33`, `1`): **2 states** (`Active`, `Inactive`).
- **Caption buttons** (`5`, `3`, `7`, fallbacks) and **glyphs** (`23`, `19`, `11`, fallbacks): **4 states** (`Normal`, `Hot`, `Pushed`, `Disabled`).

`GetAtlasStateRect` divides the strip height by the fixed state count and applies uDWM's standard `InflateRect(-1, -1)` trim (when `width > 2 && height > 2`), removing the 1 px UV-clamp atlas padding so pixel dimensions match `TMT_SIZINGMARGINS` and `TMT_CONTENTMARGINS` 1:1.

**Group-level button state selection:** the preview defaults to state `0` (`Normal`), matching a real active window (in Windows 10 all 3 button backgrounds are transparent and only glyphs show; in Windows 8.1 only Close has a red fill while Min/Max are glyphs). Only when **all 3 backgrounds and all 3 glyphs** have no visible alpha (`alpha < 8`) in state `0` (such as *The Red Theme*, where buttons appear only on hover) does the entire button group advance together to the first visible state (`1` = `Hot`).

## Frame chrome (`DrawFrameChrome`)

Caption height matches real 96 DPI Windows 10/11 DWM **1:1** (`captionHeight = min(30, outHeight)` — `30 px` on both `170×38` collection tiles and `220×72` cascade previews, shrinking only if the target canvas is shorter than `30 px`). Left/right border widths (`cxLeft`, `cxRight`) come from the trimmed widths of `FRAMELEFT` (`31`) and `FRAMERIGHT` (`33`), clamped to `[1, outWidth / 4]`.

`TOPFRAME` is split horizontally into three uDWM pieces using `cxCap = TOPFRAME.3602.cxLeftWidth` (fallback `min(cxLeft, tw / 3)`, capped below `tw / 2`):

1. **`PartTopLeft`** (`[0, cxCap)`) → `(0, 0, cxLeft, captionHeight)` with horizontal `3601` from `FRAMELEFT` and vertical `3601` from `TOPFRAME`.
2. **`PartTop`** (`[cxCap, tw - cxCap)`) → `(cxLeft, 0, outWidth - cxLeft - cxRight, captionHeight)` with residual horizontal `3601` (`max(0, top.3601 - cxCap)`) and vertical `3601` from `TOPFRAME`. Subtracting `cxCap` avoids collapsing the center slice when `cxCap == top.3601.cxLeftWidth` (Windows 8 / Crystalight frames).
3. **`PartTopRight`** (`[tw - cxCap, tw)`) → `(outWidth - cxRight, 0, cxRight, captionHeight)` with horizontal `3601` from `FRAMERIGHT` and vertical `3601` from `TOPFRAME`.

**Rounded-corner outer-shadow cleanup (`DetectRoundedCornerShadowCuts` + `ClearRoundedCornerMask`):** Aero atlases with rounded top corners (*Windows Vista Aero*, *Windows 7 Aero*, *Rounded Corners*) store semi-transparent dark drop-shadow pixels outside the rounded border arc in `TOPFRAME` (on a live desktop those blend into the surrounding `SHADOW` parts `32/34/47`, but on a standalone rectangular preview they appear as dark square corners behind the curve). When a corner pixel's alpha is strictly below `80%` of the straight outer border alpha, outer dark pixels outside the 1 px rounded border ridge are cleared to transparent `(0, 0, 0, 0)` on the preview canvas (also removing the glass reflection layer behind those corner pixels). Square-corner themes (`cornerA == edgeA`) are untouched.

Below `captionHeight`, `FRAMELEFT` and `FRAMERIGHT` are drawn via 9-grid down to `outHeight`, continuing the side borders seamlessly around the transparent client area.

## 9-grid and filtered blitting

- **`BlitNineGrid`** implements uDWM's `GetNineGridLayout`: when `marginStart + marginEnd > length`, both inner dividers collapse proportionally to `length * marginStart / (marginStart + marginEnd)`. When a source center row/column collapses to `0 px` while the destination center is non-empty (for example, *Rounded Corners* `TOPFRAME`), it clamps to the adjacent 1 px boundary row/column, matching GPU edge-clamping.
- **`BlitStretch`** clips safely to the preview bounds and works in premultiplied `32bpp PBGRA`:
  - exact 1:1 copy when `srcSize == dstSize` (keeps 1 px bevels razor-sharp);
  - area-averaging when downscaling by more than `2×` on either axis (smooth Aero glass highlights);
  - bilinear filtering otherwise.

## Caption buttons and glyphs

Buttons are laid out **flush right-to-left** with zero inter-button gaps, matching Windows 10 / OpenGlass DWM geometry:

- **Slot order** (left to right): `MIN` (background `part 5` + glyph `23`), `MAX` (background `part 3` + glyph `19`), `CLOSE` (background `part 7` + glyph `11`). In `DWMWindow`, `part 5` holds the rounded left-end background and `part 3` holds the flat middle background; legacy constant names `DWMW_MAXBUTTON` (`5`) and `DWMW_MINBUTTON` (`3`) are preserved in `AtlasPreviewGenerator.h` and mapped to slots in `CompositePreview`.
- **Geometry:** `rightInset = max(4, cxRight - 2)`, `buttonTop = (captionHeight >= 16) ? 1 : 0`, `buttonHeight = max(1, captionHeight - buttonTop - 1)`. Each button uses **1:1 Windows 10 width (`46 px`)** on both `220×72` cascade previews and `170×38` collection tiles (scaling down only when three buttons cannot physically fit between `cxLeft + 4` and `outWidth - rightInset`).
- **Background:** rendered with `BlitNineGrid` using the part's `TMT_SIZINGMARGINS` (`3601`) — no bounding-box trimming, so joined capsules and subtle edge offsets stay intact.
- **Glyph:** centered without trimming inside the button's `TMT_CONTENTMARGINS` (`3602`) content rectangle (falling back to zero margins if `availW ≤ 0` or `availH ≤ 0`), scaled down only when necessary (`scale ≤ 1.0`, never upscaled). Keeping the untrimmed glyph rect preserves the theme author's vertical baseline alignment across `-`, `□`, and `✕`.

## Image layers and composition

Native `CompositePreview` composes layers bottom to top on a transparent `32bpp PBGRA` canvas (`170×38` for `AtlasImageTile`, `220×72` for `StylizationLayeredPreview`):

1. **Glass reflection** (when `reflectionAlphaPercent > 0`) — PNG resource `102` (type `"PNG"`) from `OpenGlass.dll`, copied 1:1 from `(0, 0)`.
2. **Frame chrome** (`TOPFRAME` 3-part split + `FRAMELEFT` + `FRAMERIGHT`).
3. **Caption buttons + glyphs** (flush right-to-left, 9-grid backgrounds + content-centered glyphs).

The client area below the title bar remains transparent so the checkerboard and glass substrate show through.

**`OpenGlass.dll` is required** when `reflectionAlphaPercent > 0` (collection tiles). Its path is resolved by `PlatformPaths.OpenGlassDllPath`. If the DLL is unavailable, collection tiles fall back to their placeholder state.

## XAML card and glass

`AtlasImageTile` layers these elements in a `Grid`:

1. `CheckerboardImage` — transparency indicator (178×92).
2. `PreviewRect` — thumbnail rectangle (`AcrylicSubstrate` + `PreviewImage`), raised on Z (`Translation="0,0,18"`) and casting `ThemeShadow` onto the checkerboard:
   - `AcrylicSubstrate` (`Rectangle`, corner radius 4) filled with `PreviewGlassFillBrush`;
   - `PreviewImage` — the thumbnail (`Stretch="None"`).

The “glass” is a translucent fill (`SolidColorBrush`, e.g. `#59AECCE6`), **without blur**, so the checkerboard remains legible through it.

## Troubleshooting reference

| Symptom | Cause / resolution |
|---|---|
| 1 px dark/bright halo around buttons or misaligned 9-grid edges | Missing uDWM `InflateRect(-1, -1)` trim per state slice |
| Dark square corners sticking out behind rounded Aero corners (*Vista Aero*, *Win7 Aero*, *Rounded Corners*) | Baked outer window shadow in `TOPFRAME` outside the rounded arc → cleared by `DetectRoundedCornerShadowCuts` + `ClearRoundedCornerMask` |
| Transparent gap on the left of `TOPFRAME` (Crystalight / Win8) | `PartTop` used raw `top.3601` instead of `max(0, top.3601 - cxCap)` |
| Transparent body in `Rounded Corners` caption | `cyTopHeight == srcHeight` collapsed center row without 1 px edge-clamp |
| Rounded edge appears on middle button | `part 3` / `part 5` slots swapped → `part 5` left (`MIN`), `part 3` middle (`MAX`) |
| Gaps between buttons or misaligned `-` / `□` / `✕` baselines | Trimming opaque bbox (`ContentBBox`) instead of 9-grid + untrimmed `3602` glyph centering |
| Buttons all blank (*The Red Theme*) | All 3 buttons + glyphs transparent in `Normal` → group fallback to first visible state (`Hot`) |
| Only `CLOSE` has a fill (*Windows 8.1*) or none (*Windows 10*) | Expected — matches real active Windows DWM frames; do not promote individual buttons to `Hot` |

## Related

`CompositePreview` is also reused in the Stylization page's cascade (the Window layer for the current visual style is built via the theme API, without `.layout` / `.png` files on disk): [layered Stylization preview](GlassSettings-stylization-layered-preview.md).
