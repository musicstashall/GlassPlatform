# TaskbarCompat

**Related code:** `TaskbarCompat/`

**Guide:** [docs/TaskbarBorders.md](docs/TaskbarBorders.md)

## Purpose

`TaskbarCompat.dll` patches the Windows 11 taskbar XAML in `explorer.exe` (loaded
lazily on Tray attach) and related surfaces, including layout selection,
notification-area overflow, and tooltips.

| Surface | HWND / element | Status |
|---|---|---|
| Taskbar | `Shell_*TrayWnd` island (`BackgroundFill` / `BackgroundStroke`) | Active |
| InputSwitcher | `Shell_InputSwitchTopLevelWindow` → type `…TextInput.Common.InputSwitcher` | Active (v1) |
| Tray overflow | `TopLevelWindowForOverflowXamlIsland` → `SystemTray.NotificationAreaOverflow` / `Border#OverflowFlyoutBackgroundBorder` | Active (v1) |
| HoverFlyout | `XamlExplorerHostIslandWindow` → `HoverFlyoutBackgroundControl` / `Border#HoverFlyoutBackground` | Active; XAML only |
| Taskbar ToolTip | `Xaml_WindowedPopupClass` → type `Windows.UI.Xaml.Controls.ToolTip` | Active; R from tray; XAML only |
| Taskbar MenuFlyout | `Xaml_WindowedPopupClass` → type `MenuFlyoutPresenter` → Border | Active; SizeChanged; XAML only |

The model follows Windhawk Taskbar Styler: **one** DLL and one WUX IXDE
(`VisualDiagConnection1`). UICompat is not loaded into Explorer.

## Key structure

| Directory / file | Role |
|---|---|
| `config/TaskbarRegistry.*` | `Tray\\` / `Tray\\Xaml\\*` settings |
| `xaml/XamlDiagInit.*` | IXDE / TAP scheduling |
| `xaml/TaskbarTapSite.*` | TAP site and marshaled shutdown/reapply |
| `xaml/TaskbarVisualTreeWatcher.*` | VTC → registries |
| `xaml/TaskbarBackgroundRegistry.*` | Background, border, and tray zones |
| `xaml/InputSwitchPanelRegistry.*` | InputSwitcher backdrop/corners/border |
| `xaml/TrayOverflowPanelRegistry.*` | Tray overflow backdrop/corners/border; on theme Stop, Neutral applies only to the Border and Root uses ClearValue |
| `xaml/TrayHoverFlyoutPanelRegistry.*` | HoverFlyout backdrop/corners/border (app previews) |
| `xaml/TrayTooltipPanelRegistry.*` | Taskbar ToolTip backdrop/corners/border; on theme Stop, do not SetValue a stale Background |
| `xaml/TrayMenuFlyoutPanelRegistry.*` | MenuFlyout backdrop/corners/border (Border chrome) |
| `xaml/brushes/*`, `xaml/effects/*` | Backdrop / blur; Neutral uses a ThemeResource Acrylic brush (`XamlReader`) |

**Threading:** InputSwitch / Overflow / HoverFlyout / Tooltip / MenuFlyout apply
synchronously on the VTC UI thread. Reload uses `RunAsync` with `weak_ptr` and a
shutdown guard. Restore uses a heap payload and waits at most 250 ms. Do not use
`Loaded` or `DispatcherTimer` in another component's XAML.

**Theme → Stop (Overflow / Tooltip):** see [TaskbarBorders.md](docs/TaskbarBorders.md).
A Neutral ThemeResource is used only on the flyout Border / ToolTip Background,
not on Root. After a theme epoch, do not restore `Background` with
`SetValue(original)`, which may retain a brush from the old theme. Do not modify
the bar's `TaskbarBackgroundRegistry` for these related-surface cases.

## Unload

`TaskbarCompat_Shutdown` → `ShutdownActiveWatcher` → `RestoreAllFills` (tray +
InputSwitch + Overflow + HoverFlyout + Tooltip + MenuFlyout) → Unadvise. Do not add
separate waits for related surfaces.

