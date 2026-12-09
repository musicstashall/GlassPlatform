# Windows 10 SWCA backdrop: blur rect, Acrylic refresh, and scope

**Code:** [`SwcaBackdrop.cpp`](../src/SwcaBackdrop.cpp), [`RootEvents.cpp`](../../GlassCore/src/Subsystems/RootEvents.cpp), [`WinApiUtils.cpp`](../src/WinApiUtils.cpp), [`RootSubclass.cpp`](../../WndCompat/Root/RootSubclass.cpp).

`SetWindowCompositionAttribute`, the `ACCENT_POLICY` structure, and
`DwmpUpdateAccentBlurRect` are undocumented interfaces. This document describes
the implementation's current behavior, not a public Windows contract.

## OpenGlass and ownership of Windows 10 Explorer

For `CabinetWClass` / `ExploreWClass`, when OpenGlass is active, OpenGlass owns
root chrome. Glass's SWCA setter does not rewrite its composition:
`SetWindowBackdrop` exits for an OpenGlass-owned root, and handing off state clears
only the Glass timer, SWCA animation/blur-rect cache, and tracking.

The DWM root path is separate from this SWCA guard. In that path, Glass skips the
blur/frame reset and `DwmExtendFrameIntoClientArea` calls that could reset
OpenGlass, but it may enable its configured DWM root blur. Successful activation
is marked with the `GlassPlatform.Win10DwmBlurApplied` property. On live OFF or
Stop, Glass disables DWM blur only when that marker exists; the marker is removed
and redraw performed only after successful teardown. On failure, the marker is
preserved. This cleanup does not reset OpenGlass margins or non-client attributes.

## Blur rectangle (`ACCENT_ENABLE_BLUR_RECT`, `0x200`)

For eligible top-level framed windows outside the flyout path, an active Windows 10
SWCA accent uses exactly flag `0x200`; do not add the old `0x400` or `0x800`
combinations. This condition applies to active SWCA effects, including the Acrylic
fallback for explicitly stored ET 5–8 values on older Windows.

`ComputeWin10AccentBlurRect` limits composition to the visible area. It uses
`DWMWA_EXTENDED_FRAME_BOUNDS` relative to the physical `GetWindowRect` and the
saved frame insets. During size/move, it uses saved geometry if DWM bounds have not
yet updated; the cache is synchronized when position/size changes and when the
backdrop is applied again.

When disabling the clip, the reset `{-1, 0, 0, 0}` is sent through
`DwmpUpdateAccentBlurRect` **before** the SWCA call without `0x200`, so the old
rectangle does not survive material deactivation. The OpenGlass-owned Windows 10
Explorer root is excluded from SWCA blur-rect changes. If the undocumented DWM
export cannot be resolved, the code returns a clipping error rather than
continuing with an arbitrary rectangle.

## Acrylic and active/inactive tint

On Windows 10, the Acrylic recipe bit `0x2` is cleared for Acrylic (`ET 4`, and
also the legacy fallback for ET 5–8). Alpha `0` is normalized to the smallest
nonzero value required by the older composition path. On first Acrylic
initialization or an actual tint/AccentState change, a short frame-height kick
`h ↔ h-1` makes DWM rebuild Acrylic. `DwmFlush` is not used on subsequent applies;
it is limited to first initialization. During the internal step, resulting
`WM_WINDOWPOSCHANGED` and `WM_SIZE` messages are suppressed, then the original
height is restored.

`Root\StateTintAnimation` supports Windows 10 SWCA `ET 2` (Solid), `ET 3` (Blur),
and `ET 4` (Acrylic). The normal timer interval is 15 ms; Acrylic uses 25 ms. Each
frame preserves/synchronizes the blur rect. Acrylic uses one height step
`h ↔ h-1` per frame; cancellation, size/move, and detach finish the animation state
and restore the original height. Animation respects the system client-area
animation setting and does not start for a hidden window or when the colors match.

## Do not generalize

- Use of `0x200`, blur rects, and the Acrylic kick is limited by version, window
  type, and active accent checks in `SwcaBackdrop.cpp`.
- ET 5–8 are values intended for Windows 11. When explicitly set on Windows 10,
  the SWCA path falls back to legacy Acrylic; this does not make system DWM
  materials available.
- Old LogViewer captures and rejected experiments do not define the current
  algorithm. Check the conditions in `SetWindowBackdrop`,
  `UpdateWin10AccentBlurRect`, and the tint-animation helpers in the code.

See also [15 · `SetWindowBackdrop`](../../docs/wiki/15-set-window-backdrop.md)
and [09 · registry and `EffectType`](../../docs/wiki/09-registry.md).
