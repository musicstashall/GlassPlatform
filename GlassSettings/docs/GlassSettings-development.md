# GlassSettings — Development (WinUI 3)

Glass settings window built with WinUI 3 + .NET 9 (unpackaged x64).

See also: [GlassSettings-WinUI.md](GlassSettings-WinUI.md), [GlassSettings-host-glass.md](GlassSettings-host-glass.md) (**host-glass, live reload, hub ComboBox**), [GlassSettings-slider-commit.md](GlassSettings-slider-commit.md) (**sliders — 250 ms deferred commit**), [GlassSettings-adaptive-layout.md](GlassSettings-adaptive-layout.md) (**adaptive layout — moving sliders and cards**), [GlassSettings-localization.md](GlassSettings-localization.md) (**UI strings must come from resw**), [GlassSettings-detail-cards.md](GlassSettings-detail-cards.md) (card types, gate, hover), [GlassSettings-tooltips.md](GlassSettings-tooltips.md) (**Acrylic ToolTip**), [GlassSettings-customization-tracking.md](GlassSettings-customization-tracking.md) (registry change tracking), [TextVisualTuningWizard.md](TextVisualTuningWizard.md) (**ink wizard — ArN cache, labels, STA preview**).

---

## Modules and code

| Area | Path |
|---|---|
| UI, pages, controls | `GlassSettings/` |
| Native | `GlassSettings/Native/` |
| Artifact | `Build\x64\Debug\GlassSettings.exe` |

Build: MSBuild x64 Debug from the solution root — [contributing/build.md](../../contributing/build.md).

---

## Navigation: breadcrumb and Back

There are three independent mechanisms; **do not mix** their behavior.

| Mechanism | Location | Purpose |
|---|---|---|
| `_trail` / `BreadcrumbBar` | [`SettingsNavigationService`](../../GlassSettings/Navigation/SettingsNavigationService.cs) | **Logical** path in the address/breadcrumb bar. After `NavigateHomeDrill`, the hub may be in the trail but not in the Frame history (Overview step was skipped). |
| `_globalBackStack` | Same service + `RememberForBack` | **TitleBar Back only:** one pop returns to the actual previous step (sidebar tag + trail snapshot). |
| `Frame.BackStack` | `NavFrame` | Only the `Push` / `TryPop` chain within a section. |

**Breadcrumb click** — [`MainWindow.TrailBreadcrumb_OnItemClicked`](../../GlassSettings/MainWindow.xaml.cs) → `NavigateToIndex(index)`: truncate `_trail`, `ClearBackStack()`, then navigate directly with `_frame.Navigate` to `_trail[index]`. Do **not** modify the global Back stack.

**Sidebar item click** — `NavigationView.ItemInvoked` (not `SelectionChanged`): always call `NavigateTo(tag, force: true)` to go to the section root, even if that item is already selected and a child page is open.

**Anti-pattern:** `Frame.GoBack()` from a breadcrumb. After drilling from Overview, `BackStack` contains `HomePage` while the trail contains the hub; clicking the hub would navigate to Overview instead. **Using `SelectionChanged` for the sidebar** also fails because clicking the active section again does not fire it.

Key APIs: `NavigateToRoot`, `Push`, `NavigateHomeDrill`, `TryGoBackGlobal` / `RestoreSnapshot`, `NavigateToIndex`.

---

## Host-glass and live reload

Details: **[GlassSettings-host-glass.md](GlassSettings-host-glass.md)**.

Summary:

