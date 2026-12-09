# GlassSettings — Atlas Thumbnail Construction

The thumbnail in the collection card on the **Stylization** page is a miniature window assembled from parts of the active `DWMWindow` frame atlas: title bar + min/max/close buttons. It shows the actual theme artwork at 1:1 scale on a transparent background (the checkerboard indicator and glass are visible beneath it).

## Code locations

| Layer | File | Role |
|---|---|---|
| Native generator | `GlassSettings/Native/AtlasPreviewGenerator.{h,cpp}` | Parse `.layout`, load PNG, compose preview (WIC) |
| C# orchestration | `GlassSettings/Services/ThemeImageCatalog.cs` | Preview size, native-layer call, cache |
| XAML card | `GlassSettings/Controls/AtlasImageTile.{xaml,xaml.cs}` | Checkerboard + glass + image |
| Glass brush | `GlassSettings/Resources/PreviewBrushes.xaml` | `PreviewGlassFillBrush` |

## Atlas inputs

- **PNG** — one large sheet containing parts for all theme classes.
- **`.layout`** — text file with `partId;stateId;propId=l,t,r,b` records:
  - `propId=8002` (`TMT_ATLASRECT`) — part rectangle in the atlas;
  - `propId=3601` (`TMT_SIZINGMARGINS`) — sizing margins (not currently needed for composition);
  - `RS1Compatibility=1` — part numbering above 10 is offset by +1 (normalized to the Windows 10 scheme).

Only the active `DWMWindow` frame (parts 1–91) is used. `INACTIVE/SHADOW/DARK/SQUEEGEE/SMALL*` are ignored. Key IDs are in `AtlasPreviewGenerator.h`:

| Part | ID | Purpose |
|---|---:|---|
| `FRAMETOP_ACTIVE` | 46 | Title-bar strip (background) |
| `MINBUTTON` / `MAXBUTTON` / `CLOSEBUTTON` | 3 / 5 / 7 | Button backgrounds |
| `GLYPH_MIN96` / `GLYPH_MAX96` / `GLYPH_CLOSE96` | 23 / 19 / 11 | Button glyphs (96 DPI) |

## Multi-state parts

A part's `ATLASRECT` is a **vertical strip** containing N equal-height slices: NORMAL / HOT / PUSHED / DISABLED. The layout `stateId` is always `0`, so state count is inferred geometrically (`DetectStateCount`: divisors of height, slice ≥ 4 px).

`NormalOrFallbackStateRect` selects the drawing slice:

1. Use NORMAL (top slice, index 0).
2. If it is nearly empty (`MeanAlpha ≤ 6`), fall back to the most opaque slice (`MostOpaqueStateRect`). This handles themes with transparent NORMAL, such as The Red Theme.

Use NORMAL by default to keep button spacing and height consistent; HOT can include a glow and different bounds.

## Theme-dependent button semantics

The button type is detected dynamically from background opacity (`MeanAlpha(bg) > 8`):

- **Standard themes** (winxp, AEROTUNE, Win7, …): button background (3/5/7) is visible, with a small glyph (23/19/11) drawn over it. Cell width is the background-slice width.
- **Face-art themes** (Aero Glow …): the background is transparent and the glyph part contains the **entire button**, including its symbol. Draw the face at its native size (`ContentBBox`) with no gaps; cell width equals face width.

**Button order/backgrounds:** left to right is min, max, close. In the atlases, background parts 3 and 5 have reversed corner shapes: the rounded-left group end is in `part 5`, and the flat one in `part 3`. Use `part 5` for the left/min button and `part 3` for the center/max button. Buttons are inset 2 px down and left so their edges do not cover the title-bar edges.

## Button height: stretch or preserve native size

Content is always **centered horizontally in its cell** (cell width = slice width). This avoids buttons touching in themes with asymmetric margins (for example, Version 2, where MAX is right-aligned and CLOSE left-aligned). Vertical sizing depends on the opaque body geometry (`ContentBBox`):

- **Glass pill** (VistaAero, all Win7, win8.1): body is near the top of the slice (`topOff ≤ 2`) with only a small transparent bottom skirt (`botSkirt ≤ 40%` of slice height). Stretch it **vertically** to the full cell/slice height; otherwise it renders about half-height (e.g. VistaAero body 15 px in a 22 px slice).
- **Ready-made button** (AEROTUNE, XP, Version 2, Bupa): body is already correctly sized, centered, or has an intentional large skirt. Draw at **native 1:1 height**; stretching would distort pixel art.

Formula: `stretchFill = (topOff ≤ 2) && (botSkirt·5 ≤ sliceH·2)`. Center the cell vertically in the title-bar strip. For standard themes, center the glyph within the actual button body at native size.

## Title-bar strip (`FRAMETOP`)

`DrawCaptionFill` uses the NORMAL `FRAMETOP` slice (active 46 / inactive 44).