`ShutdownActiveWatcher` cleans up both the active session (`g_activeWatcher`) and
any pending session (`g_pending*`). On Stop,
`TaskbarCompat_StopXamlDiagnostics` also drains COM, matching UICompat:
`PeekMessage` pump + `CoFreeUnusedLibraries`, waiting for `objectCount == 0` for up
to about 2.5 s. Otherwise GlassCompat's `TryDropIxdeResidualModule` can observe
`objectCount == 1` and leave `TaskbarCompat.dll` loaded in Explorer.

## TAP/Advise retry after an unsuccessful start

If `AdviseVisualTreeChange` fails or SEH occurs during `SetSite`, the visual-tree
walk may already have patched MenuFlyout/HoverFlyout while the Advise session has
not been published as active. The watcher and VTS3 are retained in a pending slot
so later retry or Stop can unadvise and restore the partial session.

- **Pending session (`g_pendingWatcher` / `g_pendingVts`):** the watcher and VTS3
  are retained from creation. Failure paths do not lose the objects. Existing
  visual-tree patches remain associated with the session; retry or Stop performs
  Unadvise/Restore through `ResolvePendingSessionIfStopping` /
  `ShutdownActiveWatcher`. A defensive `UnadviseVisualTreeChange` on failure
  prevents LVT from retaining the callback.
- **Advise retry:** `TaskbarTapSite::RetryPendingSession` is SEH-protected and runs
  from `WM_TIMER(kTrayIxdeRetryTimerId)` or `WM_GLASS_TASKBAR_IXDE_RETRY`. Backoff
  is 2, 4, 8, 16, then 20 seconds. On success, the session is published and patch
  timers are scheduled at 1.2, 2.8, and 5.2 seconds to catch pending rectangles and
  reapply patches. Without a pending session, the existing IXDE burst retry is
  scheduled through `TaskbarCompat_ScheduleIxdeRetry`.
- **Replacement by a new SetSite session:** the new session replaces the pending
  one; `RunShutdownSession` cleans up the old session. This also recovers when the
  XAML host rebuilds its TAP without a timer retry.
- **Diagnostics:** quiet SetSite/Retry paths are written to LogViewer through
  `SafeDebugLog`. `DebugLog` is SEH-protected so a logger access violation does not
  terminate Explorer; the text is also sent to `OutputDebugString`.

`g_setSiteBusy` serializes SetSite/Retry with `ShutdownActiveWatcher`. The thread
holding the pending session does not have it cleaned up concurrently; that thread
performs store-then-check cleanup through `ResolvePendingSessionIfStopping`.

## Startup ordering: WndCompat and TaskbarCompat

`WndCompat.dll` loads before `TaskbarCompat.dll` during `explorer.exe` startup and
may scan tray bridges before `TaskbarCompat_PrepareXamlDiagnostics()` sets
`g_tapPathReady`. The exports `TaskbarCompat_NotifyTrayTrackBarHwnd` and
`TaskbarCompat_NotifyContentBridgeWindow` accept notifications before TAP is ready.
IXDE interest is accumulated independently of `g_tapPathReady`, and
`PrepareXamlDiagnostics()` calls `ScheduleIxdeThreadIfPossible()` at the end so
IXDE starts immediately when interest is already present.

If a notification is dropped because `!g_tapPathReady`, IXDE may never start and
the taskbar remains unpatched until the next platform cycle.

## Shutdown ordering

`SetSiteImpl(nullptr)` calls `TaskbarTapSite::ShutdownActiveWatcher()` **before**
releasing `m_site`:

- `g_activeVts` points to `m_site`, and `RunShutdownSession()` calls
  `UnadviseVisualTreeChange` through it.
- Without the prior `ShutdownActiveWatcher()`, the watcher can remain advised in
  LVT after IXDE disconnects. `objectCount` then stays nonzero, TaskbarCompat is
  not unloaded after Stop, `RestoreAllFills` does not complete, and tray patches
  (menus/tooltips) can remain applied in the image being unloaded.

An empty `lParam` in `WM_GLASS_TASKBAR_XAML_SHUTDOWN` means
`ShutdownActiveWatcher()` took the “no active watcher” branch and did not Unadvise
or Release the watcher/VTS. The Stop log messages `empty lParam` and
`Shutdown: nothing to stop` indicate a pending TAP session (Advise failed or SEH
occurred in SetSite); see [TAP/Advise retry after an unsuccessful start](#tapadvise-retry-after-an-unsuccessful-start).
