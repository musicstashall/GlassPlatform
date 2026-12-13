# rarext.dll: Custom GDI on Glass (WinRAR ZIP Properties)

The compression graph in `.zip` properties (the `rarext.dll` shell extension) is drawn using vector GDI, not a bitmap/chroma path. The `Root\Control\{Kind}\ColorTreatAsTransparent*` settings do not apply to it.

See also [RootAdvancedIconBackground.md](RootAdvancedIconBackground.md) (bitmap/chroma for controls).

## Detection

| Stage | Condition |
|---|---|
| Cold (`ClassifyRootWindow`) | `GetWindowModuleFileNameW` → `rarext.dll` → `PushPaint` IAT |
| Hot (the `Root_My*` hook bodies) | `CallerBaseIs(caller, L"rarext.dll")` → otherwise `orig` |

The window class / `#32770` is **not** checked in the hot path.

## IAT slots in `rarext.dll`

| API | DLL | Slot |
|---|---|---|
| `GradientFill` | MSIMG32 (`GradientFill`) | `OHK_GRADIENTFILL` |
| `LineTo` | GDI32 | `OHK_LINETO` |
| `TextOutW` | GDI32 | `OHK_TEXTOUT` |

`SelectObject`, `PatBlt`, and `ExtTextOutW` are **not** in rarext's import table and are not hooked.

Brush/pen substitution is performed **inside** the drawing hooks (`LayeredStrokePen` in `LineTo`; vertices in `GradientFill`),
not through `OHK_SELECTOBJECT`.

## Hook behavior

- **GradientFill:** system-color vertices → `PatBlt(BLACKNESS)`; colored columns → offscreen 32bpp + `GdiAlphaBlend`.
- **LineTo:** `GetCurrentObject(OBJ_PEN)` → `LayeredStrokePen` (like MMC wvc).
- **TextOutW:** `DrawTextWithAlpha` (+ TextGlow when spread is Global).

## TextGlow

In `Root_OnBeginPaint` for `wndBase == rarext.dll`:
`TextGlow::RegisterTextGlowClient(hWnd, Global)` (respecting `IsCategoryAllowedBySpreadMode`).

## Files

- `GlassCore/src/Hooks/RootWindowHooks.cpp` — classification, glow
- `GlassCore/src/Hooks/RootGdiHooks.cpp` — hook bodies
- `GlassCore/Include/Hooks/RootGdiHooks.h` — `OHK_GRADIENTFILL`, `OHK_TEXTOUT`

## Test

1. WinRAR `.zip` properties: graph + “%” caption rendered on Glass.
2. Global Glow — text halo.
3. COMDLG32 / MMC regression: caller ≠ rarext.