**Vertical sizing:** use a three-slice layout from `TMT_SIZINGMARGINS`: draw `cyTop` / `cyBottom` (thin 3D highlight/shadow edges) at **1:1 height** without blur (e.g. VistaAero `cyTop=6, cyBottom=2`); stretch the center vertically to the strip height.

**Horizontal sizing:** `cxLeft` / `cxRight` margins for caption parts are unreliable (they falsely stretch side edges and crop window corners), so width is based on the actual slice width instead:

- **Wide title bar** (`sw > outWidth`, VistaAero/Win7 = 827 px): three-slice. Copy left/right corners, each about the slice height, **1:1** (rounded window corners and active edge); take the center from the **middle of the source at 1:1 (crop)** to keep highlights and 3D edges crisp.
- **Narrow title bar** (`sw ≤ outWidth`): copy left and right halves **1:1**, stretching a single center pixel between them. This preserves edge/corner artwork (WinXP rounding, Version 2 inverted-U-shaped lines).

The preview shows **only actual atlas content**. Nothing is simulated: if an atlas has a square title bar (Bupa Dark 3 has square `FRAMETOP`; Windows 11 creates rounded corners in the actual window), the thumbnail is square too.

The caption strip is `FRAMETOP`'s narrow colored inverted-U-shaped lines in themes without a drawn title bar (Version 2 and most themes); the window body remains transparent.

`captionHeight = max(button-cell heights, FRAMETOP height)`, capped at the canvas height. The title bar fills the strip and aligns with the buttons.

## Image layers and composition

The output size is fixed (`ThemeImageCatalog`): **170×38 px**, keeping thumbnails aligned and fitting the card. Native `CompositePreview` composes these layers bottom to top:

1. **Glass reflection** — PNG resource `102` (type `"PNG"`) from `OpenGlass.dll`. Copy from the upper-left corner at 1:1 into `(0,0)`. Its corner is highly translucent (alpha ≤ ~22), providing a soft highlight without obscuring the checkerboard.
2. **Title bar** (`FRAMETOP`) — aligned to the top (`yOffset = 0`).
3. **Buttons + glyphs** — placed side by side and aligned **right**, inset 2 px down and left so button edges do not cover the title-bar top/right edges.

The area below the title bar is a transparent window body (checkerboard and reflection remain visible through it). All blits use premultiplied alpha (`32bpp PBGRA`, WIC); upper layers blend over lower ones. The final PNG is cached.

**`OpenGlass.dll` is required.** Its path is resolved by `OpenGlassVersionService.ResolveOpenGlassDllPath()` (BWM registry → configured fallback → next to the EXE). If the DLL is unavailable, the thumbnail is not generated and the card shows its default (hatching + icon).

## XAML card and glass

`AtlasImageTile` layers these elements in a `Grid`:

1. `CheckerboardImage` — transparency indicator (178×92).
2. `PreviewRect` — thumbnail rectangle (`AcrylicSubstrate` + `PreviewImage`), raised on Z (`Translation="0,0,18"`) and casting `ThemeShadow` onto the checkerboard to appear as glass floating above the card:
   - `AcrylicSubstrate` (`Rectangle`, corner radius 4) filled with `PreviewGlassFillBrush`;
   - `PreviewImage` — the thumbnail (`Stretch="None"`).

The “glass” is a translucent fill (`SolidColorBrush`, e.g. `#59AECCE6`), **without blur**, so the checkerboard remains legible through it. Opacity is controlled by the brush color's alpha in `PreviewBrushes.xaml` (higher alpha → denser glass). Acrylic blur was unsuitable: on a small checkerboard it produced a uniform gray fill.

## Troubleshooting reference

| Symptom | Cause / resolution |
|---|---|
| Buttons render about half-height (VistaAero/Win7/win8.1) | Short pill near slice top → stretch to slice height |
| Button artwork is distorted (AEROTUNE/XP/Version 2/Bupa) | Pixel art must not be stretched → draw 1:1 |
| Buttons are separated by gaps | HOT slice was selected → select NORMAL |
| Buttons touch (Version 2) | Asymmetric margins → center content in each cell |
| Title-bar highlights blur / corners disappear | Wide title bar was scaled horizontally → three-slice with 1:1 corners and center crop |
| Rounded edge appears on center button | `part 3` / `part 5` backgrounds are reversed → `part 5` left, `part 3` center |
| Expected a “visor” / rounded bar but the bar is square | That is the actual atlas (`FRAMETOP` has no rounded corners); do not simulate them |
| Side edges stretch with the title bar | Caption `cxLeft/cxRight` margins are unreliable → use slice width |
| Buttons cover the title-bar top/right edge | Missing inset → shift buttons 2 px down and left |
| Button is blank (The Red Theme) | NORMAL is transparent → use the most opaque slice as fallback |
| Glass is not visible | `PreviewGlassFillBrush` alpha is too low → increase brush alpha |

## Related

`CompositePreview` is also reused in the Stylization page's cascade (the Window layer for the current visual style is built via the theme API, without `.layout` / `.png` files on disk): [layered Stylization preview](GlassSettings-stylization-layered-preview.md).
