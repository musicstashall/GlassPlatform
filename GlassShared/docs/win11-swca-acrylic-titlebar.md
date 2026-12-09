# Windows 11 + SWCA: Acrylic non-client title bar

**Related code:** `GlassShared/include/Helpers/SwcaBackdrop.h`,
`GlassShared/src/SwcaBackdrop.cpp`, `GlassCore/src/Subsystems/RootEvents.cpp`

## Problem

On Windows 11, SWCA Acrylic (`ET 4` classic, `ET 5` modern) is drawn only in the
client area: DWM continues to fill the non-client (NC) title bar with an opaque
system/accent color. In File Explorer, the title bar becomes glass-like because
`ExplorerFrameHooks` forcibly calls `DwmExtendFrameIntoClientArea`; in other
windows, Acrylic does not extend into the title bar.

## Title bar

For `build >= 22000`, `ET 4/5`, root-mode **SWCA**, and an eligible window,
`SetWindowBackdrop` applies the NC portion after SWCA and before
`TriggerWindowNCRendering`:

- `DWMWA_CAPTION_COLOR = DWMWA_COLOR_NONE`;
- `DwmEnableBlurBehindWindow(TRUE)` (through `windowTransparent`);
- `DwmExtendFrameIntoEntireClientArea(hwnd, TRUE)` — parity with File Explorer.

This is not a user setting: there is no separate registry parameter, and behavior
is the same for all eligible windows. `Root\EffectType` / `Root\Active` /
`Root\Inactive` still define the effect and its tint; the title-bar behavior only
makes the NC portion transparent for ET4/5.

### Eligibility

`IsWin11AcrylicTitlebarEligible`: `GA_ROOT == hwnd`, `WS_THICKFRAME` or
`WS_DLGFRAME`, without `WS_EX_NOREDIRECTIONBITMAP` / `WS_EX_LAYERED` /
`WS_EX_TOOLWINDOW`, not a tray or tooltip window, not `IsHwndBackdropExempt`, and
root mode `UsesSwcaBackdrop()`. The Windows 10 path (`build < 22000`) is unaffected.

### Restore

When the effect changes, `NoBackdrop` is applied, or the hook detaches,
`SetWindowBackdrop` calls `RestoreWin11AcrylicTitlebarFrame`: set
`DWMWA_CAPTION_COLOR = DWMWA_COLOR_DEFAULT`, remove the extended frame if it was
enabled, remove the window property, and call `SWP_FRAMECHANGED`. The caller's
normal `DwmMakeWindowTransparent(FALSE)` path removes blur-behind.

### Window state

`GlassPlatform.Win11AcrylicTitlebarMode` (window property) marks that the Acrylic
NC title bar has already been applied. It prevents repeating `SWP_FRAMECHANGED` on
every `WM_NCACTIVATE`, while still reasserting caption NONE and the extended frame.

### Deferred reassert after activation

`WM_ACTIVATE` / `WM_ACTIVATEAPP` arrive **after** `WM_NCACTIVATE`, and the
application/DWM can restore the system caption after our reapply. Therefore,
`SetWindowBackdrop` posts `WM_GLASS_SWCA_TITLEBAR_REASSERT` (`WM_APP + 0x227`) to
the window for ET 4/5. `RootSubclassProc` / `ExplorerRootSubclassProc` call
`ReassertWin11AcrylicTitlebar` on the owning thread: set
`DWMWA_CAPTION_COLOR = NONE` again, reapply the extended frame (mode ≥ 3), and call
`RedrawWindow(RDW_FRAME | RDW_UPDATENOW)`. Blur-behind is not reapplied: activation
does not reset it, and calling `DwmEnableBlurBehindWindow` again after SWCA is
unnecessary. `TriggerWindowNCRendering` is not used here: it sends `WM_NCACTIVATE`
and could restart apply, creating a posted-message loop.

## ET5 modern Acrylic and tint alpha

On Windows 11, ET5 uses `ACCENT_ENABLE_ACRYLICBLURBEHIND` plus
`AccentFlags |= 0x2` (`MODERN_ACRYLIC_RECIPE`). In practice, this recipe **ignores
the alpha** in `GradientColor`: active and inactive windows with different alpha
look the same, so alpha interpolation is not visible.

Therefore, for the **root window** with ET5:

- If the tint alpha differs between `Root\Active` and `Root\Inactive`, apply the
  root with `AccentFlags = 0` (classic recipe, which respects alpha); otherwise
  per-state transparency and its animation are impossible.
- If the alpha is the same, keep `MODERN_ACRYLIC_RECIPE`.

This applies only to the root window; popup/menu/ET5 behavior is unchanged. Log:
`Win11 ET5: per-state alpha differs; root uses classic acrylic recipe …`.

## Active ↔ inactive tint animation (S3)

Animation works for `ET 4/5` on Windows 11, and `ET 2` (Solid), `ET 3` (Blur), and
`ET 4` (Acrylic) on Windows 10. It is enabled and configured under `Root` (not
per-state — the same transition is used for active and inactive windows):

