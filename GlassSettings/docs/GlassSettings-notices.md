# GlassSettings — Unsaved-Change Notices

`SettingsUnsavedNoticeStrip` is the shared notice pattern for **Overview**, hub, and detail pages. New screens and changes must follow this guide.

See also: [GlassSettings-development.md](GlassSettings-development.md), [GlassSettings-hosted-dialog.md](GlassSettings-hosted-dialog.md), [GlassSettings-customization-tracking.md](GlassSettings-customization-tracking.md) (gates, key deletion, snapshot baseline).

---

## Components

| Component | Path | Purpose |
|---|---|---|
| Notice strip | [`SettingsUnsavedNoticeStrip`](../../GlassSettings/Controls/SettingsUnsavedNoticeStrip.xaml) | Background, icon, text, Save, close button |
| Notice stack | [`SettingsPageNoticeStack`](../../GlassSettings/Controls/SettingsPageNoticeStack.xaml) | Session + ExternalSync + Action slots in `SettingsPageShell` |
| Detail/hub notice | [`SettingsSessionNoticeBar`](../../GlassSettings/Controls/SettingsSessionNoticeBar.xaml) | Session slot in the stack |
| Viewport mirror | [`NoticeViewportMirrorService`](../../GlassSettings/Services/NoticeViewportMirrorService.cs) | Mirrors pinned strips at the top edge; the only channel for informational Success notices |
| **Notice coordinator** | [`SettingsNoticeCoordinator`](../../GlassSettings/Services/SettingsNoticeCoordinator.cs) | Shared slot policy (≤3), backlog, strip/mirror projection; hosts Overview, shell, Processes |
| Presentation policy | [`NoticePresentationPolicy`](../../GlassSettings/Services/NoticePresentationPolicy.cs) | Green = MirrorOnly; Yellow/Action/Error = PinnedLayout |
| Host mirror animation | [`NoticeHostSlideAnimator`](../../GlassSettings/Services/NoticeHostSlideAnimator.cs) | Slides/fades `WindowTopNoticeColumn` |
| Mirror host | [`MainWindow`](../../GlassSettings/MainWindow.xaml), `WindowTopNoticeColumn` | Acrylic, border, `ThemeShadow` (Z=12) |
| Overview strip | [`HomePage`](../../GlassSettings/Pages/HomePage.xaml), `SessionNoticeStrip` | Global commit + device-card footer |
| Overview state | [`HomeSessionNoticeState`](../../GlassSettings/Services/HomeSessionNoticeState.cs) | Dismiss, startup green, save success |
| Page state | [`PageSessionNoticeState`](../../GlassSettings/Services/PageSessionNoticeState.cs) | Dismiss, `RequestAnimateNextOpen` |
| Registry baseline | [`SettingsSnapshot`](../../GlassSettings/Core/Snapshot/SettingsSnapshot.cs), [`SettingsSession`](../../GlassSettings/Services/SettingsSession.cs) | Dirty / save / revert |
| DWM watch | [`RegistrySnapshotWatchService`](../../GlassSettings/Services/RegistrySnapshotWatchService.cs) | HKCU DWM RegNotify, 450 ms debounce + **1000 ms settle**, fingerprint + semantic dirty; external changes sync baseline and show green MirrorOnly notice on detail pages |
| Commit scope | [`SettingsCommitScope`](../../GlassSettings/Core/Snapshot/SettingsCommitScope.cs), [`CommitScopeRegistry`](../../GlassSettings/Services/CommitScopeRegistry.cs) | Page-level Save scope |

---

## `SettingsNoticeCoordinator`

Pages request show/hide through [`SettingsNoticeCoordinator`](../../GlassSettings/Services/SettingsNoticeCoordinator.cs). Mirror rendering and animation remain in `NoticeViewportMirrorService`; the coordinator tracks **notice instances per page** and applies the slot policy.

| Host | Adapter |
|---|---|
| Overview | `HomeNoticePageHost` — three legacy strips in `HomeNoticeHost` |
| Hub/detail/System | `ShellNoticePageHost` — `SettingsPageNoticeStack` |
| Processes | `LegacyNoticePageHost` — `ActionNoticeStrip` |

At most **3 visible instances per page**. Slot colors: Green (Success without buttons), Yellow (session Warning), Action (Warning + action), and Error.

- With fewer than 3 visible slots, same-color notices may occupy multiple slots; Overview shows the latest instance of that color on its strip.
- If all 3 slots are occupied and all are the same color, or one color occupies at least 2 slots, hide its **oldest** instance to make room for a new notice of a different color.
- If all 3 colors are present, a fourth notice goes to `Hidden`; do not auto-promote it.
- Promote from backlog only after a user dismisses a notice (`OnUserDismissed`). Policy hide (save/retract) does not promote.

