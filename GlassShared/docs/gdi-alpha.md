# GDI drawing and alpha

**Related code:** `GlassShared/`, `GlassCore/src/Hooks/`

## Use GDI and DIBs, not GDI+

The platform does **not** use GDI+ (`Gdiplus`) to preserve correct opacity over
glass. The shared utilities have no GDI+ dependency (see the comment in
`GlassShared/include/Helpers/BitmapUtils.h`). BWM often uses GDI+ calls such as
`GdipCreateBitmapAlpha`; do **not** reproduce those calls in Glass. Use equivalent
GDI + DIB processing instead.

Reference implementations:

- **`Shared::WinApiUtils::CreateSolidColorBrushWithAlpha`** —
  [`GlassShared/include/Helpers/WinApiUtils.h`](../include/Helpers/WinApiUtils.h),
  [`GlassShared/src/WinApiUtils.cpp`](../src/WinApiUtils.cpp): creates a one-pixel
  32-bpp premultiplied-BGRA DIB and a `CreatePatternBrush`, providing a brush with
  a specified alpha for drawing over a transparent background.
- **`Shared::BitmapUtils`** — [`GlassShared/include/Helpers/BitmapUtils.h`](../include/Helpers/BitmapUtils.h),
  [`GlassShared/src/BitmapUtils.cpp`](../src/BitmapUtils.cpp): `Promise32BPP`
  converts to a 32-bpp DIBSECTION while preserving alpha; `HasAlphaChannel` checks
  for alpha; `SpriteEffect` and in-place pixel edits support masks and background
  removal.
- **Alpha-aware bitmap output** typically uses `GdiAlphaBlend` (`msimg32.lib`,
  `BLENDFUNCTION`). See the explanatory comments in
  [`GlassCore/src/Hooks/ListViewHooks.cpp`](../../GlassCore/src/Hooks/ListViewHooks.cpp).
  They also record a difference from BWM: after conversion, do not rely on normal
  `BitBlt` for premultiplied alpha.

## Opaque source for native ROP operations — not a color key

`GlassCore::GdiUtils::OpaqueBitmapSource`
([header](../../GlassCore/Include/Subsystems/OpaqueBitmapSource.h),
[source](../../GlassCore/src/Subsystems/OpaqueBitmapSource.cpp)) is used only by
verified VCL paths:

- `TToolBar!MaskBlt` (comctl32 import);
- `TListView/TSystemListView!MaskBlt` (the import of the actual comctl32 paint
  caller);
- the EXE's `StretchBlt` for a `TPanel` image inside a `TPanel`.

It temporarily deselects the bitmap from its memory DC for correct `GetDIBits`,
creates a top-down 32-bpp copy, requires a complete read, and sets A=255 **without
changing RGB**, including black pixels. The original native API then receives the
original source DCs, mask/ROP, and geometry. On exit, the original bitmap is
selected again and the copy is deleted. 1/4-bpp masks and stock/OEM resources are
not converted.

This is a **separate opaque-copy policy**, not a replacement for alpha-preserving
`Promise32BPP`, not `ApplyBlackKeyAlpha`, and not AlphaBlend for an arbitrary strip.
The caller's hook defines class/module/session/DC boundaries and excludes the client
framebuffer. Do not apply this helper to a general final blit or the whole window
to address DoubleBuffered rendering. See [Delphi VCL](../../GlassCore/docs/Delphi-VCL.md)
for scope and constraints.

Other current consumers are `GlassCore::RestoratorImages` (Restorator startup hints
and graphics resources in `TResTreeView` and `TImgViewBox`, using SRCCOPY
`BitBlt`/`StretchBlt` from the EXE) and `TPanelDraw` for graphics-control images in
`TScrollBox` (SRCCOPY `StretchBlt` from the EXE). The helper remains unchanged and
returns A=255 with RGB preserved; the copy is drawn as-is, including any background
already composited into the image. It does not apply luminance masks or color-key
removal.

Transparency in such an image is handled separately, not in this helper:
`GlassCore::RestoratorCheckerboard` replaces the background **before** compositing —
the window-color fill the EXE places beneath the image in its memory DC — with a
checkerboard (`CreateDIBPatternBrushPt`, without GDI+). The application's decoder
then composites the image over it. The window still receives the same opaque copy.

[`PictureAlpha.h`](../../GlassCore/Include/Subsystems/PictureAlpha.h) now covers
icons only. `DrawIconAlpha` handles an icon or cursor drawn by the application with
`DrawIconEx`: it draws the original into its own buffers against black and white,
recovers per-pixel transparency from the difference, and composites the result
once with `GdiAlphaBlend`. The calling hook defines class/module/session/DC
boundaries; see [Delphi VCL](../../GlassCore/docs/Delphi-VCL.md) for scope and
limitations.

When adding hooks, follow an **existing** pattern in the nearest `*Hooks.cpp` or
in GlassShared; do not add a new GDI+ stack.
