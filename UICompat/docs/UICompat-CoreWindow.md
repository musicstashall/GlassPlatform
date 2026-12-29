# UICompat — CoreWindow / Notification Center / Start / Search

This document describes `UICompat.dll`: XAML patching for **Notification Center**,
**Quick Settings**, **toast** (SEH), **Start**, and **Search** through IXDE on
`Windows.UI.Xaml` (UWP). HWNDs: `Windows.UI.Core.CoreWindow` (SEH / SMEH /
SearchHost) and `ControlCenterWindow` (ShellHost 24H2+).

Brief contract and paint registry: [TaskbarBorders.md](../../TaskbarCompat/docs/TaskbarBorders.md) (CoreWindow
section).
Module: [README.md](../README.md).
GlassCompat unload: [GlassCompat-unload.md](../../GlassCompat/docs/GlassCompat-unload.md).

> **Do not confuse:** “NC” here means **Notification Center** (Action Center / Control
> Center). The flyout **NC border** (non-client GDI) has a separate guide:
> [FlyoutBorderPaintOrder.md](../../GlassCore/docs/FlyoutBorderPaintOrder.md).

## Why a separate DLL

| Module | HWND / surface | Runtime |
|--------|----------------|---------|
| TaskbarCompat | `Shell_*TrayWnd` island | explorer, WinUI IXDE |
| ExplorerCompat | Cabinet / popup islands | explorer |
| **UICompat** | `CoreWindow` / `ControlCenterWindow` | SEH / ShellHost / SMEH / SearchHost |

NC/Start/Search surfaces are **not** subclassed. Patching uses only the Visual Tree (TAP + VTC), as in Windhawk NC / Start Menu Styler.

## Processes

| Exe | HWND | Surface | Remote injection (host) |
|-----|------|---------|----------------------|
| `ShellExperienceHost.exe` | `Windows.UI.Core.CoreWindow` | NC / Calendar / Control / toast | **yes** (PLM thaw) |
| `ShellHost.exe` | `ControlCenterWindow` | Quick Settings / Control (Win11 24H2+) | **yes** (no PLM thaw) |
| `StartMenuExperienceHost.exe` | `Windows.UI.Core.CoreWindow` | Start | **yes** (PLM thaw; TAP on the UI thread) |
| `SearchHost.exe` / `SearchApp.exe` | `Windows.UI.Core.CoreWindow` | Search | **yes** (PLM thaw; TAP on the UI thread, defer via PostMessage) |

Remote-injection list: `IsCoreWindowHostExe` in `GlassCompat/src/CoreWindowHostInject.cpp`.
PLM-freezable: `IsPlmFreezableCwHostExe` (SEH + SMEH + SearchHost + SearchApp).

Windhawk parity: SEH → `CoreWindow`, ShellHost → `ControlCenterWindow`, Start/Search → `CoreWindow`; all use IXDE from `Windows.UI.Xaml.dll` (not FrameworkUdk or Microsoft.UI.Xaml).

## TAP threading contract (critical)

There are two IXDE paths — **do not mix them**:

| Path | Processes | IXDE location | Advise | VTC filter |
|------|----------|----------|--------|------------|
| **NC** | SEH / ShellHost | the window’s **UI thread** (`RunFromWindowThread`, as for ShellSurface) | inline retry ×8 | `GetCurrentThreadId() == g_shellSurfaceThreadId` |
| **ShellSurface** | SMEH / SearchHost / SearchApp | **UI thread CoreWindow** (`UICompat_NotifyShellSurfaceWindow`) | **short-lived thread** | `GetCurrentThreadId() == g_shellSurfaceThreadId` |

### How the previous Start/Search regression was fixed

Previously, Start/Search used the NC path: `NotifyCoreWindow` from GlassGuiThread → IXDE on another STA → `OnVisualTreeChange` without a thread-ID filter → AV `0xC0000005` in `Windows.UI.Xaml.dll` + WerFault / PID-churn.

Fix (following the Windhawk Start Menu Styler model):

