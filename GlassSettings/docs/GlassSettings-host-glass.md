# GlassSettings — GlassCore Host and Live Reload

The `GlassSettings.exe` host loads **GlassCore only**, in-process, for text previews (ink wizard), live reload in injected processes, and supporting native operations. **WndCompat is not used:** WinUI 3 does not create Win32 windows that require attach/subclass handling.

This is **not** platform injection into other processes. `GlassSettings.exe` is listed in [`ProcessBlockList`](../../GlassShared/src/ProcessBlockList.cpp); GlassCompat does not inject itself.

See also: [GlassSettings-WinUI.md](GlassSettings-WinUI.md), [GlassSettings-development.md](GlassSettings-development.md), [glasscore-text.md](../../GlassCore/docs/glasscore-text.md).

---

## Native runtime (`GlassSettings.Native.dll`)

| Export | Purpose |
|---|---|
| `GlassSettings_LoadGlassCoreDll` | `LoadLibrary(GlassCore.dll)` + `GlassCore_HostUiEnsureEngine` |
| `GlassSettings_EnsureGlassCoreRuntime` | Same as `LoadGlassCoreDll` (previous WndCompat behavior was removed) |
| `GlassSettings_ReapplyOpenRootBackdropsIfEngineLoaded` | Calls `GlassCore_ReapplyOpenRootBackdrops` if the engine is already loaded in this process |
| `GlassSettings_PostLiveRootBackdropReapplyAllIfEngineLoaded` | Live backdrop update for all `g_rootWindows` + platform `RootLiveBackdropAll` |
| `GlassSettings_PostLiveRootBackdropReapplyAppliedIfEngineLoaded` | Live backdrop update for `g_rootWindows` ∩ `DidGlassApplyRootBackdrop` (SetProp) |
| `GlassSettings_PostLiveRootColorizationToAppliedRootsIfEngineLoaded` | Live composition: `WM_DWMCOLORIZATIONCHANGED` with Active/Inactive scope in `lParam` |
| `GlassSettings_InvalidateThemedChromeOnTrackedRootsIfEngineLoaded` | Live DrawTheme alpha: reload registry and softly invalidate chrome |
| `GlassSettings_InvalidateTextGlowClientsOnTrackedRootsIfEngineLoaded` | Live InkGlow: `GlassCore_InvalidateTextGlowClientsOnTrackedRoots` (Moderate/Global, deferred through root subclass) |
| `GlassSettings_ReloadRenderTextInkFromRegistryIfEngineLoaded` | `GlassCore_ReloadRenderTextInkFromRegistry` — GlobalTextGlow / global ink settings |
| `GlassSettings_IsGlassRuntimeLoaded` | Returns `true` if GlassCore is loaded in this process |
| `GlassSettings_ShutdownGlassRuntime` | Drain → `GlassCore_HostExitShutdown` (IAT + `BufferedPaintUnInit`); **do not** call `FreeLibrary` in-process (OS unmaps at `Environment.Exit`) |
| `GlassSettings_PickExecutableFile` | Win32 `IFileOpenDialog`, without host-glass |

C# wrapper: [`NativeHostInterop.cs`](../../GlassSettings/Services/NativeHostInterop.cs).

### Lifecycle

1. **Startup:** [`MainWindow.xaml.cs`](../../GlassSettings/MainWindow.xaml.cs) calls `NativeHostInterop.EnsureGlassRuntime()` after the shell is ready. This loads GlassCore only.
2. **Shutdown:** hide-on-close → `PrepareForProcessExit` → `ShutdownGlassRuntime()` if the runtime is loaded, or natural close.

Native shutdown order: `AppWindow.Hide` + `PrepareForProcessExit` (GlassCore remains mapped) → drain + `WM_NULL` → `GlassCore_HostExitShutdown` (IAT + `BufferedPaintUnInit` + join animations) → `Environment.Exit` (the OS unmaps GlassCore).

When closing with unsaved changes (`MainWindow.RunAppCloseSequenceAsync`), run `CaptureRevertOnExitPlan()` on the **UI thread**, `RevertSnapshotOnly()` in the background, then `ApplyRevertOnExitNotifications(plan)` on the UI thread:

| Reverted area | Action |
|---|---|
| **DWM** (any partition) | `NotifyThemeChangedWithFallback` / `NotifyDwmColorizationChangedWithFallback` via `FindWindow(Dwm)`; if `hwnd == 0`, use `HWND_BROADCAST` ([`DwmLiveReloadKeys`](../../GlassSettings/Core/Platform/DwmLiveReloadKeys.cs)) |
| **BWM / Glass platform** (any partition) | Broadcast `HWND_BROADCAST` + `WM_DWMCOLORIZATIONCOLORCHANGED` (`NotifyDwmColorizationChangedBroadcast`) |
| **Root** (`\NoBackdrop`, etc.) | `NotifyRootNoBackdropChanged` → `PublishRootBackdropMode` (on mode change, `SignalReloadRender` in host) + `NotifyDwmColorizationChanged` to injected processes |

