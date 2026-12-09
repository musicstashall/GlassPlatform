# Taskbar Borders and Rendering Paths (GlassProject)

**TaskbarCompat loading:** Windows 11 only (`build ≥ 22000`), on attach
`{WindowRole::Tray, ControlKind::ShellTray}` (`TaskbarHost_Attach` →
`GlassCompat_EnsureTaskbarCompatLoaded`). It is not loaded for every
`explorer.exe` in `DoInitialize`. If `TaskbarCompat.dll` is absent from the
module directory, loading is a soft skip. Windows 10 and other Explorer processes
without `Shell_*TrayWnd` do not load the DLL.

## CoreWindow / NC / Start / Search (`UICompat`)

`Windows.UI.Core.CoreWindow` and `ControlCenterWindow` (ShellHost Quick Settings)
are **not** patched by TaskbarCompat. `UICompat.dll` is the shared XAML library
for NC (eagerly loaded in `DoInitialize`, then used on Attach).

**Architecture:** Start and Search use **one** DLL, as in [Start Menu Styler](https://github.com/m417z/my-windhawk-mods/blob/main/mods/windows-11-start-menu-styler.wh.cpp) (`@include` SMEH + SearchHost). In Glass, that DLL is **UICompat** (alongside NC), not a new module and not TaskbarCompat.

**Full guide (injection, PLM, NC VTC, unload):** [UICompat-CoreWindow.md](../../UICompat/docs/UICompat-CoreWindow.md) · module [UICompat/README.md](../../UICompat/README.md).

### Routing contract (not Root)

| Layer | Role |
|---|---|
| `kHardList` / `CoreWindow` + `ControlCenterWindow` | **SWCA/Root-exempt**, not an injection ban. Do not remove these from the list: `Root_Attach` / SWCA would then run. |
| Classify carve-out (before `IsHardBlockedClass`) | Win11 + SEH → `CoreWindow` → `Special` / `ShellNotificationCore`; ShellHost → `ControlCenterWindow` → same; SMEH/SearchHost/SearchApp → `Special` / `ShellStartMenuCore`; otherwise `Ignored`. **Never Root.** |
| `GlassAttachGate` | An NC-surface root is allowed **only** in its host process (`CoreWindow` → `IsCoreWindowHostProcess`, `ControlCenterWindow` → `IsShellNotificationHostProcess`). |
| Attach | `CoreWindowHost_Attach` (no HWND subclass) → ensure UICompat → NC: `UICompat_NotifyCoreWindow` (UI-thread IXDE); Start/Search: `UICompat_NotifyShellSurfaceWindow` → IXDE + VTC. Use SHOW/FOREGROUND (not Create for `ControlCenterWindow`). |
| AppContainer bootstrap | Global `SetWinEventHook(INCONTEXT)` does **not** load the DLL into SEH/SMEH/SearchHost. The host sets peer-DLL ACLs → PLM thaw → remote `LoadLibrary` + `RemoteBootstrap` + process-wide INCONTEXT. |
| OOC SHOW | Host OOC → `RemoteCoreWindowShow` → post `WM_GLASS_COREWINDOW_REMOTE_SHOW` to GlassGuiThread. |
| GlassCore | Not loaded into cw-hosts. |
| Paint settings | `Tray\BorderDrawMode == XAML` + `Tray\Xaml\*` (taskbar) / `Tray\Xaml\{Popup\|Menu}` (related surfaces). AppContainer snapshot: `Local\GlassPlatform.TrayXamlPolicy.v3` (host publishes it; UICompat reads first). |
| Unload | path=1 FreeSelf (+ remote LoadLibrary pin). On Stop: remote `GlassCompat_RequestShutdown`, **not** raw `FreeLibrary`. Remote `UICompat_Shutdown` only if the process is schedulable after thaw. |

| Process | HWND | Surface | VTC targets |
|---|---|---|---|
| `ShellExperienceHost.exe` | `Windows.UI.Core.CoreWindow` | NC / Calendar | `NotificationCenterGrid`, `CalendarCenterGrid`, `ControlCenterRegion` → `Background` + `Border*` / `CornerRadius`. Pre-show: tall CoreWindow (`cy≥600`) → IXDE before SHOW; toast sibling → Defer + tall retry ([UICompat-CoreWindow.md](../../UICompat/docs/UICompat-CoreWindow.md#pre-show-nc-seh-и-ранний-qs-shellhost)). |
| `ShellExperienceHost.exe` | `Windows.UI.Core.CoreWindow` | Jump List (tray buttons) | `Border#JumpListRestyledAcrylic` → `JumpListPanelRegistry` |
| `ShellExperienceHost.exe` / `ShellHost.exe` | `Xaml_WindowedPopupClass` (PopupHost) | NC/QS context menu | `MenuFlyoutPresenter` → child `Border` (`NcMenuFlyoutPanelRegistry`) |
| `StartMenuExperienceHost.exe` | `Xaml_WindowedPopupClass` (PopupHost) | Start context menu (e.g. Shut down) | `MenuFlyoutPresenter` → child `Border` (`NcMenuFlyoutPanelRegistry`; corners via VTS3) |
| `ShellHost.exe` | `ControlCenterWindow` | Quick Settings | `ControlCenterRegion` (+ media: `MediaTransportControlsRegion` Backdrop, Root → Transparent). IXDE requires a sized `ControlCenterWindow` (not a 1×1 CoreWindow sibling); when `cx/cy=0`, Defer + sized retry. Shell background overwrite → PropertyChanged invalidate + Reapply. |
| `StartMenuExperienceHost.exe` | `CoreWindow` | Start | `AcrylicBorder` → background/border/corners; `AcrylicOverlay` → Collapsed; `DropShadow`/aliases → Opacity 0 |
| `SearchHost.exe`, `SearchApp.exe` | `CoreWindow` | Search | `AppBorder` → background/border/corners; `LayerBorder` → Collapsed; `dropshadow`/aliases → Opacity 0 (content is WebView) |
| `SearchHost.exe`, `SearchApp.exe` | `CoreWindow` (in-tree) | Search context menu | `MenuFlyoutPresenter` → child `Border` (`NcMenuFlyoutPanelRegistry`) |

Start/Search IXDE runs on the CoreWindow UI thread with a thread-ID filter in VTC
(see [UICompat-CoreWindow.md](../../UICompat/docs/UICompat-CoreWindow.md)). `searchhost.exe` is **not**
in `ProcessBlockList`. ShellSurface targets are an exact allowlist of `Border`
names; unknown names on a new build are safely skipped and require a fresh
temporary visual-tree dump.

### NC/QS / Start / Search MenuFlyout (`UICompat`)

Context menus for Notification Center, Quick Settings, Start
(`Xaml_WindowedPopupClass` / PopupHost), and Search (in-tree in Search `CoreWindow`,
WUX `MenuFlyoutPresenter`) are handled by **UICompat**, not TaskbarCompat. They use
the same IXDE session; `Xaml_WindowedPopupClass` remains in `kHardList` (Root/SWCA
exempt). Targets and corners match Tray MenuFlyout
(`MenuFlyoutPresenter > Border`, `XamlPopupCornerRadiusDip`), using
`NcMenuFlyoutPanelRegistry`; XAML backdrop is `Tray\Xaml\Menu\*` with fallback to
`Tray\Xaml\*`. In SMEH, setting `CornerRadius` on Border uses VTS3 only (WinRT
get/set can fail fast). The user card / `FlyoutPresenter` / in-tree
`UserTileButton` / WebView CSS `.contextMenu` are **not** patched. Toasts are not
patched.

### Theme / visual-style reload (while the platform is running)

**TaskbarCompat** (bar + Overflow/Preview/Menu/Tooltip):
`InvalidateSystemBrushSamples` (memory + delete `CachedSystemStrokeArgb`) →
**`RecaptureAfterThemeChange`** (ClearValue → new system sample → Apply). If Fill
is null or a transparent Solid immediately after ClearValue, resample later;
otherwise Stop `RestoreFill` can leave a gap. For Overflow, after Recapture call
`EnsureSizeHook` until `chromeCaptured` (CR) is ready.

**Bar ClearValue requires SEH.** In
`TaskbarBackgroundRegistry::RecaptureAfterThemeChange`, clearing Rectangle Fill
(`background` / `border`) and `RootGrid` chrome (`Background`, `BorderBrush`,
`BorderThickness`, `CornerRadius`) goes through `SehClearDependencyValue`: raw
`IDependencyObject::ClearValue` inside `__try/__except`, with no C++ objects in the
same frame. `catch (...)` does not catch this access violation. During live reload,
`Windows.UI.Xaml` may read the value slot as a pointer when it contains two `float`
1.0 values (`0x3f8000003f800000`), causing `explorer.exe` to fail with `c0000005`
(at `Windows_UI_Xaml+0xb5f39`, from `Rectangle::ClearValue`). SEH logs
`DBG_WARNING` (`frame` + `prop`) and retains the frame in `m_taskbars`; the same
sample/retry can then continue. Entry points include more than visual-style
changes: taskbar SWCA (`ApplyRootSwcaBackdrop` →
`TaskbarCompat_ReloadSettingsAndReapply`) and the marshal window. The same recapture
is triggered by DWM live reload, including glass textures. Do not put these calls
back under a plain `try/catch`. Related registries (Overflow / Preview / Menu /
Tooltip) do not use this helper.

**Stop after a theme change (critical for Overflow / Tooltip / Menu):**
`ClearValue(Background)` removes our local value; the system Binding often does
**not** recover, leaving a gap. The fallback is `CreateNeutralAcrylicBackdropBrush()`:
Acrylic with `TintColor` / `FallbackColor` set to `{ThemeResource …}` through
`XamlReader`, so it follows the theme after unload. Do **not** use a concrete brush
or a hard-coded tint from the “current” theme as a post-theme Stop restore; it
sticks after a style change while the platform is unloaded. Do not set a brush from
`Application.Resources` as a local value; the element will not update when the
theme changes. Use Neutral **only** after a theme epoch
(`m_themePreferClearRestore` / `m_themePreferNeutralRestore`), not before the first
theme change.

**UICompat** (NC/QS/Start/Search): general Reload (`TaskbarXaml` / GS commit) only
calls `UpdateSettings` / Reapply (**no** ClearValue-Recapture). The visual-style
host debounce also sets `kReloadRenderFlagUiThemeBrushRefresh` →
`UICompat_RefreshBrushesAfterThemeChange`: force a new backdrop (reset
`keepExistingBg` / `backgroundPatched`) **without** ClearValue and without null
originals. An external background overwrite in the bg-watcher (including
`CalendarCenterGrid`) resamples `originalBackground` for Stop.

### EffectType Blur on Start / Search / HoverFlyout

The donor implementation ([Start Menu Styler](https://github.com/ramensoftware/windows-11-start-menu-styling-guide) / WindhawkBlur) supports a separate blur brush on Start/Search, not only `AcrylicBrush`. In Glass, `EffectType=3` uses `XamlBlurBrush` (WindhawkBlur parity); if `GetElementVisual` fails, it falls back to Acrylic (`4`). Do not force `3→4` before attempting Blur. Jump List cannot create Blur when `element=nullptr`, so it remains Acrylic.

### Jump List (`UICompat`)

Application-button context menus on the taskbar (Jump List) are in
`ShellExperienceHost.exe` / `CoreWindow` and handled by **UICompat**
(`JumpListPanelRegistry`), not TaskbarCompat. Donors: Windhawk NC Styler /
TranslucentShell. Target: `Border#JumpListRestyledAcrylic` (Background / Border* /
CornerRadius); companion `Border#JumpListAcrylic` → Transparent. Settings and
corners use `Tray\Xaml\Menu\*` (fallback `Tray\Xaml\*`) /
`XamlPopupCornerRadiusDip`. Do not confuse this with the Tray MenuFlyout in
Explorer.

## Related surface: InputSwitcher (`TaskbarCompat`)

`Shell_InputSwitchTopLevelWindow` (keyboard-layout selector) is **not** UICompat
and uses no subclass/SWCA patch. It is patched through the same WUX IXDE/TAP
session as the taskbar (Windhawk Taskbar Styler parity: one DLL, one Diagnostics
consumer).

| Layer | Role |
|---|---|
| `kHardList` | `Shell_InputSwitch*` remain exempt (no Root/SWCA). |
| Loading | No separate LoadLibrary: TaskbarCompat is already in Explorer after Tray attach; process-wide VTC sees the InputSwitcher tree. |
| VTC | Type `WindowsInternal.ComposableShell.Experiences.TextInput.Common.InputSwitcher` → `InputSwitchPanelRegistry`. |
| Targets | `ContentControl > ContentPresenter > Grid`: Background / Border* / CornerRadius / Shadow; nested `Grid` / `OverlayPanel` → Transparent (avoid double blur). |
| Settings | `Tray\BorderDrawMode` + `Tray\Xaml\Popup\*` (fallback `Tray\Xaml\*`). |
| Shadow (live) | As with Overflow, do **not** suppress the system ThemeShadow while patching. |
| Restore | Stop → `RestoreAllFills`; DWM mode (`paintPathXaml=false`) → restore without restarting Explorer. |

**Threading model (strict):** apply synchronously on the element's VTC thread; retry
on later `Add` events in the subtree (no `Loaded` / `DispatcherTimer`); deferred
reload work only through `weak_ptr` + `shutdown` flag; restore uses a heap payload
(`shared_ptr` + event), waits ≤250 ms, and holds no mutex while waiting.

## Related surface: Tray overflow (`TaskbarCompat`)

`TopLevelWindowForOverflowXamlIsland` (notification-area overflow) is **not**
UICompat and uses no subclass/SWCA patch. It uses the same WUX IXDE/TAP session as
the taskbar (Windhawk Taskbar Styler parity: one DLL, one Diagnostics consumer).
The HWND class does not drive styling; the island lives on the tray UI thread.

| Layer | Role |
|---|---|
| `kHardList` | `TopLevelWindowForOverflowXamlIsland` remains exempt (no Root/SWCA). |
| Loading | No separate LoadLibrary: TaskbarCompat is already in Explorer after Tray attach; process-wide VTC sees the overflow tree. |
| VTC | Type `SystemTray.NotificationAreaOverflow` and/or `Border#OverflowFlyoutBackgroundBorder` → `TrayOverflowPanelRegistry`. |
| Targets | `Border#OverflowFlyoutBackgroundBorder`: Background / Border* / CornerRadius / Shadow; `Grid#OverflowRootGrid` → Transparent (avoid double blur). |
| Settings | `Tray\BorderDrawMode` + `Tray\Xaml\Popup\*` (fallback `Tray\Xaml\*`). |
| Shadow (live) | Do **not** suppress system `ThemeShadow` (`Shadow:=nullptr` is not used); otherwise the flyout loses its shadow with custom corners. |
| Chrome capture | After a theme ClearValue, sampled BorderBrush/Shadow/CR are often 0; do **not** overwrite previously captured originals (`keepPrev` in `CaptureChrome`). |
| Restore | Stop → `RestoreAllFills`; DWM mode (`paintPathXaml=false`) → restore without restarting Explorer. |

**Background layers (keep distinct):**

| Element | Live Apply | Stop after theme |
|---|---|---|
| `Border#OverflowFlyoutBackgroundBorder` | Glass backdrop | `ClearValue` + Neutral ThemeResource Acrylic (epoch); cold Stop: `ClearValue` + `SetValue(original)` when available |
| `Grid#OverflowRootGrid` | Transparent Solid (prevents double blur) | **`ClearValue` only** — **no** Neutral |

Neutral on `OverflowRootGrid` puts a backdrop over the whole XAML island (including
the shadow area / “invisible” part of the HWND), above the flyout, creating a
visually doubled background. Do not fix Overflow by changing
`TaskbarBackgroundRegistry`; the taskbar bar is stable independently.

**Chrome Stop:** `BorderBrush` / `Thickness` / `CornerRadius` / `Shadow` use
`SetValue` with the retained original values. After a theme change, `ClearValue` on
Border* does **not** rebind system chrome (corners/border are lost while the live
shadow remains).

**Threading model:** same as InputSwitcher (sync VTC apply, event-driven retry,
`weak_ptr` + `shutdown` on reload, restore ≤250 ms). Do not change the unload path.

## Related surface: HoverFlyout (`TaskbarCompat`)

App previews/flyouts above taskbar buttons (`XamlExplorerHostIslandWindow` host)
are **not** UICompat / ExplorerCompat and use no subclass/SWCA patch. They use the
same WUX IXDE/TAP session as TaskbarCompat (Windhawk Taskbar Styler parity). HWND
class does not drive styling; only XAML chrome is patched, and DWM on the host is
left untouched.

| Layer | Role |
|---|---|
| `kHardList` | `XamlExplorerHostIslandWindow` remains exempt (no Root/SWCA). |
| Loading | No separate LoadLibrary: TaskbarCompat is already in Explorer after Tray attach; process-wide VTC sees the HoverFlyout tree. |
| VTC | `Taskbar.TaskbarBackground#HoverFlyoutBackgroundControl` / `Grid#HoverFlyoutGrid` → anchor; `Border#HoverFlyoutBackground`; `Rectangle#BackgroundFill` / `#BackgroundStroke` under HoverFlyout (route **before** tray `TaskbarFrame` to avoid false pending state). |
| Targets | Fill → backdrop; Stroke → Collapsed (top edge). Chrome follows the corner policy below. |
| Settings | `Tray\BorderDrawMode` + `Tray\Xaml\Preview\*` (fallback `Tray\Xaml\*`). Corners and tint are configured in GS (Preview tab). Tint is independent of Effect Disable/System. Blur is described in the EffectType Blur section above. |
| Corners / shadow | **`CornerType≠0`:** set `Shadow:=` (donor: ThemeShadow differs from custom R); use own perimeter `Fill.Stroke` + `RadiusX=R`; Border Thickness=0. **`CornerType=0`:** keep system ThemeShadow; do not clip system grid/CR; tint via `Border.BorderBrush/Thickness` (system CR); if Border* is unavailable, use `Fill.Stroke` without changing RadiusX. R = `XamlCornerRadiusDip` from trayH; do not use ActualHeight. |
| Restore | **One** path: `RestorePanelVisuals` / `RestoreChrome`. Stop → `RestoreAllFills`; live XAML→DWM (`paintPathXaml=false`) → the same `RestorePanelVisuals` (not a `ClearValue` stub). |

**Threading model:** synchronous VTC apply; corners/tint use `Dispatcher.RunAsync` +
`RetryUnresolved` (no SizeChanged / no ActualHeight read for HoverFlyout);
`weak_ptr` + `shutdown` on reload; restore ≤250 ms.

## Related surface: Taskbar ToolTip (`TaskbarCompat`)

Taskbar tooltips (`Xaml_WindowedPopupClass` host, WUX `ToolTip`) are **not** UICompat /
ExplorerCompat and use no subclass/SWCA patch. They use the same WUX IXDE/TAP
session as TaskbarCompat.

| Layer | Role |
|---|---|
| `kHardList` | `Xaml_WindowedPopupClass` remains exempt (no Root/SWCA). |
| Loading | No separate LoadLibrary: TaskbarCompat is already in Explorer after Tray attach; process-wide VTC sees the ToolTip tree. |
| VTC | Type `Windows.UI.Xaml.Controls.ToolTip` (or `*.ToolTip`) → `TrayTooltipPanelRegistry`. |
| Targets | `ToolTip`: Background / Border* / CornerRadius / Shadow; first nested `Border` → Transparent (avoid double blur). |
| Settings | `Tray\BorderDrawMode` + `Tray\Xaml\Tooltip\*` (fallback `Tray\Xaml\*`). |
| Corners | `XamlPopupCornerRadiusDip`: R always derives from taskbar thickness (horizontal height / vertical width); for MaxRound, if `popupH < 2×R_tray`, use Increased; otherwise use R_tray. XAML CornerRadius only; **no** DWM on the host HWND. |
| Restore | Stop → `RestoreAllFills`; DWM mode (`paintPathXaml=false`) → restore without restarting Explorer. |

**Theme → Stop / Unregister (Background):**

- After `RecaptureAfterThemeChange`, `m_themePreferNeutralRestore` makes Stop restore
  use `ClearValue(Background)` + Neutral ThemeResource Acrylic (as for Overflow
  Border / Tray Menu).
- Do **not** `SetValue(originalBackground)` on ToolTip Background: Unregister/Stop
  before or without an epoch stamps a brush from the **old** theme. The instance
  often survives unload, leaving the tooltip in the captured light/dark appearance
  after a style change with the platform stopped.
- Cold path (epoch off): `ClearValue(Background)` only, without
  `SetValue(original)`. Chrome (Border*/Shadow/CR) still uses `SetValue(originals)`.

**Threading model:** sync VTC + SizeChanged for corners after layout; `weak_ptr` +
`shutdown` on reload; restore ≤250 ms.

## Related surface: Taskbar MenuFlyout (`TaskbarCompat`)

Tray and Start-button context menus (`Xaml_WindowedPopupClass` host,
WUX `MenuFlyoutPresenter`) use the same IXDE/TAP session as the taskbar.

| Layer | Role |
|---|---|
| `kHardList` | `Xaml_WindowedPopupClass` remains exempt (no Root/SWCA). |
| Loading | TaskbarCompat loads after Tray attach; process-wide VTC. |
| VTC | Type `Windows.UI.Xaml.Controls.MenuFlyoutPresenter` → `TrayMenuFlyoutPanelRegistry`. |
| Targets | Child `Border`: Background / Border* / CornerRadius / Shadow; Presenter Background → Transparent + same CornerRadius. Do **not** call `GetElementVisual` on Presenter. |
| Settings | `Tray\BorderDrawMode` + `Tray\Xaml\Menu\*` (fallback `Tray\Xaml\*`). |
| Corners | As for ToolTip; set CornerRadius after SizeChanged (layout > 0). XAML only — **no** DWM on host HWND (breaks UWP shadow insets). |
| Restore | **One** path: `RestorePanelVisuals` (Border + Presenter CR/BG). Stop and live XAML→DWM use the same path, without duplicate stubs; async work reads live `paintPathXaml`. |

**Threading model:** as for ToolTip (SizeChanged for first display).

### Restore contract (Stop ≡ XAML→DWM)

| Event | Lifecycle | Call |
|---|---|---|
| **Stop** | `shutdown=true`, clear map, Unadvise | `RestoreAllFills` → per-registry `RestoreAll` → same `RestorePanelVisuals` |
| **XAML→DWM** | TAP alive | `ReloadSettingsAndReapply` → `!paintPathXaml` → **same** `RestorePanelVisuals` / `RestoreFill` |

Forbidden: a separate `ClearValue` stub for HoverFlyout; stale `settingsCopy` in
async work without rereading the path. For the bar, `RestoreFill` with an empty
original uses `ClearValue(Fill)` (system XAML backdrop after Stop in DWM mode).

## Two rendering paths (`Tray\BorderDrawMode`)

| Mode | UI (Win11) | Background | Border | Corners |
|---|---|---|---|---|
| **0 = DWM/SWCA** | “DWM/SWCA” segment | SWCA on `Shell_*TrayWnd` (`Tray\EffectType` 0–8) | `DWMWA_BORDER_COLOR` | `DWMWA_WINDOW_CORNER_PREFERENCE` |
| **1 = XAML** | “XAML” segment | Brushes on `BackgroundFill` / zones (`Tray\Xaml\EffectType`) | `BackgroundStroke` Fill | XAML `RadiusX/Y` or tile `CornerRadius` |

On **Windows 10**, the mode segment is absent; only DWM/SWCA is available
(TaskbarCompat is not loaded).

### Shared keys (`Tray\`)

| Key | Meaning |
|---|---|
| `BorderDrawMode` | 0 DWM/SWCA / 1 XAML |
| `LightMode_GradientColor` / `DarkMode_GradientColor` | DWM/SWCA tint |
| `CornerType` | DWM path: 0–3 (Default / Rect / Round / SmallRound) |
| `LightMode_BorderColor` / `DarkMode_BorderColor`, `NoBorderColor`, legacy `BorderColor` | DWM border color |

### XAML-only panel keys (`Tray\Xaml\`)

| Key | Meaning |
|---|---|
| `EffectType` | 0 Disable, 1 Transparent, 2 Solid, 3 Blur, 4 Acrylic, 5 System (original backdrop) |
| `CornerType` | 0–5: Default / Rect / Round / SmallRound / **Increased** (R = NC system) / **MaxRound** (R = thickness/2) |
| `SeparateZones` | 0/1 — separate tiles (start/widgets, center=Start+apps, end=tray); computed on primary/cross axis and supports horizontal and vertical taskbars |
| `LightMode_GradientColor` / `DarkMode_GradientColor` | XAML tint; **missing key** = system backdrop |
| `LightMode_BorderColor` / `DarkMode_BorderColor`, `NoBorderColor` | XAML border; **missing value** = system stroke (after capture). Tint is independent of `CornerType`. Pre-capture / GS fallback: ChartView (`Tray` / `Tray\Xaml` / `Tray\Xaml\*`). |
| `CachedSystemStrokeArgb` | Sampled stroke before patching (written by TaskbarCompat `NoteSystemStrokeArgb`). GS “Default” for `Tray\Xaml*` writes this ARGB (otherwise ChartView). When visual style changes / `InvalidateSystemBrushSamples` runs, the HKCU value is **deleted** to avoid a stale theme producing the wrong default / Stop restore. |

`System` (and legacy Mica/MicaAlt 5/6) uses the island brush without replacement.

### Related surfaces (`Tray\Xaml\{Popup|Preview|Menu|Tooltip}`)

The same value names as the panel apply. If a value is **missing**, read it from
`Tray\Xaml\*`. In GS, these are on the Taskbar tab of the Related Surfaces Pivot
(XAML path only).

| Surface | Settings branch | Applied by |
|---|---|---|
| **Popup** | `Tray\Xaml\Popup` | UICompat: NC / QS / Start / Search chrome; TaskbarCompat: Overflow / InputSwitcher |
| **Preview** | `Tray\Xaml\Preview` | TaskbarCompat: HoverFlyout (corners + border tint) |
| **Menu** | `Tray\Xaml\Menu` | UICompat MenuFlyout/JumpList/SearchWebView + TaskbarCompat Tray MenuFlyout |
| **Tooltip** | `Tray\Xaml\Tooltip` | TaskbarCompat: taskbar tooltips |

AppContainer map: `Local\GlassPlatform.TrayXamlPolicy.v3` (slots: bar + Popup +
Menu).

## XAML border vs. stroke (XAML mode)

Tinting `BorderBrush` / thickness on menus, tooltips, Overflow, InputSwitch, Jump
List, and HoverFlyout does **not** depend on `wantCorners` / `CornerType` or on
Effect Disable/System. Corners (CR) are applied when CornerType is nonzero, including
Preview / HoverFlyout.

| CornerType | Panel border geometry |
|---|---|
| **0 Default** | System `BackgroundStroke` (usually top edge); custom color uses Fill / stroke brush |
| **1–3** (Rectangle / Round / SmallRound) | Perimeter on `RootGrid` (`BorderThickness=1` + `BorderBrush`); `BackgroundStroke` is Collapsed |

| NoBorderColor | DWM `BORDER_COLOR` | XAML |
|---|---|---|
| 1 | NONE | No stroke patch / no perimeter |
| 0 | NONE (`colorUseNone`) | See CornerType table above |

On the **DWM/SWCA** path, XAML stroke is hidden (Fill=0); DWM draws the border.

## Apply order on `Shell_*TrayWnd`

`ApplyRootSwcaBackdrop` runs on the tray thread:

| Step | Action |
|---|---|
| 0 | `TaskbarHooks::SyncHooksForTrayPaintPath` — SWCA IAT hook in `Taskbar.dll` **always**: DWM protects Glass accent; XAML force-clears it |
| 1 | Backdrop: for XAML, SWCA Transparent + `gradientColor=0`; otherwise `Tray\EffectType` |
| 2 | `ApplyBorderEffect`: for XAML, DWM border NONE + `DONOTROUND`; for DWM, CornerType + BorderColor |
| 3 | `TaskbarCompat_ReloadSettingsAndReapply` |
| 4 | Redraw trays (without `RDW_FRAME` for XAML; override with `DebugXamlRedrawWithFrame=1`) |

### Live path switching

| Transition | Action |
|---|---|
| **SWCA → XAML** | IAT remains; force-clear SWCA (Transparent+grad=0); turn off DWM corners/border; reload XAML |
| **XAML → SWCA** | IAT protects Glass accent; apply EffectType + DWM corners/border; reload XAML (fill transparent) |
| **Platform startup** | `OnTaskbarModuleLoaded`: install SWCA IAT hook on Taskbar.dll |

## Separate zones (`Tray\Xaml\SeparateZones=1`)

UI: **Separate zones** button in the **Border colors** spoiler header; Windows 11 +
XAML mode only. Disabled when the corner gate is off (`CornerType` is missing).

Runtime behavior:

1. Hide the unified layer: `TaskbarBackground` Opacity=0, `BackgroundFill`
   Collapsed, `RootGrid.Background`=null.
2. Bounds: left=Widgets, center=union(Start + exact `TaskListButton`, clip),
   tray=`SystemTrayFrameGrid`; add `padX` on both sides, not at taskbar edges.
3. Left/center/tray use overlay `Border`s on `RootGrid`; do not patch
   `SystemTrayFrameGrid` (it breaks content).
4. If fewer than two zones are available, soft-fail to a single tile.

## CornerType

| Index | UI | DWM (`Tray\`) | XAML (`Tray\Xaml\`) |
|---|---|---|---|
| 0 | Default | `DWMWCP_DEFAULT` | Radius ≈ 8 |
| 1 | Rectangle | `DONOTROUND` | 0 |
| 2 | Round | `ROUND` | 8 |
| 3 | SmallRound | `ROUNDSMALL` | 4 |
| 4 | Increased | — (XAML only) | **R = 16** (between Large and MaxRound) |
| 5 | MaxRound | — (XAML only) | **R = taskbar thickness / 2** (horizontal height / vertical width; semicircular ends) |

**Migration:** schema `Tray\Xaml\CornerTypeSchema`. Layout 0/1 (without
Increased): `CornerType=4` → 5. Schema ≥2: `4` = Increased.

**Missing key** (gate off) ≠ Default. SeparateZones is disabled when the corner
key is missing. On the **XAML** path the DWM corner preference for the HWND is
always `DONOTROUND` (rounding is applied on RootGrid/zones). Legacy fallback: if
`Tray\Xaml\CornerType` is missing, read `Tray\CornerType`.

## OpenGlass policy

**Runtime:** controlled by registry. **UI:** an information banner; OpenGlass policy
does **not** disable the DWM/SWCA|XAML mode segment.

### Debug registry keys (Tray)

| Key | Value | Purpose |
|---|---|---|
| `DebugXamlRedrawWithFrame` | 1 | Restore `RDW_FRAME` for XAML redraw |
| `DebugXamlStrokeMode` | 0/1/2 | A/B stroke geometry |
| `DebugXamlStrokeInset` | px | Override inset |

## Live reload (GlassSettings → GlassCompat)

| UI action | ReloadRender flags |
|---|---|
| EffectType (DWM), CornerType (DWM), gradient (DWM) | `TaskbarSwca` |
| BorderDrawMode, SeparateZones, XAML EffectType/tint/corners | `TaskbarBoth` |
| BorderColor preview/commit (XAML) | `TaskbarXaml` |
| BorderColor (DWM) | `TaskbarSwca` |

## LightMode_* / DarkMode_* in `Tray\` / `Tray\Xaml*`

The active light/dark-mode branch for the taskbar and related surfaces (TaskbarCompat,
UICompat, and the `TrayXamlPolicy` map) uses `ThemeHelper::IsTrayXamlDarkMode()`:
uxtheme `#132` (`ShouldAppsUseDarkMode`), falling back to
`Personalize\AppsUseLightTheme==0`. Do not use `#139` (often false in host /
AppContainer even in dark mode) or `COLOR_WINDOW` (still used for Root/Menu BWM keys).
