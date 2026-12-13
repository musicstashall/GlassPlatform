# 15 · `SetWindowBackdrop`: current backdrop-application algorithm

Implementation: `GlassShared/src/SwcaBackdrop.cpp`; root policy coordination is in `GlassCore/src/Subsystems/RootEvents.cpp`, and owner-thread messages are handled by `WndCompat/Root/RootSubclass.cpp` and `ExplorerRootSubclass.cpp`.

Registry keys: [`docs/registry.md`](https://github.com/musicstashall/GlassPlatform/blob/master/docs/registry.md). Settings hierarchy and `EffectType`: [section 09](09-registry).

## Selecting the root path

For root windows, `Root\\NoBackdrop` is a user setting; `RootBackdropMode` is runtime policy, not a separate registry key. `RootPolicyQuery` first reads the runtime snapshot, falls back to DWM/OpenGlass state when needed, and lets `NoBackdrop=1` force the root backdrop off. Modes: `0` — Off, `1` — DWM, `2` — SWCA.

`Root\\Active` / `Root\\Inactive` are selected by visual state when separate settings are enabled. `SeparateActiveInactive=1` enables them explicitly; if absent, state-specific subkeys determine the mode. Explicit `0` reads only `Root\\`. In split mode, the selected subkey takes precedence over `Root\\`; missing values fall back to `Root\\`. Default root `EffectType` is ET 4 on Windows 10 and ET 6 on Windows 11. Popup defaults and UI ranges are listed in [section 09](09-registry).

```mermaid
flowchart TD
  A["Attach · active-state change · live reload"] --> P{"RootBackdropMode"}
  P -->|"0 · Off"| O["Remove applied Glass backdrop and refresh paint policy"]
  P -->|"1 · DWM / OpenGlass"| D["DWM root path + border policy"]
  P -->|"2 · SWCA"| S["QueryRootBackdropEffectContext<br/>Active/Inactive → Root"]
  S --> E{"EffectType and OS build"}
  E -->|"ET 0"| DIS["ACCENT_DISABLED · backdrop off"]
  E -->|"ET 1..5"| W["SWCA ACCENT_POLICY"]
  E -->|"ET 6/8 · build 22621+<br/>ET 7 · build 22621+"| SYS["DWMWA_SYSTEMBACKDROP_TYPE"]
  E -->|"ET 7 · build 22001..22620"| M["Legacy Mica attribute 1029"]
  E -->|"ET 6/8 before 22621 · ET 7 before 22000"| F["Legacy Acrylic fallback"]
  E -->|"ET 7 · build 22000"| N["Neither legacy nor system backdrop attribute is written"]
  W --> V["Border, titlebar, and NC refresh when applicable"]
  SYS --> V
  M --> V
  F --> V
  N --> V
```

### DWM/OpenGlass and Explorer frame ownership

On Windows 10, `ShouldPreserveWin10ExplorerChromeForOpenGlass` returns true for an Explorer shell root when `RootBackdropMode=1` or the OpenGlass backdrop pipeline is active. SWCA setters (`SetWindowBackdrop` and related clipping paths) then return, and `RelinquishGlassRootToOpenGlass` clears Glass-owned animation/cache/tracking without resetting another component's SWCA state. This does **not** mean the DWM apply path skips reset: in the Windows 10 DWM branch, `OnRootDwmBackdropApplyImpl` continues DWM blur/frame calls, and marks successfully enabled Glass blur with `GlassPlatform.Win10DwmBlurApplied`.

`OnRootDetach` disables only DWM blur carrying that Glass marker, and removes the marker after a successful call. It does not reset OpenGlass margins or NC attributes; Glass timers/cache/tracking are cleaned separately.

## `EffectType` mapping in `SetWindowBackdrop`

| ET | Recipe | Condition / fallback |
|---:|---|---|
| 0 | `ACCENT_DISABLED` | Backdrop off |
| 1 | `ACCENT_ENABLE_TRANSPARENTGRADIENT` | SWCA |
| 2 | `ACCENT_ENABLE_GRADIENT` | SWCA |
| 3 | `ACCENT_ENABLE_BLURBEHIND` | SWCA |
| 4 | `ACCENT_ENABLE_ACRYLICBLURBEHIND` | Classic Acrylic |
| 5 | Acrylic with `MODERN_ACRYLIC_RECIPE` | Modern Acrylic on Windows 11; on Windows 10, clear recipe bit and use legacy Acrylic |
| 6 | `DWMSBT_TRANSIENTWINDOW` | Build 22621+; Acrylic fallback on earlier builds |
| 7 | Mica | Windows 10: Acrylic fallback; legacy Mica attribute on builds 22001–22620; `DWMSBT_MAINWINDOW` on build 22621+ |
| 8 | `DWMSBT_TABBEDWINDOW` | Build 22621+; Acrylic fallback on earlier builds |

For ET 7, the legacy attribute is written only on builds `>22000 && <22621`; `DWMWA_SYSTEMBACKDROP_TYPE` is used from build 22621. Build 22000 is neither path and is **not** converted by the code to Acrylic fallback; do not treat it as a confirmed Mica path.

On Windows 11 build 22621+, system backdrop ET 6–8 is blocked for popups outside `flyoutBackdrop` when root policy is not SWCA (including DWM/OpenGlass and disabled root backdrop), to avoid transparent regions. Such popups receive an SWCA Acrylic fallback instead; for ET 7/8 without tint, the recipe bit may be cleared. Eligible root HWNDs using SWCA Acrylic ET 4/5 get a separate NC-titlebar path; it does not apply to all windows.

## Windows 10 SWCA

### Blur rectangle for framed windows

For a top-level root HWND outside the flyout path, with `WS_THICKFRAME` or `WS_DLGFRAME`, without `WS_EX_NOREDIRECTIONBITMAP`, and not a Shell tray or tooltip, `SetWindowBackdrop` adds exactly `ACCENT_ENABLE_BLUR_RECT` (`0x200`) when AccentState is enabled and applies the rectangle with undocumented `DwmpUpdateAccentBlurRect`. Child HWNDs and windows without an eligible frame style fail the eligibility check. Hidden, minimized, or maximized windows produce a reset rectangle.

`ComputeWin10AccentBlurRect` measures physical `GetWindowRect` and `DWMWA_EXTENDED_FRAME_BOUNDS`, caches the frame inset, and builds `rcBlur = {leftInset, 0, width-rightInset, height-bottomInset}` (top inset is always zero). During live size/move it uses the cache when available; after `WM_EXITSIZEMOVE` it synchronizes again. When disabling the blur rect, reset `{-1, 0, 0, 0}` is sent before the SWCA call without `0x200`. The rectangle is not updated for a Windows 10 Explorer root when `ShouldPreserveWin10ExplorerChromeForOpenGlass` is true (`RootBackdropMode=1` or active OpenGlass backdrop pipeline).

![Windows 10 SWCA backdrop clipping: the visible blur region avoids protruding “ears” around the window frame.](assets/win10-swca-ears.png)

Platform limitations and geometry: [`GlassShared/docs/win10-swca-backdrop.md`](https://github.com/musicstashall/GlassPlatform/blob/master/GlassShared/docs/win10-swca-backdrop.md).

### Acrylic kick

A brief kick runs on first Windows 10 Acrylic initialization, when tint changes on already-applied Acrylic, or when AccentState changes (for example ET 3 ↔ 4). The normal height step is `h - 1 → h`; if animation already left the window at `h - 1`, a `+1` step is enough. Repeated kicks for initialized material usually avoid `DwmFlush`; initial setup may use it. Kicks are skipped for hidden, minimized, and maximized windows, run on the owner thread, and are not used for the Shell tray. Internal `WM_WINDOWPOSCHANGED` and `WM_SIZE` are suppressed. Windows 10 Acrylic tint animation alternates the lower edge `h ↔ h-1` and recomputes an active blur rectangle from cached insets.

## Windows 11

For root HWNDs eligible under `IsWin11AcrylicTitlebarEligible`, SWCA Acrylic ET 4/5 enables the NC titlebar. The root must use SWCA and an eligible top-level frame style, and must not be layered/tool-window, tray/tooltip, `WS_EX_NOREDIRECTIONBITMAP`, or backdrop-exempt. The code sets `DWMWA_CAPTION_COLOR` to `DWMWA_COLOR_NONE`, enables blur/extend, then posts `WM_GLASS_SWCA_TITLEBAR_REASSERT` (`0x227`). That message reapplies caption/extend and redraws NC; its handler avoids `TriggerWindowNCRendering` to prevent a `WM_NCACTIVATE` loop. The titlebar policy is restored when leaving ET 4/5 or on detach.

For ET 5, when alpha tint differs between `Root\\Active` and `Root\\Inactive`, root switches from `MODERN_ACRYLIC_RECIPE` to the classic recipe because the modern recipe ignores `GradientColor` alpha.

DWM system-backdrop attributes are written on supported builds. `TriggerWindowNCRendering` does not activate the window: it uses `WM_NCACTIVATE` and `SWP_DRAWFRAME`, but is skipped for `skipNcRendering` and `WS_EX_NOREDIRECTIONBITMAP`.

## Active ↔ inactive tint animation

`Root\\StateTintAnimation` and `Root\\StateTintAnimationDuration` control supported transitions. If `StateTintAnimation` is absent, animation is disabled. Animation runs only for supported effect/OS paths when enabled, the window is visible and not minimized, source and target tints differ, and `SPI_GETCLIENTAREAANIMATION` allows client-area animation. Root support includes Windows 11 ET 4/5 (with eligible titlebar) and Windows 10 ET 2/3/4.

`PrepareSwcaTintAnimation` saves the parameters; `WM_GLASS_SWCA_TINT_ANIM` (`0x226`) starts owner-window timer `0x4751`. Each frame interpolates ABGR with cubic ease-out; the normal interval is 15 ms, or 25 ms for Windows 10 Acrylic. Windows 10 ET 4 frames also alternate height `h ↔ h-1` and update the active blur rectangle. Cancellation, entering size/move, and detach clear animation state and restore the height if it remains at `h-1`.