### Manifest and Common Controls v6

[`GlassSettings/app.manifest`](../../GlassSettings/app.manifest) declares the `Microsoft.Windows.Common-Controls` v6 dependency. Before `LoadLibrary(GlassCore)`, [`GlassHost.cpp`](../../GlassSettings/Native/GlassHost.cpp) calls `InitCommonControlsEx` for SPI system fonts and a stable Win32 file picker.

---

## WinUI host HWND

WinUI 3 creates technical HWNDs such as `DesktopChildSiteBridge`, but GlassSettings does **not** attach WndCompat/ExplorerCompat in its own process. Attach policy applies only to injected platform GUI processes.

---

## Live reload from the UI

GlassSettings does not call GlassCompat directly. Registry changes reach the platform through named objects ([`ReloadRenderService`](../../GlassSettings/Core/Platform/ReloadRenderService.cs)) and the in-process GlassCore host.

### Keep the channels separate

| Scenario | API | Flags / actions |
|---|---|---|
| Flyout / popup / taskbar (BWM `Menu`, `DropDown`, `ToolTip`, `Taskbar`) | [`FlyoutLiveReload`](../../GlassSettings/Core/Flyout/FlyoutLiveReload.cs) | `NotifyDwmColorizationChanged` + `GlassSettingsCommit` (GlassCore + TaskbarSwca + TaskbarXaml) |
| **Root `\NoBackdrop`** | [`RootBackdropLiveReload`](../../GlassSettings/Core/Platform/RootBackdropLiveReload.cs) | `NotifyRootNoBackdropChanged` + `ResetReapplyFingerprintIfEngineLoaded`; **`SignalReloadRender`** only from `PublishRootBackdropMode` on mode change |
| **Root windows** — CornerType, EffectType, gradient/border color | [`RootWindowsLiveReload`](../../GlassSettings/Core/Platform/RootWindowsLiveReload.cs) | `PostMessage` **`WM_DWMCOLORIZATIONCHANGED`** (`wParam=0`, **`lParam`** = Active/Inactive pivot) to **`g_rootWindows` ∩ `DidGlassApplyRootBackdrop`**; shared composition in `OnRootDwmColorizationChanged` + `RDW_FRAME`; flag `kReloadRenderFlagRootLiveColorizationApplied` |
| **Root windows** — gradient/border ColorPicker drag | [`RootWindowsPage`](../../GlassSettings/Pages/Glass/RootWindowsPage.xaml.cs) | `UseLivePreview` + `ColorLivePreview` → `LiveReloadScheduler.ScheduleRegistryWrite` (about 100 ms debounce, background thread) + `PostLiveRootColorization`; UI only calls `UpdatePickerDefaultStates()`; release commits with `MarkDirty` |
| **Root windows** — DrawTheme alpha | `LiveReloadScheduler.ScheduleDrawThemeAlphaLive` ([`LiveReloadScheduler.cs`](../../GlassSettings/Core/Platform/LiveReloadScheduler.cs)) | Debounced registry write + `InvalidateThemedChromeOnTrackedRoots` on background thread |
| **Root windows** — Active/Inactive live scope | [`ReloadRootLiveScope`](../../GlassShared/include/ReloadRenderFlags.h) mapping + [`WriteReloadRootLiveScope`](../../GlassShared/src/GlassPlatformTask.cpp) | GlassSettings writes `Infer`/`Active`/`Inactive` before `SignalReloadRender`; GlassCompat reads it in `PostLiveRootColorizationToAppliedRoots` |
| **Root windows** — “Ignore state” / “Follow window state” UI mode | [`RootWindowsPage`](../../GlassSettings/Pages/Glass/RootWindowsPage.xaml.cs) | In-memory, like Popup pivot scope: switch changes `_regSub` / pivot visibility only, without registry writes. `CornerType` always uses `Root\`, outside the pivot; engine falls through from `Root\Active|Inactive` to `Root\` ([`RootSwcaRegistryQuery`](../../GlassShared/src/RootSwcaRegistryQuery.cpp)) |
| **Root windows** — gate on | [`RootWindowsPage`](../../GlassSettings/Pages/Glass/RootWindowsPage.xaml.cs) | Expander/row enablement is UI-only; registry is written when the user changes a parameter |
| **Text** — GlobalTextGlow color/radius drag | [`TextGlowLiveReload`](../../GlassSettings/Core/Platform/TextGlowLiveReload.cs) + [`LiveReloadScheduler.BeginTextGlowLivePreview`](../../GlassSettings/Core/Platform/LiveReloadScheduler.cs) | 100 ms preview poll → `WriteAndReload` + `PostLiveRootComposition(compositionOnly, repaintOnly)` (`scope = Infer \| CompositionOnly \| RepaintOnly`, `0x30000`) + `RenderText`. Injected path: `ReloadRenderTextInkFromRegistry` → `PostLiveRootColorizationToAppliedRoots` → `OnRootDwmColorizationChanged`, without border/SWCA/`RDW_FRAME`; `SoftInvalidateTextGlowClientsForRoot` (Moderate/Global by spread; popups are not invalidated) |
| DWM hub (BlurOptimization, transparency, etc.) | `SettingsSession.WriteDwmDword(..., liveDwm: true, dwmNotifyImmediate: true)` | Immediate → `WM_DWMCOLORIZATIONCOLORCHANGED` |
| DWM Reflection / Material / Atlas | `WriteDwmString` / `DeleteDwmValue` for `CustomThemeReflection`, `CustomThemeMaterial`, `CustomThemeAtlas` | Immediate → `WM_THEMECHANGED` |
| Other DWM strings / deletes (color, gate) | `WriteDwmString` / `DeleteDwmValue(..., liveDwm: true)` | Immediate → `WM_DWMCOLORIZATIONCOLORCHANGED` |

#<a id="рассылка-термин-в-документации-glasssettings"></a>

## DWM notification routing

Routing uses [`DwmLiveReloadKeys`](../../GlassSettings/Core/Platform/DwmLiveReloadKeys.cs) and `SettingsSession.NotifyDwmLiveReload`. DWM notification uses **`SendNotifyMessage(FindWindow(Dwm), …)`**, matching OpenGlassGUI `MainFrame::NotifySettingsChange`. Call it from a background thread (`Task.Run` in `LiveReloadScheduler`), not with `SendMessage` on the WinUI UI thread.

| Message | Keys / scenarios |
|---|---|
| **`WM_DWMCOLORIZATIONCOLORCHANGED`** (`0x0320`) | Backdrop, color, transparency, blur; `Root\NoBackdrop=0` (SWCA mode) |
| **`WM_THEMECHANGED`** (`0x031A`) | `CustomThemeReflection`, `CustomThemeMaterial`, `CustomThemeAtlas` |

| API | Use |
|---|---|
| `ReloadRenderService.NotifyDwmColorizationChanged()` | Runtime update (SWCA backdrop, color, transparency) |
| `ReloadRenderService.NotifyThemeChanged()` | Runtime update (Reflection / Material / Atlas) |
| `LiveReloadScheduler.ScheduleDwmColorizationReload()` | 100 ms debounce (ColorPicker and other non-slider controls) |
| `LiveReloadScheduler.ScheduleRegistryWrite` / `ScheduleRootCompositionReload` | Debounced Root color/composition (gradient, border, EffectType), background thread |
| `LiveReloadScheduler.ScheduleFlyoutRegistryWrite` | Debounced Taskbar color preview (registry + `SignalReloadRender`) |
| `LiveReloadScheduler.NotifyDwmColorizationNow()` | Immediate (DWM sliders, gate, strings) |
| `SettingsSession.WriteDwmDwordLivePreview` | Registry write + immediate notify without `MarkDirty` (live sliders) |
| DWM live sliders (`LiveImmediate`) | [`SettingsSliderCommit`](../../GlassSettings/Services/SettingsSliderCommit.cs); see [GlassSettings-slider-commit.md](GlassSettings-slider-commit.md) |
| `LiveReloadScheduler.NotifyThemeChangedNow()` | Immediate (tiles, Reflection/Material gates, Atlas) |

**Rule:** a live DWM edit from the UI must set `liveDwm: true` on `SettingsSession.WriteDwm*` / `DeleteDwmValue`. Without `liveDwm`, only call `MarkDirty()`; notify on Save / `ApplyCommitScopeAsync`.

**Anti-pattern:** synchronous `SendMessage` on the WinUI UI thread can hang OpenGlass startup and Root-backdrop changes. `SendNotifyMessage` to the Dwm window from a background thread is allowed.

### AttachList → InjectionMode transition (injected process)

`SignalReloadRender(AttachList)` wakes GUI threads in all injected processes. Each process reads **its own** mode from `AttachList` (`ReloadAttachListFromRegistry`). If mode did not change, refresh caches only—do not strip or scan.

| Transition | Order |
|---|---|
| **Full → PopupOnly/Forbidden** (including exe removal → default PopupOnly) | `SetInjectionMode` (turn off Full-scoped IAT), then `GlassCore_ReapplyOpenRootBackdrops` (same OFF sweep as NoBackdrop); gate is Full && NoBackdrop (`IsRootGlassVisualsAllowed` / `WinEventHook_GetMode`) |
| **non-Full → Full** (adding an exe always sets Full=2) | `SetInjectionMode(Full)`, then initial-style `RunProcessWindowScan` + `ApplyBackdropPolicyToTrackedRoots` |

Do not store an InjectionMode flag in the GlassShared static library (each DLL has its own copy). Runtime Forbidden uses a soft strip without unload, path=3. `OnRootDetach` does not require Full.

Do **not** use `liveFlyout: true` for `Root\NoBackdrop`; that is the flyout channel. Use `RootBackdropLiveReload`.

A BWM registry write without a live flag (`SettingsSession.WriteBwmDword`) only calls `MarkDirty()`; call live reload separately when preview is required.

### GlobalTextGlow live reload

1. **UI (100 ms poll):** `WriteForLivePreview` → host `ReloadRenderTextInkFromRegistry` → `PostLiveRootComposition(compositionOnly: true, repaintOnly: true)` → `SignalReloadRender(RenderText)`.
2. **Injected GUI thread:** `ReloadRenderTextInkFromRegistry` → `PostLiveRootColorizationToAppliedRoots(scope)` → `WM_DWMCOLORIZATIONCHANGED` for **`g_rootWindows` ∩ `DidGlassApplyRootBackdrop`**.
3. **Root subclass:** for `kGlassLiveRootScopeRepaintOnly` (`0x20000`), `OnRootDwmColorizationChanged` does not call `ApplyRootLiveComposition` or `RedrawWindow(RDW_FRAME)`; it calls `SoftInvalidateTextGlowClientsForRoot` (glow on: all visible non-Minimal clients; glow off: force Moderate+Global sweep).

### TextGlow spread

| Mode | Registry registration | Glow (#126 / IAT paint session) | Invalidation on reload |
|---|---|---|---|
| **0 Minimal** | Popup/menu/ImmersiveMenu, Tooltip, DropDown/ViewControl/ListviewPopup shell, ComboLBox; `SysListView32` under `ListviewPopup` or `DropDown` gaRoot; `ToolbarWindow32` under `ViewControlClass` | Only HWNDs registered (`IsTextGlowClientRegistered`; lookup via `PaintDispatcher::GetPaintSessionHostHwnd`) | Minimal is skipped; glow off forces Moderate+Global sweep |
| **1 Moderate** | Adds menubar owner; `SysHeader32` (not under DropDown); `ReBarWindow32` (band labels through uxtheme `DrawTextExW`, Full); `ToolbarWindow32` on ReBar / standalone (Full); StatusBar | Registered HWNDs only | Visible non-Minimal clients + menubar NC on registration |
| **2 Global** | Adds Static, Button, TreeView, root ListView/ListBox, DirectUI, etc. | Registered HWNDs only | Visible non-Minimal clients |

**Policy:** spread filters **which clients are registered** (`category <= spreadMode`); rendering applies glow **only** to registered HWNDs. Menubar has no separate TextGlow persona (`MenuBarOwner` is only an NC invalidation role). When spread decreases, `ReloadRenderTextInkFromRegistry` calls `SoftInvalidateRegisteredClientsDroppedBySpreadDecrease(prev, new)` **before** purge (removing glow from standalone Toolbar, etc.), then purges, rebinds, and calls `InvalidateTextGlowClientsOnTrackedRoots`.

Border/gradient live updates continue to use `CompositionOnly` (`0x10000`) with border/SWCA and `RDW_FRAME`.

### Root border default: UI vs runtime

| Layer | Source |
|---|---|
| **UI** (“Default” button / picker) | [`FlyoutThemeRegistry`](../../GlassSettings/Core/Flyout/FlyoutThemeRegistry.cs) → [`PartRegistryQuery::ReadUiBorderArgb`](../../GlassShared/src/PartRegistryQuery.cpp) → [`BorderDisplayHelper::QueryForRootSubKey`](../../GlassShared/src/BorderDisplayHelper.cpp): if a `Root\Active|Inactive` key is absent, use `EnableThemeColorization` / DWM probe (`DWMWA_COLOR_DEFAULT` on a probe window) |
| **Runtime** (window) | [`QueryRootBorderContext`](../../GlassCore/src/Subsystems/Settings.cpp) → [`ApplyBorderEffect`](../../GlassCore/src/Subsystems/Settings.cpp): explicit override from `Root\Active|Inactive` (no Active→Inactive color fallback); otherwise `DWMWA_BORDER_COLOR = DWMWA_COLOR_DEFAULT`. On Windows 11+ focus changes, [`ApplyRootBorderOnNcActivateChange`](../../GlassCore/src/Subsystems/RootEvents.cpp) runs from `FinalizeRootActivationVisualUpdate` (log: **`[Root] NC border`**). |

### `EffectType` vs `RootBackdropMode`

| Axis | UI / registry location | Meaning |
|---|---|---|
| **EffectType** (0–8) | `Root\Active|Inactive\EffectType` | *What* glass appearance to use (1=default, 6=Acrylic, 7=Mica, …) |
| **RootBackdropMode** (0–2) | Host memory/snapshot only | *How* it is applied: 0=off, **1=DWM** (OpenGlass pipeline), **2=SWCA** (`SetWindowCompositionAttribute`) |

**Explorer behavior on Windows 11:**

| EffectType | Backdrop | Focus animation | CAPTION_COLOR when mode=2 |
|---|---|---|---|
| **1–3** | SWCA (`SetWindowCompositionAttribute`) | No | Block original, then full `ApplyRootSwcaBackdrop` (log `SWCA block CAPTION_COLOR reason=swca_et`) |
| **4–5** | SWCA Acrylic | Yes; custom `GradientColor` interpolation (100/200/300/400 ms; see `win11-swca-acrylic-titlebar.md` and `win10-swca-backdrop.md`). Enabled by `Root\StateTintAnimation=1` (off by default); respects `SPI_GETCLIENTAREAANIMATION`. Same on Windows 10 for ET 2, 3, and 4. | Block original, then full `ApplyRootSwcaBackdrop` |
| **6–8** | DWM (blur + SBT / system transition) | Yes (DWM) | Original + `ApplyRootSwcaCaptionColorTransition` (unchanged) |

For active/inactive Root borders: `WM_NCACTIVATE` → `FinalizeRootActivationVisualUpdate` → `ApplyRootBorderOnNcActivateChange`. Non-Explorer **ET 1–5 SWCA** runs full `ApplyRootSwcaBackdrop` (`reason=NCACTIVATE`); otherwise only `ApplyBorderEffect` (log **`[Root] NC border`**).

**OS-specific control availability (no explanatory UI text):**

| OS | Disabled controls |
|---|---|
| Windows 11 | `EffectType` item 3, “Blur (SWCA)”, has `IsEnabled=false`; indices do not shift and existing registry values still apply |
| Windows 10 | Corners: `RootWindowsPage` disables the entire “Corner type” spoiler and toggle; `PopupHubPage` disables only the “Shape” combo (shadow toggle remains enabled); `TaskbarFlyoutPage` disables the entire “Corner type” spoiler. Rows remain visible and combos are always created. `TaskbarAdjacentWindowsPage` has no separate lock. |

Row locking uses `SettingsFlatGateRow.IsGateLocked` (disables `GateSwitch.IsEnabled` and header controls); corner combos also receive `IsEnabled=false`.

**RootBackdropMode:** Explorer IAT [`ExplorerFrameHooks`](../../GlassCore/src/Hooks/ExplorerFrameHooks.cpp) logs ENTER with `RootBackdropMode`. **DWM** (`==1`) uses paths 1+2 (path 2 skips ET=1, Mica, Acrylic). **SWCA** (`==2`) blocks `SYSTEMBACKDROP_TYPE`; see the table above for CAPTION_COLOR. Live border uses `lParam |= kGlassLiveRootScopeCompositionOnly` → `ApplyRootLiveCompositionForHwnd`.

**LogViewer verification expectations:**

| Scenario | Expected |
|---|---|
| Notepad, border only for Active | Alt+Tab → `[Root] NC border active=0` + `useDefault=1`; active window → colored border |
| Explorer ET 1–5, mode=2 | No `SWCA orig CAPTION_COLOR`; `SWCA block CAPTION_COLOR reason=swca_et`; SWCA remains applied |
| Explorer ET 6–8, mode=2 | `SWCA orig CAPTION_COLOR` + `SWCA CAPTION_COLOR light`; animation remains |
| Explorer, mode=1 (OG on) | `path1/path2` or `path2 skip`; no SWCA block for CAPTION_COLOR |

---

## Platform and OpenGlass monitoring (V10)

GlassCompat's host observer (`PlatformPresenceMonitor`, started from [`EntryRundll.cpp`](../../GlassCompat/src/EntryRundll.cpp) with `/start`) writes a snapshot to shared memory. GlassSettings does **not** use this mapping as the source for UI buttons: the DWM process cannot see Glass dual-architecture fields. The `PlatformPresence.Watcher` STA thread collects the UI snapshot through direct queries (mutex, scheduler, SCM). `GlassPlatform.PresenceChanged` and `NotifyLifecycleChanged` only wake this thread.

### Named objects

| Object | Purpose |
|---|---|
| `Local\GlassPlatform.PresenceState` | File mapping with snapshot ([`PlatformPresenceState.h`](../../GlassShared/include/PlatformPresenceState.h)) |
| `GlassPlatform.PresenceChanged` | Auto-reset event signaled after snapshot write |

C# [`PlatformPresenceService`](../../GlassSettings/Services/PlatformPresenceService.cs) watches every 500 ms while GlassSettings is open. Overview and System read `CurrentSnapshot`. Do not traverse the task tree on the UI thread. A cold cache returns the last known OpenGlass state so the OG button does not flash gray while Glass starts.

### Three OpenGlass state levels

| Level | Signal | Meaning |
|---|---|---|
| **Orchestration** | “OpenGlass Host” task **or** `OpenGlassHost` service is RUNNING | The OG launcher is running → UI shows Running and Stop |
| **Service-path hint** | `OpenGlassHost.exe` process | OG uses the service path, not only schtasks |
| **Pipeline** | `FindWindowW(L"Dwm")` | OG is **already in DWM**; backdrop reload through DWM works |

`dwm.exe` receives **`OpenGlass.dll`**, not `OpenGlassHost.exe`. The Dwm-class window is pipeline ground truth; the module in dwm is a fallback while Starting.

### Host-managed `RootBackdropMode`

The registry stores only `Root\NoBackdrop` (1 = glass off). The host derives DWM/SWCA mode (`RootBackdropMode` in host memory/snapshot; 0=off, 1=DWM, 2=SWCA):

```text
NoBackdrop = 1      → 0 (backdrop effects disabled)
otherwise, OG pipeline active → 1 (DWM)
otherwise           → 2 (SWCA)
```

The host publishes this mode in the mapping for GlassSettings UI. In an injected process, `ReadRootBackdropMode()` ([`RootPolicyQuery.cpp`](../../GlassShared/src/RootPolicyQuery.cpp)) returns a cache on the hot path. Initial read and `RefreshRootBackdropPolicyCache` / `SetRootBackdropMode` use NoBackdrop → snapshot → OG fallback. A `NoBackdrop` change reaches paint through refresh (`RootEvents`, `ModuleHandler`), not by reading the registry on every DC. A mode change triggers `SignalReloadRender`.

Phase 2 uses SCM push (`NotifyServiceStatusChange` for `OpenGlassHost`) via [`PlatformPresenceComPush.cpp`](../../GlassShared/src/PlatformPresenceComPush.cpp).

### OpenGlass installation (service first)

[`OpenGlassInstallService`](../../GlassSettings/Core/Platform/OpenGlassInstallService.cs):

1. If **`OpenGlassHost.exe` exists**, install the **`OpenGlassHost` service** (elevated), not a task.
2. If the EXE is absent but **`OpenGlass.dll` exists**, use the legacy `rundll32 OpenGlass.dll /install` task-scheduler path.

UI Start/Stop uses SCM when backend is **service**, and schtasks / existing native launch when backend is **task** ([`PlatformSchedulerRow`](../../GlassSettings/Controls/PlatformSchedulerRow.cs)). Native exports: `GlassSettings_InstallOpenGlassService`, `GlassSettings_QueryOpenGlassServiceState` ([`PlatformPresenceNative.cpp`](../../GlassSettings/Native/PlatformPresenceNative.cpp)).

### Startup modes (Automatic / Manual / Disabled)

Mode is independent of whether the service/task is currently running. The same model applies to the service and legacy tasks:

| Mode | `OpenGlassHost` service | Legacy `OpenGlass Host` / `OpenGlass Legacy Host` tasks |
|---|---|---|
| Automatic | `SERVICE_AUTO_START` | Task and triggers enabled |
| Manual | `SERVICE_DEMAND_START` | Task enabled; every trigger disabled (`ITrigger::Enabled = false`) |
| Disabled | `SERVICE_DISABLED` | `ITaskSettings::Enabled = false`; neither triggers nor `Run` work |

- Native state/API: `OpenGlassHostState::StartMode`, `QueryOrchestrationMode()` / `SetOrchestrationMode()` (service-first, 1500 ms cache TTL), `QueryLegacyTaskMode()` / `SetLegacyTaskMode()` (both task names); shared `GlassShared::QueryTaskStartMode()` / `SetTaskStartMode()` ([`TaskSchedulerCom.cpp`](../../GlassShared/src/TaskSchedulerCom.cpp)).
- GlassSettings.Native exports: `GlassSettings_QueryOpenGlassOrchestrationMode`, `GlassSettings_SetOpenGlassOrchestrationMode`, `GlassSettings_QueryGlassAutorunModeForArch`, `GlassSettings_SetGlassAutorunModeForArch`.
- Disabled mode never starts the service/task: `TryStartup`, `GlassSettings_StartOpenGlassService`, `GlassSettings_TryStartOpenGlassHostNoWait`, and `StartPlatform` return `false`. Change mode only through an explicit action (Automatic/Manual menu or installer).
- The DWM watchdog quarantines the service and legacy task by switching them to Manual; it does not override an explicit Disabled mode. If COM fails for the legacy task, the existing `schtasks /Change /DISABLE` fallback remains.

---

## Settings Glass hub — “Full glass”

Page: [`GlassSettingsHubPage.xaml.cs`](../../GlassSettings/Pages/Glass/GlassSettingsHubPage.xaml.cs).

The “Full glass” `ToggleButton` (`RootFullGlassRow`) is in `HeaderActions` for the Root windows row. Registry value `Root\NoBackdrop` is inverted:

| Button | `NoBackdrop` | Meaning |
|---|---:|---|
| **ON** (default) | `0` | Backdrop is allowed |
| **OFF** | `1` | Backdrop policy is suppressed |

The UI does **not** choose DWM vs SWCA; the host selects the pipeline.

The Root Windows page has a “Allow backdrop” spoiler ([`RootWindowsPage`](../../GlassSettings/Pages/Glass/RootWindowsPage.xaml)) with the same toggle in `HeaderActions`. The second row is a flat “Window state transition animation” control (`SettingsFlatGateRow` + `ComboBox`, 100/200/300/400 ms, off by default); it writes `Root\StateTintAnimation` and `Root\StateTintAnimationDuration` (default 200 ms; see [`docs/registry.md`](../../docs/registry.md)). Hub `CanNavigate`: ON allows Root Windows navigation; OFF blocks it (`NoBackdrop=1`).

Loading pattern: `_loading` + `Loaded` synchronizes from registry without live reload. User change calls `WriteBwmDword` + `RootBackdropLiveReload.NotifyNoBackdropChange` (`NotifyRootNoBackdropChanged` → `ResetReapplyFingerprint` → `NotifyDwmColorizationChanged`). `SignalReloadRender` is sent only from `PublishRootBackdropMode` when mode changes. Do **not** call local `ReapplyOpenRootBackdropsIfEngineLoaded` in GlassSettings; a global OFF sweep would affect the host UI preview.

### LogViewer and tool-host isolation

`ProcessBlockList::IsCurrentProcessLogViewerHost()` forces `NoBackdrop=0` and SWCA `RootBackdropMode` in LogViewer; `GlassCore_ReapplyOpenRootBackdrops` is a no-op there. Starting/stopping the platform does not affect local modules. For GlassSettings tool-host, `IsCurrentProcessGlassToolHost()` prevents global NoBackdrop OFF from disabling in-process GlassCore preview APIs.

**Anti-pattern:** a platform sweep, `NotifyExplorerCompat`, `RescanAllMissingGlassHosts`, or `GlassCore_ReapplyOpenRootBackdrops` without a tool-host check can remove glass from the Settings/LogViewer host preview during global OFF. LogViewer applies `ApplyWindowBackdrop` to its main window in `WM_CREATE`.

The `BackDropType` ComboBox and `RootBackdropOpenGlassCoordinator` are removed; DWM/SWCA policy is host-managed. Legacy `Root\BackDropType` migrates once at host startup ([`RootRegistryMigration`](../../GlassShared/src/RootRegistryMigration.cpp)): value `0` becomes `NoBackdrop=1`, then the legacy key is deleted.

### NONE parity (`BackDropType=0` / `NoBackdrop=1`)

See [RootBackdropDisableSequence.md](RootBackdropDisableSequence.md) for the live-OFF sequence, regression checklist, and Explorer Zone 3.

Live “Full glass” OFF does **not** call `Root_DetachAll` (platform shutdown only). HWNDs remain in the in-memory registry; soft NONE keeps subclass and IAT while backdrop/paint/hooks cache are updated.

Briefly, **OFF** calls `GlassCore_ReapplyOpenRootBackdrops` → cache refresh, `ScanBackdropScopedModules(false)`, `ShutdownComctlScrollBarIat`, and `ApplyBackdropPolicyToTrackedRoots` (per-root, per-control, and Explorer host-bar restore). **ON** runs the reverse sweep + `ApplyRootGlassVisualsOnBackdropEnabled`.

ComboLBox and Tray are outside Root NONE. Paint gating uses `GlassIsBackdropAllowedForHwnd` ([`PaintDispatcher`](../../GlassCore/src/Subsystems/PaintDispatcher.cpp), [`ScrollBarThemeHooks`](../../GlassCore/src/Hooks/ScrollBarThemeHooks.cpp)).

---

<a id="политика-root-openglass"></a>

## Root ↔ OpenGlass policy

Automatic DWM/SWCA switching based on OpenGlass state is **no longer in GlassSettings**; it is handled by `PlatformPresenceMonitor` + `RootPolicyQuery`.

GlassSettings observes the `PlatformPresenceService.Changed` snapshot for UI status, border coordinator, and Home/System.

| Event | UI action |
|---|---|
| Pipeline Active | `RootBackdropMode=1` in mapping; GlassCore reapplies through reload |
| Pipeline Idle, `NoBackdrop=0` | mode=2 (SWCA) |
| `NoBackdrop=1` | mode=0; hide Root pivot on hub |

When the user writes `NoBackdrop`, call `RootBackdropLiveReload.NotifyNoBackdropChange` and, if needed, `SettingsSession.SyncRootBackdropBaseline()`.

## Border policy ↔ OpenGlass

Coordinator: [`OpenGlassBorderPolicyCoordinator`](../../GlassSettings/Core/Platform/OpenGlassBorderPolicyCoordinator.cs).

**Pipeline detection:** snapshot `openGlassPipelineActive` / `FindWindow(Dwm)` via [`PlatformPresenceService`](../../GlassSettings/Services/PlatformPresenceService.cs). Orchestration Running/Ready comes from the task or service. Native helper: `Shared::OpenGlassDwmPolicy::IsOpenGlassNotificationWindowPresent()`.

The OpenGlass info card appears only on **Windows 11+** (build ≥ 22000); Windows 10 does not show the “Border color changes are limited” card. The banner informs the user but does **not** disable the color picker or other border controls.

| State | UI (Windows 11+, OG RUNNING) | Runtime |
|---|---|---|
| OpenGlass RUNNING | Info card on Root/Popup/Taskbar; only the Taskbar page disables the DWM/XAML switch; color picker remains available | Registry border values apply without an OG gate; OG may visually dominate Glass |
| OpenGlass STOPPED | Hide card; re-enable DWM/XAML switch | Normal DWM border on Windows 11; do not revert `BorderDrawMode` |

Strings: `Notice_OpenGlassBorderTitle`, `Notice_OpenGlassBorderBody`; Taskbar adds `Notice_OpenGlassBorderTraySuffix` (two paragraphs). Compose with `OpenGlassBorderPolicyCoordinator.FormatBorderLimitNoticeMessage`.

Call sites: `MainWindow` startup (`ApplyStartupPolicy`), [`SystemPlatformRunActions`](../../GlassSettings/Core/Platform/SystemPlatformRunActions.cs) for OG start/stop, and Root/Popup/Taskbar page subscriptions to `Changed`. See [TaskbarBorders.md](../../TaskbarCompat/docs/TaskbarBorders.md).

---

## Executable picker

[`ExecutableFilePickerDialogService.cs`](../../GlassSettings/Services/ExecutableFilePickerDialogService.cs) opens the hosted WinUI [`ExecutableFilePickerPanel`](../../GlassSettings/Controls/Processes/ExecutableFilePickerPanel.xaml). Native `IFileOpenDialog` is no longer used.

---

## Update checks (OpenGlass / platform)

Coordinator: [`ProductUpdateCoordinator`](../../GlassSettings/Services/ProductUpdateCoordinator.cs). Entry point: `MainWindow.RunDeferredStartupTasks`, after `SettingsSession.Capture()` → `RunStartupAsync()`.

### Registry (`HKCU\Software\StanislavKa\GlassPlatform\GlassSettings`)

| Value | Purpose |
|---|---|
| `UpdateCheckInterval` | Network check interval mode (daily / weekly / monthly / never) |
| `UpdateCheckState` | Consolidated `REG_BINARY` struct: found-version flags (Glass bundle, platform64/32, settings64/32, OpenGlass, SecureUxTheme) + last successful check FILETIME stamps per product group |
| `OpenGlassUpdatePendingVersion` | Version of the discovered release |
| `OpenGlassUpdatePendingUrl` | Download URL |
| `OpenGlassUpdateNoticeDismissedVersion` | Pending version whose notice the user dismissed; suppress notice while it still matches pending |

Legacy `OpenGlassUpdateCachedTag` / `CachedUrl` / `DismissedTag` values are not read (no migrations) and are deleted when the pending offer is next written or cleared.

### Startup flow

1. **Reconcile:** compare installed OpenGlass version with `PendingVersion`; clear pending when `installed >= pending`.
2. **Network:** when the interval expires, the check runs inside `GlassSettings.Native` (`GlassSettings_RunUpdateCheck`): it queries the GitHub releases API for the channel matching the installed DLL variant, stamps `UpdateCheckState` on success only, and writes the pending version/URL plus the OpenGlass flag bit. OpenGlass is an independent package checked on schedule by the main host only (host bitness == OS bitness).
3. **UI:** raise `PendingUpdatesChanged`; show notices on Overview/System; cards read pending state through `TryReadPendingRelease()`.

Updates for the Glass bundle and individual Glass products are checked by `GlassSettings.Native` against the published `version.json` catalog; the button launches the cached Setup. See [`docs/registry.md`](../../docs/registry.md) for the full update-check registry layout.

See [GlassSettings-notices.md](GlassSettings-notices.md) for update notices and cards.

### Theme and backdrop without unnecessary polling

| Source | Action |
|---|---|
| Theme/accent/material-policy change | [`DesktopEnvironmentWatcher`](../../GlassSettings/Services/DesktopEnvironmentWatcher.cs) synchronizes theme/chrome and `WindowBackdropService.ReapplyMaterial`; wallpaper changes update wallpaper caches only |
| GlassSettings registry write (`AppTheme`, `WindowBackdrop`, …) | [`GlassSettingsPreferencesWatcher`](../../GlassSettings/Services/GlassSettingsPreferencesWatcher.cs) → one combined `AppPreferencesCoordinator` dispatcher pass; other keys are ignored |
| Title bar / pane chrome / backdrop | Cache last applied state; do not reassign `Window.SystemBackdrop` when the mode changes |
| `PlatformSchedulerRow` / Home / System | Subscribe to `PlatformPresenceService.Changed`; no background polling in steady state |

---

## Build and debug

- Build MSBuild x64 Debug from the solution root → `Build\x64\Debug\GlassSettings.exe`, `GlassSettings.Native.dll`.
- Native debug logging: `GLASS_ENABLE_LOGGING` in [`GlassSettings.Native.vcxproj`](../../GlassSettings/Native/GlassSettings.Native.vcxproj).
- Do not start/stop the Glass platform from an assistant; see [contributing/build.md](../../contributing/build.md).