- **Native:** `EnsureGlassRuntime()` at `MainWindow` startup; shut down before exit.
- **Root `\NoBackdrop`:** `RootBackdropLiveReload.NotifyNoBackdropChange(noBackdrop)`; DWM notification only when enabling and SWCA is active (OG pipeline off), not `liveFlyout`.
- **OpenGlass ↔ Root policy:** [GlassSettings-host-glass.md](GlassSettings-host-glass.md#политика-root--openglass); **multiple notices:** [GlassSettings-notices.md](GlassSettings-notices.md#слоты-notice-settingspagenoticestack).
- **Flyout / taskbar:** `FlyoutLiveReload.*` or `WriteBwmDword(..., liveFlyout: true)`.
- **Hub ComboBox:** `_loading` flag + deferred `Loaded` (`DispatcherQueue.TryEnqueue`); reference: [`GlassSettingsHubPage`](../../GlassSettings/Pages/Glass/GlassSettingsHubPage.xaml.cs).

---

## Product version and automatic FileVersion increment

The **product version** is set **only** in [`Directory.Build.props`](../../Directory.Build.props), through `GlassProductVersion` (Major.Minor.Patch[.0]). It is **shared** by every binary in a build (`ProductVersion` / `AssemblyVersion` / `InformationalVersion`).

The **file version** (`FileVersion`, fourth field) increments automatically on each build of a **specific** project:

- Counter: `BuildNumber.txt` in the project directory (committed to the repository), shared across Debug/Release and x64/x86 **for that project**.
- `FileVersion` = `<first 3 fields of GlassProductVersion>.<BUILD>` (for example, `2.0.0.47`).
- BUILD may differ between modules; only modules included in the current build are rebuilt.

Mechanism:

- **C++ DLL/EXE:** [`Directory.Build.targets`](../../Directory.Build.targets) generates `$(IntDir)GlassBuildVersion.h` and includes [`Shared/GlassModuleVersion.rc`](../../Shared/GlassModuleVersion.rc).
- **C#** (`GlassSettings`): the same targets generate `GlassBuildVersion.g.cs` with `[assembly: AssemblyFileVersion(...)]`; `GenerateAssemblyFileVersionAttribute=false`.
- The Overview “Components” card reads **file version** and **product version** through [`PlatformModuleVersions`](../../GlassSettings/Services/PlatformModuleVersions.cs).

For a release, edit `GlassProductVersion` manually and rebuild the required modules. Relinking a loaded DLL while the platform is running may produce LNK1168; only the user should stop the platform.

**Update-check interval** is shared by Glass and OpenGlass and stored in `GlassSettingsRegistry.UpdateCheckInterval` (Daily/Weekly/Monthly/Never); the control is on the System page. [`OpenGlassReleaseUpdateService`](../../GlassSettings/Services/OpenGlassReleaseUpdateService.cs) uses it as cache TTL (`Never` means no automatic request).

**Scheduler tasks** ([`PlatformSchedulerRow.cs`](../../GlassSettings/Controls/PlatformSchedulerRow.cs)): the right-side toggle creates/deletes the task; the management button is always visible (disabled when no task exists). Starting Glass from Overview or System does not block the UI on schtasks, mutex, or baseline work: the confirmation dialog stays on the dispatcher, everything else runs in the background. During start/stop, the label and tone come from the `PlatformPresenceService` snapshot, not direct scheduler polling. The split-button progress ring is centered on the main section, excluding the chevron (`SplitFlyoutPartWidth`).

**Start modes (Automatic / Manual / Disabled)** use one model for the `OpenGlassHost` service, legacy OpenGlass tasks, and platform tasks. Mode is separate from “running”: `PlatformStartMode` (`GlassSettings/Core/Platform/PlatformStartMode.cs`), native `GlassPlatformTask::AutorunMode` and `OpenGlassHostState::StartMode`, 1500 ms cache TTL, invalidated through `InvalidateOGCache()` / `InvalidateGlassAutorunTaskCache()`.

| Mode | Service | Task | Stopped | Running |
|---|---|---|---|---|
| Automatic | `SERVICE_AUTO_START` | Task and triggers enabled | “Ready”, Start | “Running”, Stop |
| Manual | `SERVICE_DEMAND_START` | Task enabled, all triggers disabled | “Manual”, Start | “Running”, Stop |
| Disabled | `SERVICE_DISABLED` | `ITaskSettings::Enabled = false` | “Disabled”, blocked | “Running”, Stop |

- The split-button menu has exactly two destinations: Automatic → “Manual | Disable”; Manual → “Automatic | Disable”; Disabled → “Automatic | Manual”. There is no “Delete” item; deletion is only through the installation toggle (`ApplyInstallToggleAsync(false)` → `DeleteTask()`).
- “Disable” first stops the service/task (`StopForDisableAsync`), then disables it. Choosing “Automatic” for OpenGlass is explicit user consent and removes the watchdog quarantine (`NotifyUserEnabledAutostart`).
- The primary button is blocked only when startup is impossible (`SetPrimaryActionBlocked` intercepts pointer input and ignores `Click`); stopping a running service/task is allowed in any mode, including Disabled. “No task” uses `Status_NoTask` and disables the button and menu.
- Starting never enables a disabled service/task as a side effect: `StartPlatform` / `TryStartup` / `GlassSettings_StartOpenGlassService` return `false` in Disabled mode. Explicit enablement is only through the installer (`StartPlatform(arch, enableIfDisabled)`) and the Automatic/Manual menu. Overview toggles, the System button, and the desktop menu are disabled in Disabled mode (stopping a running item remains allowed).
- When recreating a task, preserve its mode (`TrySyncAutorunTaskActionPath`): `schtasks /Create /F` creates a task with its trigger enabled, so read the mode before creation and restore it afterward.
- The Overview OpenGlass toggle preserves user intent during start/stop (`_openGlassIntent`); otherwise an intermediate presence snapshot could flip it back.

---

## UI

### Card types (read before changing detail/hub pages)

**[GlassSettings-detail-cards.md](GlassSettings-detail-cards.md)** defines the canonical types:

1. `SettingsSystemGateExpander` — gate-enabled disclosure (system Expander + custom chevron)
2. `SettingsDividerExpander` — transparent disclosure without a gate (Advanced section)
3. `SettingsNavigateRow` — navigation row (chevron → another page)
4. `SettingsOptionRow` / `DwmOpacityGroupRow` — flat row without expansion

Colorization is the reference for all types. Informational blocks use **`SettingsInfoBlock`** ([GlassSettings-detail-cards.md](GlassSettings-detail-cards.md#информационный-блок-settingsinfoblock)).

### `GlassSettingsLabeledToggleSwitch`

- `StateText` (MinWidth 40) + compact **44×44** `ToggleSwitch` (`GlassSettingsCompactToggleSwitchStyle`).
- `Spacing` 6 between text and switch.
- In the hub, use `SettingsNavigateRow.TrailingContent`; in disclosures and opacity rows, use `Trailing` / `GateSwitch`.

### Shell: backdrop, scrolling, tooltips

- **Window background:** system Mica/Acrylic controllers on Windows 11; solid/SWCA for System/Acrylic/Blur on Windows 10. Shell remains transparent for material modes. See [GlassSettings-window-backdrop.md](GlassSettings-window-backdrop.md).
- **Scrolling:** [`SettingsPageShell`](../../GlassSettings/Controls/SettingsPageShell.xaml) uses a composition opacity mask ([`SettingsScrollEdgeFade.cs`](../../GlassSettings/Core/Layout/SettingsScrollEdgeFade.cs)); mask on the viewport; fade zone about 28 px; top content gap `SettingsPageShellContentMargin` (32 px, included in scroll extent) — [`GlassSettingsScrollFade.xaml`](../../GlassSettings/Themes/GlassSettingsScrollFade.xaml).
- **Tooltips:** use only [`GlassSettingsToolTipService.SetToolTip`](../../GlassSettings/Services/GlassSettingsToolTipService.cs); details: **[GlassSettings-tooltips.md](GlassSettings-tooltips.md)**.

### Hosted dialogs and curtain

**[GlassSettings-hosted-dialog.md](GlassSettings-hosted-dialog.md)** defines the shared modal-window pattern:

- Curtain: only [`WindowBusyOverlayService`](../../GlassSettings/Services/WindowBusyOverlayService.cs) (`Push` / `Pop` / `Run` / `RunAsync`).
- Dialogs: [`HostedDialogService`](../../GlassSettings/Services/HostedDialogService.cs) + `HostedDialogHost` in `MainWindow`.
- Layout, body padding, and resize bounds: see “Layout and spacing” / “Bounds on resize” in that guide.
- Do not use `ContentDialog` for GlassSettings modals.

### Unsaved-change notices

**[GlassSettings-notices.md](GlassSettings-notices.md)** defines the notice-bar behavior: animations, **viewport mirror**, programmatic refresh after curtain, scope, snapshot baseline, and the Processes page. Severity policy: Success — informational; **Warning — unsaved settings and actions**; Error — failures. New pages must follow this document.

### Registry baseline (unsaved / revert)

- Snapshot: [`SettingsSnapshot`](../../GlassSettings/Core/Snapshot/SettingsSnapshot.cs), facade [`SettingsSession`](../../GlassSettings/Services/SettingsSession.cs).
- “Save” updates the baseline only for the **affected scope** (`CaptureScope` + tracked parameters).
- Closing without saving calls `Revert()` (see [GlassSettings-notices.md](GlassSettings-notices.md), [GlassSettings-customization-tracking.md](GlassSettings-customization-tracking.md)).

### System page (exception)

For **OpenGlass System** and **Glass Platform** disclosures:

- No gate toggle in the header; the install toggle is a separate `ToggleSwitch` in **`TrailingContent`** (do not move it).
- **`PlatformSchedulerRow`** owns the logic; **`PlatformSchedulerStackableActions`** is in `HeaderActions`, with a separate `ToggleSwitch` in `TrailingContent`. Pattern: [GlassSettings-adaptive-layout.md § Pattern 1b](GlassSettings-adaptive-layout.md#паттерн-1b-platformschedulerrow-на-странице-система).
- **Dual (GS x64):** two navigation rows (“Glass Platform x86” / “x64”), each with its own split button and install gate.

### WinUI donor references

- `D:\VS_PROJECT\WinUI-Gallery-2.9.3\WinUIGallery\Pages\SettingsPage.xaml` — UX reference (do not copy `SettingsCard` into detail pages).
- `App.xaml` — `CommunityToolkit.WinUI.Controls.SettingsControls/Themes/Generic.xaml` (merged; detail cards use custom controls).

### Deferred work

| Topic | Status |
|---|---|
| Content cap/centering for window widths ≥840 (320 px navigation) | Not implemented |
| Migrate `SettingsGateExpander` → `SettingsSystemGateExpander` (Flyout, Taskbar, SWCA) | Queued |

---

## Workflow

Back up under `_backups/<date>/` before UI changes — [contributing/workflow.md](../../contributing/workflow.md).

**UI strings:** only `GlassSettings/Strings/*/Resources.resw` and `GlassSettingsResources`; see **[GlassSettings-localization.md](GlassSettings-localization.md)**. Do not commit new text without keys in both languages (ru-RU, en-US).

Do not start/stop the Glass platform from an assistant. The user performs UI validation (restart `GlassSettings.exe` from `Build\x64\Debug\`).

---

## Index

| Document | Contents |
|---|---|
| [GlassSettings-WinUI.md](GlassSettings-WinUI.md) | Project overview |
| [GlassSettings-host-glass.md](GlassSettings-host-glass.md) | **Host-glass**, WinEvent, live reload, hub Backdrop |
| [GlassSettings-adaptive-layout.md](GlassSettings-adaptive-layout.md) | **Adaptive layout** — moving sliders/cards, symmetry, no timers |
| [GlassSettings-localization.md](GlassSettings-localization.md) | **UI strings only from resw**, ru-RU / en-US |
| [GlassSettings-detail-cards.md](GlassSettings-detail-cards.md) | **Card types**, resources, gate, anti-patterns |
| [GlassSettings-slider-commit.md](GlassSettings-slider-commit.md) | **Sliders** — 250 ms deferred commit, live preview |
| [GlassSettings-hosted-dialog.md](GlassSettings-hosted-dialog.md) | **Hosted dialogs**, curtain, `ConfirmThenAsync`, Popup / Processes |
| [GlassSettings-notices.md](GlassSettings-notices.md) | **Notice**, viewport mirror, programmatic refresh, baseline |
| [GlassSettings-customization-tracking.md](GlassSettings-customization-tracking.md) | **Customization tracking**, snapshot/revert, gate → `DeleteSubKeyTree` |
| [GlassSettings-visual-styles.md](GlassSettings-visual-styles.md) | **Visual Styles**, ThemeManager, `.theme` tiles |
| [GlassSettings-tooltips.md](GlassSettings-tooltips.md) | **Acrylic ToolTip**, `GlassSettingsToolTipService` |