1. Marshal to the CoreWindow thread: `WH_CALLWNDPROC` + `SendMessageTimeoutW` with a private registered message (`RunFromWindowThread`).
2. **SearchHost**: synchronous initialization is too early — defer it using `PostMessage` + `WH_GETMESSAGE`.
3. CAS `g_shellSurfaceThreadId` → `InitializeXamlDiagnosticsEx` **on this same thread**; endpoint: `VisualDiagConnection1`, on `ERROR_NOT_FOUND` — try each in turn `VisualDiagConnection2..N`.
4. `AdviseVisualTreeChange` from a separate thread (otherwise it hangs in `Advising::RunOnUIThread`).
5. VTC: a foreign thread ID → `S_OK` without `FromHandle`.

NC (SEH/ShellHost) also uses UI-thread IXDE; otherwise `CatchUpExistingNcPanels` on the STA would see `Window::Current()==nullptr` → QS would be patched only on the second display.

### Pre-show NC (SEH) and early QS (ShellHost)

Goal: apply **before** the first user-visible SHOW (cloaked is OK), so the first frame already has the customization.

| Surface | Trigger | Defer / retry |
|-------------|---------|----------------|
| **NC (SEH)** | HR16 `PostRemoteAttachExisting` → `AttachExisting` (HWNDs are sorted by descending `cy`) → UI-thread IXDE → CatchUp + Apply | `cy < 600` (toast/1×1) → Defer; then search for a tall `CoreWindow` (`cy ≥ 600`) and retry. Do **not** use `Sleep(500)` for Advise (caused late customization after uncloaking). |
| **QS (ShellHost)** | the same HR16 / Attach; IXDE **only** with `ControlCenterWindow` | a sibling `CoreWindow` or `ControlCenterWindow` with `cx/cy ≤ 0` → Defer; retry when `ControlCenterWindow` has a nonzero size (LOCATIONCHANGE / SHOW / delayed enum). |

- Do **not** substitute EffectType (Acrylic `4` remains AcrylicBrush; do not force Blur).
- Host `CatchUpCoreWindowsForPids` under H47 (`if (false)`) — do **not** enable blindly (storm / host AV).
- SEH delayed CatchUp after Advise: short retry **50 ms** (CATCHUP+REAPPLY), not 500 ms.

### XAML Diagnostics conflict

There can be only **one** IXDE consumer in a process. Running Windhawk Start Menu Styler / TranslucentTB / another TAP in the same SMEH/SearchHost causes a conflict (as with Taskbar Styler).

## Layers (top to bottom)

```
GlassCompat host (rundll32)
  ├── ACL peer DLL (ALL APPLICATION PACKAGES)
  ├── CoreWindowHostInject::Refresh (non-blocking; one inject worker thread per CW host, SEH first)
  │     ├── SEH not CreateProcess (AppX cold-start → FailFast); inject while SEH is running
  │     ├── PLM thaw: IPackageDebugSettings EnableDebugging + Resume
  │     ├── CreateRemoteThread(LoadLibrary GlassCompat)
  │     ├── RemoteBootstrap → GlassGuiThread (+ UICompat eager)
  │     ├── process-wide SetWinEventHook(INCONTEXT, pid) — host thread only (PumpHost)
  │     └── Post AttachExisting / REMOTE_SHOW (cloaked OK)
  └── Stop: Unhook → HostShutdown → ForceUnloadResiduals
        ├── remote UICompat_Shutdown only if schedulable (thaw+probe)
        ├── PLM Resume
        ├── Signal unload
        └── DisableDebugging only if the DLL has already been unloaded

WndCompat
  ├── WindowClassifier: CoreWindow → ShellNotificationCore | ShellStartMenuCore
  ├── GlassAttachGate: surface only in the host process
  └── CoreWindowHost_Attach → NotifyCoreWindow | NotifyShellSurfaceWindow

UICompat
  ├── NC: NotifyCoreWindow → UI-thread IXDE (as for ShellSurface) → TAP
  ├── ShellSurface: NotifyShellSurfaceWindow → IXDE on the UI thread → TAP
  ├── UiVisualTreeWatcher → panel registries
  ├── NotificationCenterPanelRegistry
  ├── NcMenuFlyoutPanelRegistry (context menu NC/QS + Start + Search)
  ├── JumpListPanelRegistry (Jump List taskbar buttons in SEH)
  └── ShellSurfacePanelRegistry (Start + Search)
```

## Notification Center — patched elements