**Green informational notices** are always **MirrorOnly** (`Visibility=Collapsed` on the strip) on hub/detail/Processes/Overview/ExternalSync. No viewport check; one-shot only, not restored on navigation. First user activity after a 600 ms grace period (scroll, wheel, click) or closing the mirror retracts Green. On Overview, the same dismiss can reveal the left footer. See [informational Success notices](#informational-success-notices).

**Overview:** Green is MirrorOnly; Yellow and action warnings/updates are pinned in `HomeNoticeHost`. An action notice does not replace Yellow. The pinned mirror anchor is `HomeNoticeViewportAnchor`, below the strips.

---

## Severity and appearance

| Severity | Color | Use |
|---|---|---|
| **Success** | Green (`SystemFillColorSuccess*`) | Informational notices with no required action (no Save or action button); see [informational Success notices](#informational-success-notices) |
| **Warning** | Yellow (`SystemFillColorCaution*`) | Requires action: unsaved settings (session notice with Save), OpenGlass update available, other warnings |
| **Error** | Red (`SystemFillColorCritical*`) | Operation failures, policy failures, attach/process errors |

- Severity colors the **whole strip background**, not only its border: `SettingsUnsavedNoticeStrip.ApplySeverityChrome()`.
- The unsaved-settings session notice is always **Warning**, not Error (`SettingsSessionNoticeBar` on detail/hub; `HomePage.ShowSessionNotice` on Overview).
- Save uses `GlassSettingsNoticeSaveButtonStyle`, immediately after the text with a **20 px** gap.
- Optional action button uses the same slot/style as Save: `ShowActionButton`, `ActionButtonText`, and `ActionRequested`. `IsActionEnabled` controls the source and its mirror without restarting the animation. Default release-download label is `Notice_Download`. The mirror forwards clicks through `NotifyActionRequested()`.
- Close uses `SubtleButtonStyle` and `Dialog_Close` tooltip. `AllowDismiss` controls the normal strip; `AllowMirrorDismiss` defaults to `true` so a pinned mirror can dismiss only its epoch independently. A feature that is explicitly non-dismissible may opt out of the mirror close button as well. In the mirror (`FloatingOverlayChrome`), hover uses `ControlFillColorSecondaryBrush`.
- Hosted dialogs are separate; see [hosted dialogs](GlassSettings-hosted-dialog.md).

## Animation timings

| Action | Duration | Notes |
|---|---:|---|
| Strip open (fade + slide from top) | **1000 ms** | Transform on root `UserControl`, about −56 px |
| Strip close (fade) | **500 ms** | Explicit close only (`CloseAnimatedAsync`) |
| Message change | Immediate transition | `CloseImmediate` old; `OpenAnimatedAsync` new |
| Host mirror show / activity hide / Green close | **1000 ms** | `NoticeHostSlideAnimator` on `WindowTopNoticeColumn`; inner strip uses `OpenImmediate` |
| Pinned mirror close button | **0 ms** | `HideMirrorImmediate` + dismiss epoch; leave normal strip alone |

---

<a id="слоты-notice-settingspagenoticestack"></a>

## Notice slots (`SettingsPageNoticeStack`)

| Slot | Contents | Replacement behavior |
|---|---|---|
| **Session** | Unsaved / save success | Success replaces unsaved, as before |
| **ExternalSync** | Green MirrorOnly notice for external DWM sync | Show only at sync commit; do not restore on entry; `ClearPending` on navigation |
| Policy | OpenGlass ↔ Root unsaved flow | Removed; session notice only |
| **Action** | Operation success/error; update or WinDbg warning | One action notice; “Download” or another action through `ShowActionNoticeAsync(..., actionButtonText)` |

Different slots stack vertically above page content.

### Semantic DWM dirty state

Use [`IsSemanticallyEqual`](../../GlassSettings/Core/Dwm/DwmDefaults.cs) for snapshot/registry comparison, row indicators, `HasUnsavedInScope`, registry watch, and external sync. Delete-on-default means absent ≡ default DWORD. A fingerprint change without semantic difference updates only the fingerprint; it must not trigger sync or a notice.

### External sync commit (registry watch)

Detection is fast; baseline sync, `MarkScopesSynced`, green notice, and detail reload occur only after the settle period:

| Stage | Interval | Behavior |
|---|---:|---|
| Debounce | 450 ms | Coalesce HKCU/HKLM DWM RegNotify bursts |
| Settle | **1000 ms** | One timer for all DWM; each new semantic-dirty event restarts it |
| Commit | Settle tick | Read-only semantic probe → one `ApplyExternalRegistrySyncFromWatch()` for all affected scopes |

While `IsExternalSyncCommitPending`, do not open a yellow session Save notice. The probe is read-only and does not call `StampDirtyScopesFromSnapshot`.

ExternalSync Green is one-shot MirrorOnly. `PageExternalSyncNoticeState` remains pending only until presented/dismissed on the current page. On page entry, call `ClearPending()`; remove Green entries in `RestoreShellAfterNavigationAsync`. Do **not** call `TryShowExternalSyncNoticeAsync` during navigation. A new sync commit may show it again (`DirtyChanged` → `TryShowExternalSyncNoticeAsync`).

Settle is cancelled, with no queued sync, for: suppression around our `WriteDwm*` / `DeleteDwm*` (600 ms); suppression after save/revert/sync (800 ms–2 s); active slider gesture (`SettingsInteractionDeferral.IsSliderGestureActive`); semantic-clean probe; user-origin DWM dirty (`HasUserOriginDwmDirty`, `_scopeDirtyFlags` ∩ DWM scopes after `MarkDirty` / `MarkScopeDirty`); or page operation pipeline. Semantic dirty from our own live write is **not** external sync. See [GlassSettings-page-pipeline.md](GlassSettings-page-pipeline.md).

### Page operation pipeline

Canonical guide: [GlassSettings-page-pipeline.md](GlassSettings-page-pipeline.md) for phases, APIs, defer flags, deferred preview, GlassType pivot, anti-patterns, and adopters.

[`SettingsPageOperationGate`](../../GlassSettings/Services/SettingsPageOperationGate.cs) on [`SettingsPageShell`](../../GlassSettings/Controls/SettingsPageShell.xaml.cs) provides one queue per page; phases do **not** overlap.

| Phase | Work | Notices | Registry watch |
|---|---|---|---|
| **Animating** | Pivot transition, Expander collapse | Defer | Defer evaluation/commit |
| **RegistryMutation** | `WriteDwm*` / `DeleteDwm*`, `Reload*`, two UI settle passes, fingerprint sync | Defer | Defer |
| **Cosmetic** | Preview and read-only indicators | Defer | Defer |
| **NoticeSync** | One `FlushSessionNotice` / `RefreshProgrammatic` | Synchronous | Defer |
| **Idle** | Normal work | Live | Live |

During defer phases, `MarkDirty` / `DirtyChanged` updates session state but does not flash the notice; one flush occurs in NoticeSync. A new mutation (`dirty=true`) clears pending Save success; an open Success is upgraded to Warning (`SyncOpenNoticeForDirtyAsync`), not quietly synchronized. When the user manually restores the snapshot (`!dirty`), clear pending Save success and close the notice without showing another success.

---

## Informational Success notices

A notice is informational when severity is `Success`, it has no Save button, and it has no action button (`NoticePresentationPolicy.IsInformationalMirrorOnly`). `ResolvePresentMode` always makes Green `MirrorOnly`, including Overview and ExternalSync.

| Rule | Behavior |
|---|---|
| Normal strip | None: `Visibility.Collapsed`; do not call `OpenImmediate` / `OpenAnimatedAsync` |
| Presentation | Floating mirror at top edge only; host slide-in (`NoticeHostSlideAnimator`, **1000 ms**), no viewport check |
| Auto-dismiss | After **600 ms** grace: wheel, click, or `|ΔVerticalOffset| > 4 px` retracts Green (`NotifyDismissFromEphemeral`) |
| Mirror close button | Always available (`AllowDismiss`); `CompleteInformationalDismissFromMirrorAsync` (SlideUpOut 1000 ms) → retract / Overview footer |
| Informational epoch | While `IsInformationalMirrorActive`, skip `SyncMirrorToViewportAsync`; session `OnDirtyChanged(!dirty)` does not close it |
| Session strip slots | Green is mutually exclusive with Yellow / Action / Error on one strip |
| Navigation | `OnPageNavigated()` hides mirror and clears Green entries / ExternalSync pending |

Examples: “Settings saved”; external DWM sync; startup Green on Overview; Processes action-success without a button.

### Overview: Green MirrorOnly + pinned Yellow/update

| Strip | Mode | Purpose |
|---|---|---|
| `SessionNoticeStrip` | **MirrorOnly** (Green) | One-shot customization notice |
| `UnsavedNoticeStrip` | Pinned (`DisableInformationalMirror`) | Unsaved settings + Save |
| `UpdateNoticeStrip` | Pinned | Update or WinDbg action warning; does not replace Yellow |

Coordinator: [`RefreshHomeAsync`](../../GlassSettings/Services/SettingsNoticeCoordinator.cs). Pinned mirror anchor: `HomeNoticeViewportAnchor` (1 px below strips, not the whole `HomeNoticeHost`).

**Startup Green → footer:** after the window's ready frame (`CompositionTarget.Rendered` → `ShellContentReadyGate`), arm with `ArmStartupGreenFooterDeposit`, present the mirror with the normal slide-in, then call `MarkStartupGreenPresentedIfArmed`. If a `.glassbackup` is opened at startup, navigate to System before the ready signal. On the first Overview display, hide the left footer until Green is dismissed by activity/close. Any navigation away consumes Green and **always** reveals the left footer, even if Green is pending/not armed. On return, show the customization footer; do not restore Green. Do not dismiss startup informational Green when opening pinned Yellow/update.

Pinned Yellow/update mirror to `HomeNoticeViewportAnchor`. First activity or mirror close hides only the current lifecycle-ID mirror; the normal strip stays open. New mutation creates a new ID, so mirror follows viewport policy again. Normal strips remain until their own close button. Leaving Overview closes them immediately (no animation); on return, restore in their normal positions.

The device-card footer has independent **left/right** areas:

| Area | Contents | Reveal condition |
|---|---|---|
| Left | Customization summary (“Changed settings: N”) | After startup Green is dismissed or on navigation from Overview while armed/awaiting |
| Right | Unsaved settings + Save | Close button on the **normal** Yellow strip, not mirror or navigation |

The left area uses an about 350 ms footer-height animation on-screen; off-screen it reveals immediately with scroll compensation (`TryRevealHomeFooterOffScreenPreservingScroll`). Footer row bottom margin is 0; 12 px comes from `RootStack.Spacing`; top gap under divider is 12 px. Suppress `RepositionThemeTransition` during reveal. Start `MaxHeight` at 12 to account for removed MainPanel bottom padding. Empty `HomeNoticeHost` uses `Visibility=Collapsed`; pinned mirror anchor is a 1 px overlay on `ColumnsHost`. `SummaryFooterRevealedChanged` calls `MainWindow.RefreshDisplayedHomeFooter` for current `HomePage`. Empty left column uses `ZeroLength`; below 480 px, use two rows.

---

## Viewport mirror behavior

Shared by pages using `SettingsPageNoticeStack` and legacy strips (`HomePage`, `ProcessesPage`).

- Pinned mirror visibility is equivalent to: pinned strips are open, their anchor is outside the viewport, the normal strip is not in view, the epoch has not been dismissed, and `VerticalOffset > ε`.
- Show only when the anchor is `NotVisible`, strips are measured, scroll is not at top, the normal notice is not visible, and the epoch is active.
- Hide at scroll top, when the anchor/strip becomes visible, when all strips close, or when the epoch is dismissed. Activity dismisses the current mirror epoch but does not close strips.
- Do not raise the mirror on page return: the page starts at top, the anchor is below strips, and the normal strip is visible. Restore strips and `Reattach*Async` quietly.
- Until anchor/strip measurement completes, activation is indeterminate; do not activate a new mirror.
- Green Success always uses `PresentInformationalMirrorAsync`, without viewport checks; activity/close retracts it and navigation does not restore it.
- `WindowTopNoticeMirrorStack` duplicates every open page strip, top to bottom, for multi-notice pages.
- `OnPageNavigated()` hides immediately and resets epoch ID. Overview `OnNavigatedFrom` consumes Green into footer. On return, restore Yellow/Red in layout, not Green.
- Host slide-in runs once when viewport policy first makes the mirror visible. Later settings changes use quiet `SyncMirrorForStackQuietAsync` (`animateShow:false`, `animateHide:false`) plus `ScheduleSettleSync` (4×70 ms).
- On-screen strips use `OpenAnimatedAsync` and hide the mirror. Off-screen new notices use `OpenImmediate` plus scroll compensation, without waiting for mirror measurement. Synthetic scroll compensation is not user-activity dismissal.
- Scrolling down until the anchor leaves view shows the mirror; scrolling up until the anchor is visible/scroll≈0 hides it.
- Activity dismisses the current pinned lifecycle ID (`_dismissedPinnedMirrorEpochId`). A new mutation calls `NotifyNewPinnedNoticeEpoch` and allows viewport policy to show a new mirror.
- Closing the pinned mirror calls `HideMirrorImmediate(manualDismissForPage: true)`: hide the host without slide-out and dismiss that epoch; do not close the normal strip. Closing Green calls `CompleteInformationalDismissFromMirrorAsync` (1000 ms SlideUpOut) then retracts it / reveals Overview's left footer.

All shell strips use one shared page anchor (`ViewportAnchor` below the stack) and one shell `ScrollViewer`. Legacy Home/Processes use `PresentAsync` with their own anchor; after `OnNavigatedTo` and external policy mutation (OpenGlass), call `ReattachLegacyAsync(scroll, anchor)`. Pinned legacy mirrors follow `HomeNoticeHost` order (Yellow → update); Overview Green is a separate informational epoch. The WinDbg warning uses these canonical action slots and opts out of close buttons on both source and mirror; see [crash reports](GlassSettings-crash-reports.md#windbg-and-progress).

OpenGlass update notice is coordinated by [`ProductUpdateCoordinator`](../../GlassSettings/Services/ProductUpdateCoordinator.cs), severity **Warning** (yellow). Closing it stores `OpenGlassUpdateNoticeDismissedVersion` and suppresses it until `PendingVersion` changes. The Subsystems card and OpenGlass spoiler on System (third subtitle) continue showing a dot/link while `PendingUrl` exists, regardless of notice dismissal. Show shell notice after `NavFrame.Navigated` (defer to `Loaded`) so `OnPageNavigated` does not clear it. Its action launches a verified cached Setup in maintenance mode; Settings does not install OpenGlass itself.

Mirror chrome uses `ApplyMirrorNoticeChromeBackground`, `SurfaceStrokeColorDefaultBrush`, and `ThemeShadow` (Z=12).

---

## Showing, restoring, and dismissing notices

Animate the first show after closing when requested with `RequestAnimateNextOpen`. After Save, close immediately, commit, then show informational Green in the mirror until activity/close. Detail/hub parameter changes show after `PointerReleased` / `KeyUp` plus **120 ms** debounce. For programmatic display after a hosted dialog, gate action, or curtain operation (no shell `PointerReleased`):

```csharp
PageSessionNoticeState.RequestAnimateNextOpen();
PageShell?.RefreshSessionNoticeProgrammatic();
```

`SettingsSessionNoticeBar.RefreshProgrammatic()` clears curtain deferral, closes the current notice immediately, sets `_dirtyPending` / `_pointerReleased`, then refreshes. `OnOverlayBecameIdle` only clears `_deferNoticeUntilOverlayIdle`; it must not open a notice before `RefreshProgrammatic`.

On page navigation, restore only non-Green notices when scope is dirty and the user has not dismissed them. Do not restore save-success, ExternalSync, or Overview Green (`ResetForNavigation` / `ClearPending` / `ConsumeGreenForNavigation`). If a notice is already open, update its text/button only.

For a ComboBox commit, [`SettingsInteractionDeferral.WhenComboCommit`](../../GlassSettings/Services/SettingsInteractionDeferral.cs) must call `SettingsPageShell.NotifyInteractionCompleted()`; otherwise a notice after changing Effect in a hub may not open.

For sliders, defer notice opening during drag (`IsSliderGestureActive`; set `_dirtyPending`). On release/commit, `ExitSliderGesture` → `NotifyInteractionCompleted` → 120 ms debounce → one notice. After a new commit, `InvalidateDismissOnMutation()` allows a dismissed notice to reappear.

Closing with unsaved settings calls `SettingsSession.BeginShutdown()` before `RevertOnExit`: do not broadcast `DirtyChanged`, refresh shell/Home notice, or animate the mirror; only restore the snapshot. Then `AppWindow.Hide()` → `Environment.Exit(0)` (`MainWindow.RunAppCloseSequenceAsync`).

On Overview, Green is MirrorOnly; Yellow/update are pinned. Reveal footer-left after Green is dismissed by activity/close; reveal footer-right after closing the normal Yellow strip. Pinned mirror anchor is `HomeNoticeViewportAnchor`. `RefreshSessionNotice` must not overwrite notices while `_saveInProgress`.

### Dismiss persistence

Closing the **normal** Yellow/Action strip persists dismissal across page visits (hub/detail). Closing a pinned mirror dismisses only the current mirror epoch; the strip and page dismiss flag remain unchanged. New mutation (`NotifyNewPinnedNoticeEpoch`) allows viewport policy to show a new mirror. On return, restore non-Green strips in their normal locations; do not raise the mirror until scrolling moves the anchor off-screen. Green is one-shot and never restored. ExternalSync pending clears on page entry.

`PageSessionNoticeState.InvalidateDismissOnMutation()` / `HomeSessionNoticeState.InvalidateDismissOnMutation()` clear dismiss state on a new parameter mutation while the scope remains dirty.

---

## Page scopes and snapshot baseline

| Page | `CommitScope` |
|---|---|
| Overview | Global commit (`ApplyCommitAsync`) |
| Settings Glass hub | No session notice (row dots; Save on detail/Overview) |
| Popup hub | `ForArea(Popup)` |
| Taskbar | `TaskbarScopeCatalog.BarPageScope`: Tray + `Tray\Xaml`, excluding `Tray\Xaml\*` |
| Adjacent windows | `TaskbarScopeCatalog.AdjacentPageScope`: only `Tray\Xaml\*` |
| DWM hub | `DwmPlatform` |
| DWM detail | `ForArea(Dwm*)` |
| Processes | No session notice (lists write immediately); actions use `ActionNoticeStrip` |

Spoiler unsaved indicators use granular scopes (`ForFlyoutParameterGroup`). Save success is tied to the page scope (`PageSessionNoticeState.SaveSuccessScope`) and `TryConsumePendingSuccessDisplay()` immediately after commit. Manually restoring snapshot values (`!dirty` without commit) closes the notice and does not show success (`ClearSaveSuccessPending`).

| Event | Baseline action |
|---|---|
| First window activation | `SettingsSession.Capture()` — full BWM/DWM partition snapshot |
| Registry edit | `MarkDirty()` / `MarkScopeDirty()` compares live values with snapshot |
| **Save** | `ApplyCommitScopeAsync(scope)` → synchronous `SettingsSnapshot.CaptureScope(scope)`, then background live reload |
| `CaptureScope` | Scope partitions + `SyncTrackedBwmParameters` (tracked keys from `CommitScopeCatalog.GetTrackedBwmParameters`) |
| Flyout parameter group | `FlyoutParameterGroup` → `UpsertParameterSnapshot` for that group |
| Window close | `HasUnsavedChanges` → `SettingsSession.Revert()` |
| `Revert` | Restore values; `CreateSubKey` for missing subkeys; `PruneOrphanSubKeyTrees` removes subtrees absent from snapshot |

AttachList / BlockList (BWM root), GlassSettings placement, and Crashes are outside the snapshot; **DisabledList** segments are excluded everywhere. Canonical policy: [customization tracking — registry snapshot policy](GlassSettings-customization-tracking.md#registry-snapshot-policy).

---

## Indicator dots and collapsed Advanced sections

The dot color matches notice severity ([`SettingsIndicatorChrome`](../../GlassSettings/Services/SettingsIndicatorChrome.cs), [`UnsavedIndicatorDot`](../../GlassSettings/Controls/UnsavedIndicatorDot.xaml)):

| Severity | Color | Use |
|---|---|---|
| **Success** | Green | Informational state (reserved) |
| **Warning** | Yellow | Unsaved settings or update available |
| **Error** | Red | Error (reserved) |

`UnsavedDot` on hub/detail/Overview is Warning; collapsed `SettingsDividerExpander` uses translucent yellow header fill (Warning, no dot); `UpdateDot` is Warning; Overview `StatusIndicatorDot` reflects platform status, not unsaved state.

DWM indicator chain: Overview Colorization/Glass/Stylization rows → DWM Settings menu (`DwmPlatform`) → hub rows → detail rows with `UnsavedScope`. Glass uses `SettingsUnsavedIndicatorCoordinator` (`glass` → `GlassPlatform`, `home` → `All`). `SettingsUnsavedIndicatorCoordinator.RefreshAll` runs on `DirtyChanged`.

For a collapsed `SettingsDividerExpander`, dirty scope uses translucent `SystemFillColorCautionBackground`, pill corner radius `height/2`, stronger caution fill on hover. When expanded, header is transparent and child controls show their own dots. Refresh with `SettingsUnsavedIndicatorRefresh.Refresh` on `DirtyChanged`; call `RefreshUnsavedIndicator()` (which also considers `HasUnsavedOverride` when `UnsavedScope` is unset).

| Page | Scope |
|---|---|
| Popup → Advanced (Menu) | `HasUnsavedOverride`: any dirty `MenuItemKind` |
| DWM Colorization (Composition) | `DwmColorizationScopeCatalog.AdvancedScope(hive)` |
| DWM Theme (Stylization) | `DwmThemeScopeCatalog.AdvancedScope(hive)` |

Control: [`SettingsDividerExpander`](../../GlassSettings/Controls/SettingsDividerExpander.xaml.cs), `UnsavedScope`, optional `HasUnsavedOverride`, `RefreshUnsavedIndicator()`.

---

## Action button and specialized notices

`SettingsUnsavedNoticeStrip` exposes `ShowActionButton`, `ActionButtonText`, and `ActionRequested`. `OpenImmediate` / `OpenAnimatedAsync` accept `showAction` and `actionText` so the mirror (`OpenSourceStripAsync`) preserves actions when shown off-screen. Shell pages use `SettingsPageNoticeStack.ShowActionNoticeAsync(severity, message, actionButtonText)`; public strip is `ActionNotice`.

### OpenGlass DWM crash guard

The guard is an Action notice, separate from update notices.

| Item | Behavior |
|---|---|
| State | `HKCU\Software\StanislavKa\GlassPlatform\OpenGlassGuard` marker (`Quarantine=1`); written only by guard |
| UI source of truth | `OpenGlassDwmGuardService.ShouldShowNotice()`; a strictly newer OG version can clear quarantine |
| Presentation | Overview (`UpdateNoticeStrip`, `_guardUpdateNoticeActive`) and System (`ActionNotice`, `_guardNoticeActive`); takes priority over update notices |
| Action | “Enable startup and launch” → `ReinstateAndLaunchAsync()`: ClearQuarantine → `SetOrchestrationMode(PlatformStartMode.Auto)` → `StartOpenGlassAsync()`; guard is re-armed |
| Close | Dismiss for this session; quarantine remains until version change or explicit action |
| Refresh | `OpenGlassDwmGuardService.Changed` (500 ms poll) → pages reread `ShouldShowNotice()` |
| Explicit consent | “Automatic” in OpenGlass `PlatformSchedulerRow` split-button menu clears quarantine (`NotifyUserEnabledAutostart`) |

Quarantine does not disable the service or legacy task. The guard switches them to Manual (removes automatic start but preserves manual start; does not override explicit Disabled). See startup modes in [GlassSettings-host-glass.md](GlassSettings-host-glass.md).

Crash count text (`“… (N× dwm.exe)”`) comes from `GetQuarantineInfo`. On System, an active `_backupNoticeActive` has priority; the guard waits until that notice is manually closed.

### Processes page action notices

Attach/Block lists write immediately; there is no session Save notice.

| Scenario | Sequence |
|---|---|
| Add from process list | Curtain → picker (`retainOverlayAfterSelection`) → under curtain: write, update list, scroll to row → `Pop` → one animated notice |
| Add from file | Picker → curtain → same core operation → `Pop` → notice |
| Duplicate process | Clear filter, scroll to row, highlight, red notice |

APIs: `CompleteAttachProcessSelectionAsync`, `NoticeViewportMirrorService.PresentAsync` on `ActionNoticeStrip`. Scroll with `ScrollViewer.ChangeView` + `TransformToVisual`, not only `BringIntoView` on the repeater.

### Popup hub: disable a section gate

When disabling Menu Advanced, the page checks whether confirmation is required. If it is, `MenuAdvancedRemoveDialogService.ConfirmThenAsync` displays a hosted confirmation and performs the removal; otherwise, it removes settings for the current menu type directly.

References: [`PopupHubPage`](../../GlassSettings/Pages/Glass/PopupHubPage.xaml.cs), [`MenuAdvancedRemoveDialogService`](../../GlassSettings/Services/MenuAdvancedRemoveDialogService.cs).

---

## Debug diagnostics

Debug-only traces are written to Visual Studio Debug Output. Enable before launching GlassSettings:

```powershell
$env:NoticeMirrorTrace = "1"   # mirror / scroll / policy
$env:NoticeCoordTrace = "1"    # SettingsNoticeCoordinator
$env:NoticeSessionTrace = "1"  # session bar / dismiss / TryOpen
```

`[NoticeMirror]` traces `EvaluatePinnedMirrorPolicy`, `SyncMirrorToViewportAsync`, indeterminate/sticky state, scroll-sync skips, and strip state. `[NoticeCoord]` traces `Upsert`, `ProjectHost`, `Present`, `OnUserDismissed`, and `RetractInformationalSuccess`. `[NoticeSession]` traces `OnDirtyChanged`, `TryOpen`, `ShouldHide`/dismiss, interaction completion, dismissed skips, and operation-gate phases.

Useful checks: closing a pinned mirror hides only the mirror and keeps the strip open; dismissing the normal Yellow strip suppresses it until a new mutation; scroll-to-top with a visible strip hides the mirror without repeated indeterminate deferral; Save → Green → new mutation lets scrolling control the new Yellow mirror; a ComboBox change without semantic dirty does not reopen a dismissed notice.

---

## Anti-patterns

- Use `HostedDialogService`, not `ContentDialog`, for modals.
- Do not show a notice on every slider `DirtyChanged` while dragging; defer to release and debounce.
- After a curtain, use `RefreshProgrammatic`, not `Refresh()`, or the notice can be missing/unanimated.
- Do not call `RefreshForNavigation` from a `CommitScope` DP callback; it breaks pointer state. Use `Refresh()`.
- Do not duplicate notice text in the footer. Footer-left appears after Green is dismissed; footer-right after closing the **normal** Yellow strip. Keep the corresponding area hidden while its notice is open. Warning notices do not hide areas already revealed.
- Do not animate on every `OnNavigatedTo`.
- Do **not** hide the normal strip (`Opacity`/`Visibility`/`IsHitTestVisible`) while its mirror is active. Prevent overlap by hiding the mirror, not the normal strip.
- Do **not** close a pinned normal strip when the mirror close button is clicked. Mirror close only calls `HideMirrorImmediate` + epoch dismissal; the strip remains until its own close button.
- Do not hide normal strips to avoid scroll movement. Compensate `VerticalOffset` (`ScrollCompensate`) while keeping strips in layout.
- Do not animate Overview footer `MaxHeight` for off-screen Green→footer without `ChangeView`; use `TryRevealHomeFooterOffScreenPreservingScroll`.
- Do not pin informational Green in page layout; it is always MirrorOnly. Overview footer reveals on ephemeral dismiss, not pinned Green.

---

## Reference implementations

| Scenario | Files |
|---|---|
| Detail notice + pointer deferral | `SettingsPageShell.xaml.cs`, `SettingsSessionNoticeBar.xaml.cs` |
| Viewport mirror | `NoticeViewportMirrorService.cs`, `MainWindow.xaml.cs` |
| Overview + footer | `HomePage.xaml.cs` |
| Processes: curtain + notice | `ProcessesPage.xaml.cs`, `RunningProcessPickerDialogService.cs` |
| Popup hub: gate + dialog | `PopupHubPage.xaml.cs`, `MenuAdvancedRemoveDialogService.cs` |
| ComboBox + notice | `SettingsInteractionDeferral.cs` |
| Baseline / revert | `SettingsSnapshot.cs`, `SettingsSession.cs` |

---

## Update-check failures without user-facing banners

Network/HTTP/JSON failures during version checks do not create a Yellow notice on Overview or System and do not offer Setup when no update was found. Show only real pending Glass/OpenGlass/SecureUxTheme offers. A failed request preserves previous pending offers and is not treated as a successful check. Legacy HKCU `LastCheckOk` / `OfflineNoticeDismissed` values were write-only and are deleted on the next startup check (`ClearLegacyUpdateCheckState`); a failed check is represented solely by the check stamp in `UpdateCheckState` not advancing.

Debug trace `[UpdateCheck]` distinguishes product, HTTP status, invalid schema, JSON, and exception type (including timeout/transport failures). Without this trace from the user's machine, the exact cause of a previous banner cannot be determined; earlier branches used one stored error flag for all failures. Launching from `Build` is not a condition for the banner and does not change the network-check URL.

Successful check time is stored as REG_SZ UTC using format `O` and invariant culture with `RoundtripKind`. The previous `(uint)utc.ToFileTimeUtc()` truncated 64-bit FILETIME to DWORD, causing reads to resolve near 1601 and checks to appear expired again. Legacy DWORD cannot be recovered; ignore it and replace it after the next successful check. Never write the current time on failure, which would mask the failure as a successful check.

---

## Bundle, product, and third-party updates

`ProductUpdateCoordinator` keeps three independent version sources:

| Source | Comparison | Pending state |
|---|---|---|
| `GlassReleaseUpdateService` (`version.json`) | `platform64/platform32` = new **full bundle**; `settings64/32` = individual Glass products | `GlassUpdatePending*` |
| `OpenGlassReleaseUpdateService` (ALTaleX531/OpenGlass releases, two channels) | Installed `OpenGlass.dll` vs. its channel tag | `OpenGlassUpdatePending*` |
| `SecureUxThemeReleaseUpdateService` (latest namazso/SecureUxTheme) | Installed MSI `ProductVersion` vs. author's release tag | `SecureUxThemeUpdatePending*` |

`GlassUpdateKind` is derived from catalog `id`, so legacy `product|architecture|version` registry tokens remain readable (discontinued `openglassResources` tokens are ignored). If pending includes `platform64` or `platform32`, the notice/link shows **only the new bundle build** and hides GlassSettings versions. Before showing a persisted notice (and at startup), `ReconcileGlassPendingWithInstalled` rechecks the offer against the registered platform MSI versions and removes it once installed. The displayed installed bundle version uses the same MSI ARP source and lowest installed architecture as offer reconciliation; module DLL `ProductVersion` remains for diagnostics, not update notices. Previously hidden individual products may then appear as product notices. Dismissing a notice writes only visible tokens, so hidden products are not lost.

If multiple pending offers are all individual products, include each product name/version in the notice; one product uses a product-specific message. OpenGlass and SecureUxTheme are not suppressed by bundle offers: each has its own successful-check time, pending state, dismissed version, and action. Glass/OpenGlass actions launch cached Setup; SecureUxTheme opens the author's release page—Settings does not download or install third-party MSI packages.

Check SecureUxTheme only when its MSI is registered; a DLL or leftover files do not count as an installed product. The author-page link on Stylization shows its pending status even if the Glass catalog is empty.

All three checks use the shared interval from System; `Never` disables network requests. Failed requests preserve pending offers and do not update the successful-check time. Overview/System notice priority is OpenGlass → Glass → SecureUxTheme; this orders presentation only and does not merge states.

## Windows 10 → Windows 11 transition

`WindowsUpgradeNoticeService` shows a notice on Overview/System when the installed platform MSI has a saved Windows 10 Setup build marker and the current OS is Windows 11. A missing marker is not proof of an upgrade. The action runs verified cached Setup; cache or launch failures are reported. Dismissal lasts until the next Settings launch.

If shell processes remain in the user's BlockList, a separate notice asks them to review the list manually; it is never changed automatically. The marker is written after overall Setup success, so a partial success may leave the old marker. Actual OS-transition, repair, and UAC flows still require Windows VM validation.