| Parameter | Value |
|---|---|
| `Root\StateTintAnimation` | `1` enables animation; absent or `0` disables it (default) |
| `Root\StateTintAnimationDuration` | Duration in ms; GlassSettings presets are 100 / 200 / 300 / 400, engine accepts 50…1000; default 200 |

On `WM_NCACTIVATE` and the Explorer-path `CAPTION_COLOR`
(`reason=NCACTIVATE`, `reason=CAPTION_COLOR_SWCA_ET`),
`ApplyRootSwcaBackdrop`:

1. Reads the current `GradientColor` through
   `GetWindowCompositionAttribute(WCA_ACCENT_POLICY)` (states 3 and 4). If GWCA
   does not return an accent policy (for example, `class="#32770"` on Windows 10
   18363, logged as `got=0`), it uses the last applied tint from the
   `GlassPlatform.SwcaTintLast` window property (written in
   `SetWindowBackdrop`/`ApplyRawSwcaAccent` along with the `…SwcaTintCached` marker).
2. Applies all non-tint parts (border/extend/blur/caption) with the **current** tint
   to avoid a visual jump.
3. `PrepareSwcaTintAnimation` stores from/to/state/flags/duration in window
   properties (`GlassPlatform.SwcaTint*`) and posts `WM_GLASS_SWCA_TINT_ANIM` to the
   window.
4. `RootSubclassProcShared` / `ExplorerRootSubclassProc` run on the owning thread
   and set `SetTimer` with `kSwcaTintTimerId` at 15 ms. Each `WM_TIMER` interpolates
   ABGR (ease-out cubic) and calls `SetWindowCompositionAttribute` directly.
5. The final tick sets the exact target tint and clears the properties. The
   `SwcaApplySignature` cache already stores the target `gradientArgb`, so a repeat
   apply with the same parameters is skipped.

Frame accent policy:

- Windows 11 `ET 4` — `ACCENT_ENABLE_ACRYLICBLURBEHIND`, `AccentFlags = 0`.
- Windows 11 `ET 5` — `ACCENT_ENABLE_ACRYLICBLURBEHIND`, `AccentFlags = 0x2` (or
  `0` when the state alphas differ; see above).
- Windows 10 `ET 2` — `ACCENT_ENABLE_GRADIENT`, `AccentFlags = 0x2 | 0x200` (plus
  frame flags).
- Windows 10 `ET 3` — `ACCENT_ENABLE_BLURBEHIND`, `AccentFlags = 0x2` plus `0x200`
  (blur rect) and the `dropShadow` frame flags from the last apply. When
  `alpha == 0`, the gradient bit is cleared as in normal `SetWindowBackdrop`; each
  `ET 2/3` frame calls `SyncWin10AccentBlurRect(force=true)`.
- Windows 10 `ET 4` — `ACCENT_ENABLE_ACRYLICBLURBEHIND`, `AccentFlags = 0x200` (plus
  frame flags), without `0x2`; `alpha == 0` is raised to `0x01`, matching the
  Windows 10 `SetWindowBackdrop` path. Timer interval is 25 ms. Each intermediate
  frame performs a single inward height step (`h - 1 ↔ h` with
  `SWP_NOREDRAW | SWP_NOSENDCHANGING | SWP_DEFERERASE`, suppressing
  `WM_WINDOWPOSCHANGED`/`WM_SIZE` in `RootSubclassProc`) so
  `udwm.dll!CAccentAcrylicBlurBehind` rebuilds the tint without “ears”, moving the
  system buttons, or relaying out the content. The final frame always restores the
  original height `h`; see [the Windows 10 Acrylic section](win10-swca-backdrop.md#acrylic-and-activeinactive-tint).

Hidden and minimized windows are not animated: `PrepareSwcaTintAnimation` logs
`skip: hidden`, and normal apply immediately sets the target tint. This removes
half of the “empty” animations (`final` on the first tick, `visible=0`) and avoids
delaying the first frame for visible windows.

Cancellation: effect change / `NoBackdrop` / detach causes `SetWindowBackdrop` to
call `CancelSwcaTintAnimation` (removes properties and timer). Both
`SPI_GETCLIENTAREAANIMATION=0` and `Root\StateTintAnimation=0` disable animation
(it is off by default and enabled with value `1`). If the window is hidden/minimized,
the last tick immediately sets the target tint.

## Limitations

- `ET 6–8` (DWM SystemBackdrop: Mica/Acrylic/Tabbed) are unaffected: DWM already
  draws their title bar.
- `ET 3` “Blur (SWCA)” remains available only on Windows 10. On Windows 11 the
  item is visible but disabled in GlassSettings (the engine preserves prior
  behavior for registry value 3). Tint animation for `ET 3` is implemented only
  on Windows 10.
- If an application overwrites caption/extended-frame state **after** the deferred
  reassert (its own timer or deferred call), a targeted hook for
  `dwmapi!DwmSetWindowAttribute` / `DwmExtendFrameIntoClientArea` will be needed for
  all root windows except File Explorer (a future step, contingent on confirming
  the issue in testing).