| Element | Patch |
|---------|------|
| `NotificationCenterGrid` | `Background`, `BorderBrush` / `BorderThickness`, `CornerRadius` |
| `CalendarCenterGrid` | same |
| `ControlCenterRegion` | same (Quick Settings in ShellHost) |
| `MediaTransportControlsRegion` | Backdrop + Border*/CornerRadius (visible backdrop of the media card) |
| `MediaTransportControlsRoot` | Background → Transparent (Windhawk); border/corners on Region, not Root |
| L1 outer `Border` | Visibility Collapsed for borderless mode (if found `L1Grid`; absent in some builds) |
| `MenuFlyoutPresenter` (popup host) | child `Border`: Backdrop + Border* + CornerRadius; Presenter Background → Transparent |
| `Border#JumpListRestyledAcrylic` | Backdrop + Border* + CornerRadius; companion `JumpListAcrylic` → Transparent |

### Apply / Reapply (NC·QS) — avoid duplicate Acrylic and getting stuck with stock styling

| Rule | Reason |
|---------|--------|
| `keepExistingBg`: repeated Register/Reload **does not** create a new `AcrylicBrush`, when the effect/tint are unchanged | otherwise, a compositor Backdrop reconnect causes late visual customization |
| **Exception:** `MediaTransportControlsRegion` — keep **disabled** (the shell often overwrites the background) | otherwise, the card remains stock despite `bgPatched` being set |
| `PropertyChanged(Background)` on `NotificationCenterGrid` / `CalendarCenterGrid` / `ControlCenterRegion` / `MediaTransportControlsRegion`: external reset → reset keep + `PostReapplyIfActive` | shell overwrite (QS / calendar after a theme change) |
| UICompat Reload: only `UpdateSettings` / Reapply — **no** ClearValue-Recapture | Recapture during a general Reload breaks bindings/original values → QS stuck in the customized state, Stop `noOrig`, Search Invisible |
| Theme (`UiThemeBrushRefresh`): `RefreshBrushesAfterThemeChange` — invalidate keep + new brush; **not** live ClearValue | live customization after visual-style change |
| Theme → Stop: NC `clearOnRestore=true` for BG/BorderBrush; ShellSurface VTS3 ClearProperty BG; Menu ClearValue BG | otherwise Stop `SetValue` concrete brush from the **old** theme (log shows clearOnRestore=0 after the theme change) |

### Context menu / MenuFlyout (NC/QS/Start) + Search WebView menus

Context menus for Notification Center, Quick Settings, and Start (for example, “Power”) live in the HWND `Xaml_WindowedPopupClass` (the window title is often `PopupHost`). Patching uses **XAML** `CreateBackdropBrush` / `Tray\Xaml\EffectType` through `NcMenuFlyoutPanelRegistry` (source: `MenuFlyoutPresenter > Border`).

