# UICompat

**Related code:** `UICompat/` · **Path guide:** [docs/UICompat-CoreWindow.md](docs/UICompat-CoreWindow.md) · **Paint settings:** [TaskbarCompat/docs/TaskbarBorders.md](../TaskbarCompat/docs/TaskbarBorders.md) (CoreWindow / `Tray\Xaml\*` section)

## Purpose

`UICompat.dll` patches XAML NC/QS/Jump List/Start/Search surfaces (not HWND
subclasses, TaskbarCompat, or ExplorerCompat):

| HWND | Processes | Surface |
|---|---|---|
| `Windows.UI.Core.CoreWindow` | SEH / SMEH / SearchHost / SearchApp | NC / Jump List / Start / Search |
| `ControlCenterWindow` | `ShellHost.exe` | Quick Settings (24H2+) |

| Surface | Processes | Status |
|---|---|---|
| Notification Center / Action / Control | `ShellExperienceHost.exe`, `ShellHost.exe` | **active** (IXDE on UI thread; pre-show tall NC / sized QS — [UICompat-CoreWindow.md](docs/UICompat-CoreWindow.md)) |
| NC/QS context menu (`Xaml_WindowedPopupClass` / PopupHost) | SEH / ShellHost | **active** (`MenuFlyoutPresenter` → `NcMenuFlyoutPanelRegistry`) |
| Start context menu (`Xaml_WindowedPopupClass` / PopupHost) | `StartMenuExperienceHost.exe` | **active** (`MenuFlyoutPresenter` → `NcMenuFlyoutPanelRegistry`; user card / `FlyoutPresenter` out of scope) |
| Start tooltip (`Xaml_WindowedPopupClass`) | `StartMenuExperienceHost.exe` | **active** (`ToolTip` → `ShellTooltipPanelRegistry`; VTS3 corners for SMEH) |
| Search context menu (in-tree CoreWindow) | `SearchHost.exe` / `SearchApp.exe` | **active** (`MenuFlyoutPresenter` → `NcMenuFlyoutPanelRegistry`; Blur→Acrylic) |
| Jump List (taskbar buttons) | `ShellExperienceHost.exe` | **active** (`Border#JumpListRestyledAcrylic` → `JumpListPanelRegistry`) |
| Start Menu | `StartMenuExperienceHost.exe` | **active** (IXDE on CoreWindow UI thread) |
| Search | `SearchHost.exe` / `SearchApp.exe` | **active** (IXDE on UI thread, deferred PostMessage) |

The model follows Windhawk NC / Start Menu Styler: one DLL, WUX IXDE
(`Windows.UI.Xaml.dll`).

## ShellSurface Start/Search

`UiVisualTreeWatcher` accepts only `Border` elements with exact names from the
allowlist:

| Process | Names | Action |
|---|---|---|
| Start | `AcrylicBorder` | Background + Border* + CornerRadius |
| Start | `AcrylicOverlay` | Visibility Collapsed |
| Search | `AppBorder` | Background + Border* + CornerRadius |
| Search | `LayerBorder` | Visibility Collapsed |
| Start/Search | `DropShadow`, `dropshadow`, `RootGridDropShadow`, `StartDropShadow` | Opacity 0 |

Names vary by Windows version. Unknown names/types are skipped (fail-closed), so a
new Windows build may require a temporary `type + name + tid` dump and adding
confirmed aliases. `BorderGrid`, `OuterBorderGrid`, and `AccentAppBorder` are not
targets currently.

Original Background/Border*/CornerRadius/Visibility/Opacity values are saved using
`IVisualTreeService3` handles and restored on Stop or when switching to DWM mode.
Capture succeeds only if the required property is available (Background for
`AppBorder`); otherwise background Apply is skipped. Do not use WinRT getters for
these properties or `ClearProperty` on ShellSurface.

## Project structure