The **Search** menu is not `MenuFlyoutPresenter`, but a DOM in WebView2 (`.contextMenu` / `#menuContainer`). The system Acrylic/blur brush over WebView2 does not sample the swapchain (MS #7796/#8267); tint without blur makes the menu unreadable. Glass: `SearchWebViewPanelRegistry` — CSS `border` / `border-radius` from `Tray\Xaml\*`; remove the system outline (`box-shadow:none`, foreign `border` → ours or `none`); the background and frosted fill (`::before` background) are left untouched, on `::before` synchronize the radius.

| Layer | Role |
|------|------|
| `kHardList` | `Xaml_WindowedPopupClass` remains exempt (without Root/SWCA or DWM). |
| VTC (NC/QS/Start) | `MenuFlyoutPresenter` → `NcMenuFlyoutPanelRegistry`. |
| VTC (Search) | `HostedWebView*` / `WebView2` → `SearchWebViewPanelRegistry` (CSS). |
| XAML targets | Child `Border`: Background / Border* / CornerRadius; **not** `GetElementVisual` on Presenter. |
| Settings | Shared `Tray\BorderDrawMode` + `Tray\Xaml\*`. |
| Out of scope | User card (`FlyoutPresenter` / `UserTileButton`); system blur inside WebView menus. |
| Restore | Stop / `paintPathXaml==false`; WebView — clear CSS. |

Do not confuse with the Explorer Tray MenuFlyout (`TaskbarCompat` / `TrayMenuFlyoutPanelRegistry`) or toast (disabled).

**NcMenuFlyout fixes (2026-08-20):**

1. **Removed the canPatchBg gate** — the brush is always applied when `paintPathXaml` is set, regardless of whether VTS3 captured an original Background.
2. **Reuse the slot on a repeated handle** — RegisterPanel reuses the existing slot instead of creating one, fixes a backdrop-loss bug on the second display of the “Power” menu.
3. **RestoreBackgroundVts3 in Unregister** — when hidden (Remove VTC event) restores Background through VTS3 (SMEH), not only through ClearValue.

### ToolTip (Start/Search)

Tooltips in Start and Search live in the HWND `Xaml_WindowedPopupClass` (WUX `ToolTip`). Patched through `ShellTooltipPanelRegistry` (source: `TrayTooltipPanelRegistry` from TaskbarCompat).

| Layer | Role |
|------|------|
| VTC | `Windows.UI.Xaml.Controls.ToolTip` → `ShellTooltipPanelRegistry`. |
| Targets | ToolTip: Background / Border* / CornerRadius / Shadow=null; innerBorder (the first Border in the template) → Transparent (to prevent double blur). |
| VTS3 | SMEH: CornerRadius via `IVisualTreeService3` (WinRT get → fail-fast); SearchHost uses WinRT directly. |
| Settings | `Tray\BorderDrawMode` + `Tray\Xaml\Tooltip\*` (fall back to `Tray\Xaml\*`). AppContainer: snapshot `Local\GlassPlatform.TrayXamlPolicy.v4` (v3→v4: +20 bytes for the tooltip slot, 88→108). |
| Corners | `XamlPopupCornerRadiusDip` + panel thickness; CornerRadius after `TipLayoutReady`. |
| Thread ID | Add on the same UI thread as Start/Search ShellSurface. |

**Restart GlassPlatform after building:** v4 mapping is created only when the host starts; the old v3 mapping without a tooltip slot is rejected by the client due to a version mismatch.

### Jump List (taskbar buttons, SEH)

Right-clicking taskbar app buttons opens the Jump List in `ShellExperienceHost.exe` (`CoreWindow`). Source: Windhawk NC Styler / TranslucentShell (`Border#JumpListRestyledAcrylic`). Chrome only (backdrop / corners / tint / border); item/hover/`JumpViewUI.*` VisualState are not patched. Do not confuse with the Explorer Tray MenuFlyout.

| Layer | Role |
|------|------|
| VTC | `Border#JumpListRestyledAcrylic` → `JumpListPanelRegistry`. |
| Targets | Background / Border* / CornerRadius / Shadow=null; companion `Border#JumpListAcrylic` → Transparent. |
| Thread ID | Add on another STA (relative to the NC thread ID) — do **not** adopt the NC thread ID. |
| Settings | Shared `Tray\BorderDrawMode` + `Tray\Xaml\*` (without new keys). |
| Corners | `XamlPopupCornerRadiusDip` + panel thickness; CornerRadius after `SizeChanged`. |
| IXDE | Process-wide VTC after initialization with an NC-sized CoreWindow (`ShouldDeferSehToastSizedIxde` do not change). |

### Toast (app notification, SEH)

**Glass status: toast customization was discontinued** (2026-08-01). VTC consumes toast names (`toast_disabled`) without registry/apply, to avoid breaking NC/QS or Stop SEH. Parity with TranslucentShell / WindhawkBlur for toast is **not** supported. `ShouldDeferSehToastSizedIxde` remains: IXDE only with an NC-sized CoreWindow, not with toast/1×1.

### MediaTransport (QS) — Apply and Stop

**Apply (Windhawk parity):**

- `MediaTransportControlsRoot` — Transparent Background only (not Blur/Acrylic on Root).
- `MediaTransportControlsRegion` — custom Backdrop (`CreateBackdropBrush` / EffectType from `Tray\Xaml\*`).
- Do not write `BorderThickness{0}` over Unset/Binding for media (breaks layout after Stop).

**Stop restoration:**

- Remove chrome/backdrop; `InvalidateMeasure` / `InvalidateArrange` / `UpdateLayout` on Root and Region (and sibling).
- `clearOnRestore` → `ClearValue(Background)`. If **Region** has no brush after ClearValue, or Solid A=0 (a hole instead of theme Acrylic), fall back `AcrylicBrush` using the registry tint (preferable to a hole).
- Stop and live `paintPathXaml=false` — `RestoreSlotOnUiThread` (Win32 `ControlCenterWindow`), not only `CoreDispatcher.RunAsync` (a closed QS does not pump its queue). Live keepAlive: `clearRefs=false`. Before restoring to DWM — without `CaptureChrome`.

### ShellHost QS — IXDE only with ControlCenterWindow

In `ShellHost.exe`, the sibling `Windows.UI.Core.CoreWindow` (often 1×1) **does not** initialize IXDE; otherwise CAS tid is captured when `ControlCenterWindow`, Advise runs against an empty tree, QS customization appears only on the second SHOW.

IXDE starts with **sized** `ControlCenterWindow` (`cx/cy > 1`): SHOW / `EVENT_OBJECT_LOCATIONCHANGE` / delayed retry after deferring at zero size (see Pre-show above). AttachExisting when `cx/cy=0` does not initialize IXDE by itself.

### SEH AppContainer — host OOC forwarding

Global INCONTEXT often delivers CREATE/SHOW/FOREGROUND/**UNCLOAKED** CoreWindow to the host process. The host calls `NotifyRemoteCoreWindowShow` → posts GUI Attach/Reapply to SEH (do not return early without forwarding).

## Start / Search — patched elements

The watcher handles only `Windows.UI.Xaml.Controls.Border` (or the short type `Border`) with an exact allow-list name. Registration occurs on VTC `Add`; if TAP connects after the tree is built, a catch-up traversal is performed over `Window.Current`.

| Element | Role | Patch |
|---------|------|------|
| `Border#AcrylicBorder` | main Start background | Background + Border* + CornerRadius (in place) |
| `Border#AcrylicOverlay` | default Start overlay | `Visibility=Collapsed` |
| `Border#AppBorder` | main Search background/border | Background + Border* + CornerRadius (in place) |
| `Border#LayerBorder` | default Search layer | `Visibility=Collapsed` |
| `Border#DropShadow`, `dropshadow`, `RootGridDropShadow`, `StartDropShadow` | default shadow | `Opacity=0` |

`Grid#BorderGrid`, `Grid#OuterBorderGrid` and `Border#AccentAppBorder` are **not** in the current allow-list. Their mention in a previous version of this document was a preliminary hypothesis; the actual 24H2 dump confirmed the working Border targets listed above. Do not add Grid to this path without separate runtime proof: accessing them through the current approach previously caused AV/hang.

### Version compatibility of names

XAML names are not a public Windows contract. The current implementation intentionally fails closed:

- known names and casing variants are patched;
- unknown names or other element types are skipped without modifying the tree;
- if `AcrylicBorder`/`AppBorder` is renamed in a newer Windows version, customization will not apply to the corresponding surface, UICompat must not guess the role from an arbitrary neighboring Border;
- the parent path is not currently checked: if a new XAML layout adds another `Border` with the same known name, inspect a dump and narrow the matcher rather than relying on the name alone;
- known shadow-name variants are already listed separately.

To support a new build, temporarily add a narrow dump `type + name + tid` in `OnVisualTreeChangeImpl` for Start/Search only, open Start and Search, record the actual targets and their roles, then:

1. add verified names to `IsShellSurfaceTargetName`;
2. update `ShellSurfacePanelRegistry::ClassifyBorder`;
3. verify apply and Stop/DWM restoration;
4. remove the temporary dump before completing the task.

**Search limitation:** XAML chrome — `AppBorder` / `LayerBorder` / shadows + in-tree `MenuFlyoutPresenter > Border`; the main content is WebView (CSS is outside UICompat).

Settings source: `Tray\BorderDrawMode == XAML` + `Tray\Xaml\Popup\*` (NC/QS/Start/Search) / `Tray\Xaml\Menu\*` (MenuFlyout/JumpList) / `Tray\Xaml\Tooltip\*` (Start/Search ToolTip); missing value → fall back to `Tray\Xaml\*`. AppContainer: snapshot `Local\GlassPlatform.TrayXamlPolicy.v4` (v3→v4: +20 bytes for the tooltip slot, 88→108 bytes).

Reload: `kReloadRenderFlagTaskbarXaml` → `UICompat_ReloadSettingsAndReapply` (`UpdateSettings` / Reapply). Visual style: `+ kReloadRenderFlagUiThemeBrushRefresh` → `UICompat_RefreshBrushesAfterThemeChange` (without ClearValue). A sleeping process will not service the semaphore — on the next SHOW Attach → reapply reads the latest map (**eventual consistency**, do not add a separate wake on reload).

Before the first patch `ShellSurfacePanelRegistry` gets property indices from `IVisualTreeService3::GetPropertyValuesChain`, saves original values using `GetProperty` + retained `IInspectable`. `chromeCaptured` is set **only** if the required property was captured (for `AppBorder`/`AcrylicBorder` — Background); otherwise capture is retried and background Apply is skipped. Restore uses WinRT with the captured `IInspectable` (the same channel as Apply). Do not use unsafe WinRT property getters or `ClearProperty` here.

## Attach / first frame

1. The host detects SEH/SMEH/SearchHost (often **Paused**, meaning PLM-suspended) or ShellHost.
   `Refresh` only enumerates the hosts and starts one inject worker thread per PID (SEH first,
   at most one worker per PID). Steps 2–3 and the `ATTACH_EXISTING` post run in that worker, so
   hosts do not wait for each other and the host thread keeps pumping OOC WinEvents. A worker
   asks the host thread to install the WinEvent hooks (`PumpHost`), because a hook belongs to
   the thread that called `SetWinEventHook`. An OOC SHOW for a host that is not bootstrapped
   yet starts the same worker instead of loading from inside the WinEvent callback.
   `Shutdown` signals the workers and joins them (≤5 s) before removing the hooks.
   Startup stagger: SEH + ShellHost (visible surfaces) inject first; SMEH/SearchHost are
   deferred until the priority hosts are bootstrapped or 4 `Refresh` cycles (~12 s) pass.
   An OOC SHOW bypasses the stagger. This avoids the thundering herd of 4 parallel cold
   DLL mappings + AV scans that delayed SEH thread start by ~2 s.
2. PLM-freezable: the `IsFrozen` bit (`NtQueryInformationProcess`, microseconds) decides
   frozen/wake instead of the 150 ms Sleep-probe (~1.6 s on a frozen process). Frozen path:
   PLM `EnableDebugging` + `Resume` runs on a wake thread in parallel with load prep
   (snapshot + alloc + write are frozen-safe), with no re-probe inside the wake thread;
   the final gate before `CreateRemoteThread` checks the `IsFrozen` bit first and falls
   back to the 150 ms probe only when the bit says frozen/unknown (wake-before-load
   order). ShellHost does not require PLM thaw. Post-load base resolution walks the
   remote PEB over the already-open process handle (single ms) instead of a Toolhelp
   module snapshot (~235 ms on cold SEH); any anomaly falls back to the snapshot
   (`load ... res=1/0`). Round F5/S5b/S4/S6: the PEB walk checks name length before
   reading name buffers (F5 — the walk also used a broken `L'\\0'` terminator literal
   and never matched, always falling back to the snapshot); `Begin` already-loaded
   pre-check uses the PEB walk on the prep handle, with the Toolhelp snapshot only
   as fallback on `OpenProcess` refusal or an anomalous walk (S5b, semantics 1:1);
   bootstrap reuses the prep process handle instead of a second `OpenProcess` (S4);
   the host passes its freshly-read `AttachList` mode as the bootstrap thread
   parameter, and the target skips its `RegEnum` read only when the hint equals the
   built-in default for that exe (S6). DIAG-4 timers: host `freeMs`/`proMs`/`openMs`
   in the `load` line, target `ReadModeFromRegistry ... initMs`, WndCompat init
   sub-phases `darkMs`/`hookMs`/`ctlMs`/`regMs`/`scanMs`. Round 2 (DIAG-5+B1+C1):
   the target's initial `ProcessBlockList` load is built-in-only — the registry is
   merged on the first `Reload()`, since the DllMain gate already applied the list
   at load time (B1; the host gate generation still uses the full `Initialize()`);
   the resolved mode is cached after the first resolution and refreshed by
   `ReloadAttachListFromRegistry`, so later `ReadModeFromRegistry` calls do not pay
   a second registry enumeration (C1); `blockMs` is published to the `doinit` line,
   WndCompat reports `preMs`/`midMs` gaps, and the AttachExisting chain carries
   cross-process tick stamps (`attachExPost` → `attachExGui` → IXDE `tick`) (DIAG-5).
   Round 3 (S3b + log preconnect): `DllMain` no longer creates the watcher starter
   thread — it creates a gate event and queues threadpool work that waits on the
   gate (signaled at the end of attach), with the S3 starter thread kept as the
   R12 fallback if queueing fails; the worker also pre-warms the log client
   (`GlassLogClient::Preconnect`), as do the `WndCompat`/`UICompat` `DllMain`
   starter threads, so the first `DebugLog` in `Initialize` no longer pays the
   log-worker thread creation (~500 ms in a cold SEH). `guardMs`/`beginLogMs`
   join the `doinit` line (DIAG-6).
3. Bootstrap / DoInitialize: UICompat eager; **GlassCore skip**. DllMain starts the
   attach watcher outside the loader lock (S3b gate event + threadpool work;
   S3 starter thread only as fallback), so a cold SEH (~0.9 s watcher cost)
   returns from DllMain in ms while the watcher catches up in parallel;
   losing the race to the GUI thread is the normal early-return (DoInitialize writes
   the ActiveGui slot itself). The `doinit` line duplicates the DllMain/watcher/bootstrap
   vitals (`dllmainMs`, `watcherMs`, `ewCheckMs`/`ewSlotMs`/`ewCreateMs`, `initMs`) because
   the `load`/`Initialize: END`/`boot` lines can be lost in log bursts.
4. `WM_GLASS_COREWINDOW_ATTACH_EXISTING` / OOC SHOW → `CoreWindowHost_Attach` (cloaked OK). Attach on **SHOW/FOREGROUND** (Create is too early for `ControlCenterWindow`).
5. NC (SEH/ShellHost): `UICompat_NotifyCoreWindow` → UI-thread IXDE (`RunFromWindowThread`, as for ShellSurface) → TAP → VTC + catch-up on the UI thread (`Window::Current` is valid).
   Start/Search: `UICompat_NotifyShellSurfaceWindow` → UI-thread IXDE → TAP → VTC.

Hiding the surface (`SW_HIDE` / `DWMWA_CLOAK`) is **prohibited**.

## PLM / unload

| Action | API | Notes |
|----------|-----|---------|
| Thaw | `IPackageDebugSettings::EnableDebugging` + `Resume` | SEH + SMEH + SearchHost/SearchApp |
| State after injection | keep EnableDebugging until stop | otherwise PLM freezes the process again |
| State after unload | `DisableDebugging` **only** if the DLL has been unloaded | `Suspend` when stillLoaded freezes FreeSelf |
| ShellHost | without PLM pause/thaw | residual: Unhook → WM_NULL wake |
| ForceUnload remote UICompat_Shutdown | thaw + `IsRemoteProcessSchedulable` (≤150 ms); not schedulable → **skip** remote (restore on the path=1 StopEvent) | do not inflate the budget 20s×N |

Windhawk injects at process creation (CREATE_SUSPENDED + APC) — without a PLM cycle. Glass uses remote LoadLibrary into an already-running process → thaw is required.

## UICompat shutdown

On CoreWindow hosts:

1. `UICompat_Shutdown` (Unadvise panels, stop TAP), at the end `UICompat_StopXamlDiagnostics` — `ModuleThread::JoinAll(8000)`: wait for all module background threads to exit (IXDE-install STA, retry SEH tall / ShellHost sized, Advise and delayed CatchUp from `UiTapSite`). Retry threads sleep in `InterruptibleSleepMs` and wake on `g_xamlStopRequested` within ≤50 ms.
2. `FreeLibrary(UICompat)` without a long `CoFreeUnusedLibraries`.
3. If residual references remain — `TryDropIxdeResidualModule`: GlassCompat pins the module while polling `UICompat_DebugComState` and **does not** release the residual reference while bit 33 is set (live `ModuleThread` instances) — each such thread holds its own reference and releases it itself through `FreeLibraryAndExitThread`.
4. GlassCompat FreeSelf path=1 (GUI) without waiting for HostShutdown.

Background: a dump ShellExperienceHost 26100 (01.11.2026) — retry thread `ScheduleSehTallIxdeRetry` (`CreateThread`+`CloseHandle`, `Sleep(3000)`) woke after `FreeLibrary(UICompat)` → c0000005 with RIP in the unloaded image. Stop waited only for the flag `g_installThreadActive` and did not account for retry threads.

## Anti-patterns

- Root_Attach / SWCA on CoreWindow / ControlCenterWindow (keep exempt in `kHardList`).
- GlassCore in SEH/ShellHost/SMEH/SearchHost.
- `TerminateProcess` target processes on stop.
- Remote LoadLibrary into a PLM-frozen process without thaw.
- Running the inject chain (probe, PLM thaw, remote LoadLibrary, bootstrap) on the host
  message-loop thread: hosts are then processed one after another and OOC WinEvents stall.
  Background: at platform start SEH waited about 5 s behind SearchHost and SMEH.
- Freeing the remote path buffer while the remote LoadLibrary thread has not finished.
- `Suspend` the package until FreeSelf completes.
- Hide/cloak surface for the sake of the “first frame”.
- Wait for HostShutdown in GUI FreeSelf path=1 ([GlassCompat-unload.md](../../GlassCompat/docs/GlassCompat-unload.md)).
- FrameworkUdk / Microsoft.UI.Xaml for these HWNDs — the UWP WUX stack.
- Initialize IXDE for Start/Search from a foreign thread / without a thread-ID filter (regression H49).
- Subclass CoreWindow for marshaling (only `WH_CALLWNDPROC` / PostMessage).
- `Sleep(500)` in Advise / “wait for the tree” — late customization after uncloaking; use a tall HWND + short CatchUp (50 ms).
- A bare `CreateThread`+`CloseHandle` in UICompat — the thread outlives `FreeLibrary` (the SEH 26100 dump). Use only `ModuleThread::Start`; in retry loops `InterruptibleSleepMs` + `ShouldAbortInstall()` instead of `Sleep`.
- Do not substitute EffectType Acrylic→Blur “for the sake of the first frame”.
- ClearValue-Recapture on UICompat Reload (shared TaskbarXaml) — TaskbarCompat only; UICompat = UpdateSettings/Reapply.
- Do not attach `UiThemeBrushRefresh` to a GS commit or ordinary XAML reload — force a theme brush refresh only with the host visual-style debounce.
- Do not initialize IXDE from a 1×1 `CoreWindow` sibling in ShellHost or from a zero-sized `ControlCenterWindow`.
- Do not use `keepExistingBg` on `MediaTransportControlsRegion`: shell overwrites can leave it stuck; Region must always reapply the brush.

## Related code

| Path | Role |
|------|------|
| `UICompat/xaml/NotificationCenterPanelRegistry.*` | NC apply/restore |
| `UICompat/xaml/NcMenuFlyoutPanelRegistry.*` | NC/QS/Start/Search MenuFlyout apply/restore |
| `UICompat/xaml/JumpListPanelRegistry.*` | Jump List chrome apply/restore |
| `UICompat/xaml/ShellSurfacePanelRegistry.*` | Start/Search apply/restore |
| `UICompat/xaml/ShellTooltipPanelRegistry.*` | Start/Search ToolTip apply/restore (VTS3 corners for SMEH) |
| `UICompat/xaml/SearchWebViewPanelRegistry.*` | Search WebView2 context menu CSS apply/restore |
| `UICompat/xaml/UiVisualTreeWatcher.*` | Grid/Border detection |
| `UICompat/xaml/XamlDiagInit.*` | Notify NC / ShellSurface / IXDE |
| `WndCompat/WinUiBridge/CoreWindowHost.*` | Attach without subclass |
| `GlassCompat/src/CoreWindowHostInject.cpp` | remote inject / PLM / ForceUnload |
| `GlassShared/.../RootBackdropPolicy` | host-process helpers / `kHardList` |
| `GlassShared/include/GlassMessages.h` | `WM_GLASS_COREWINDOW_*` |