| Directory / file | Role |
|---|---|
| `UICompat.cpp`, `dllmain.cpp`, `UICompat.def` | Lifecycle / Notify exports |
| `config/UiRegistry.*` | Read `Tray\` / `Tray\Xaml\` (+ AppContainer map) |
| `xaml/XamlDiagInit.*` | IXDE NC (STA) / ShellSurface (UI thread) |
| `xaml/ModuleThread.*` | Module background threads: DLL pin + `FreeLibraryAndExitThread`, `JoinAll` on Stop, bit 33 `UICompat_DebugComState` |
| `xaml/UiTapSite.*` | `IXamlDiagnostics` TAP site |
| `xaml/UiVisualTreeWatcher.*` | VTC → panel registries |
| `xaml/NotificationCenterPanelRegistry.*` | NC grids: Background + Border*/CornerRadius + L1Chrome |
| `xaml/NcMenuFlyoutPanelRegistry.*` | NC/QS + Start + Search MenuFlyoutPresenter > Border; SMEH corners via VTS3; Search Blur→Acrylic |
| `xaml/JumpListPanelRegistry.*` | SEH Jump List: Border#JumpListRestyledAcrylic (+ companion clear) |
| `xaml/ShellSurfacePanelRegistry.*` | Start/Search borders: backdrop + corners + border + overlay/shadow |
| `xaml/ShellTooltipPanelRegistry.*` | Start/Search ToolTip: backdrop + corners (VTS3 for SMEH) + border + transparent innerBorder |
| `xaml/SearchWebViewPanelRegistry.*` | Search WebView2 context menu: CSS `.contextMenu` |
| `xaml/brushes/*`, `xaml/effects/*` | Backdrop / blur (as in TaskbarCompat) |
| `xaml/XamlClassFactory.*`, `DllGetClassObject.cpp` | COM TAP factory |

Solution Explorer filters mirror the disk: `config`, `xaml`, `xaml\brushes`,
`xaml\effects` (`UICompat.vcxproj.filters`).

## Exports (`UICompat.def`)

| Export | Caller |
|---|---|
| `UICompat_Initialize` / `Shutdown` / `IsShutdownComplete` | GlassCompat Ensure / ExecuteShutdown |
| `UICompat_NotifyCoreWindow` | `WndCompat` `CoreWindowHost_Attach` (NC; redirects Start/Search) |
| `UICompat_NotifyShellSurfaceWindow` | Start/Search — IXDE on CoreWindow UI thread |
| `UICompat_HandleWinEvent` | Optional WinEvent bridge (if connected) |
| `UICompat_ReloadSettingsAndReapply` | Live settings reload |
| `UICompat_ReleaseIxdeSurfaceInterest` | Detach / stop surface |
| `DllGetClassObject` / `DllCanUnloadNow` | IXDE TAP (PRIVATE) |

## Important considerations

- Do **not** load GlassCore in CoreWindow hosts (IAT/Immersive breaks NC).
- `CoreWindow` in `kHardList` is SWCA/Root **exempt**, not an injection ban.
- Attach only through `CoreWindowHost` + `GlassAttachGate` in
  `IsCoreWindowHostProcess()`.
- AppContainer: global INCONTEXT often does **not** load the DLL; the host performs
  remote `LoadLibrary` + bootstrap (`CoreWindowHostInject`).
- SEH/SMEH/SearchHost are often PLM-“Paused”: before CRT inject/unload, call
  `IPackageDebugSettings` EnableDebugging+Resume; do **not** Suspend before FreeSelf.
- Start/Search: IXDE only on the CoreWindow UI thread + tid filter in VTC.
- NC pre-show: tall `CoreWindow` (`cy≥600`); QS: sized `ControlCenterWindow` — do
  not use IXDE with a toast/1×1 sibling.
- Reload: `UpdateSettings`/Reapply **without** ClearValue-Recapture (unlike
  TaskbarCompat).
- Media QS: backdrop on `MediaTransportControlsRegion`; Root Transparent; Stop
  uses ClearValue + Acrylic fallback when there is a theme hole.
- For a new XAML layout, first capture a temporary tree dump, then narrowly expand
  the allowlist with confirmed targets; do not leave the dump in final code.
- Shutdown: Taskbar-style (no long `CoFreeUnusedLibraries` on CW); path=1 FreeSelf
  without waiting for HostShutdown.
- Background threads (IXDE install, SEH/ShellHost retry, Advise/CatchUp) must use
  **only** `ModuleThread::Start`. Bare `CreateThread` + `CloseHandle` survived
  `FreeLibrary(UICompat)` (SEH dump 26100: `Sleep(3000)` → c0000005 in the unloaded
  image). Retry delays use `InterruptibleSleepMs`; Stop waits for
  `ModuleThread::JoinAll` (8 s) before `UICompat_StopXamlDiagnostics` exits.
