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

`TaskbarCompat_Shutdown` → `ShutdownActiveWatcher` → Unadvise → `RestoreAllFills`
(tray + InputSwitch + Overflow + HoverFlyout + Tooltip + MenuFlyout) → bounded
in-flight callback drain (at most 5 seconds) → release. Do not add separate waits
for related surfaces.

`ShutdownActiveWatcher` cleans up both the active session (`g_activeWatcher`) and
any pending session (`g_pending*`). On Stop,
`TaskbarCompat_StopXamlDiagnostics` also drains COM, matching UICompat:
`PeekMessage` pump + `CoFreeUnusedLibraries`, waiting for `objectCount == 0` for up
to about 2.5 s. Otherwise GlassCompat's `TryDropIxdeResidualModule` can observe
`objectCount == 1` and leave `TaskbarCompat.dll` loaded in Explorer.

## TAP/Advise failure at cold start: session escape

At platform cold start, `AdviseVisualTreeChange` can fail with `E_UNEXPECTED`
because the IXDE/TAP session is poisoned by a race with the Explorer XAML host.
Repeating `Advise` on the same session is futile (observed: 40 attempts over
12 minutes, all `E_UNEXPECTED`), so escalation is a full session reset, never a
same-session retry:

- **Advise runs on a dedicated worker thread without waiting** (Windhawk /
  UICompat-shell pattern): calling it on the `SetSite` thread can hang in
  `Advising::RunOnUIThread`, and blocking that thread (the Explorer UI thread)
  even with a message pump breaks the host's UI-thread dispatch — observed as
  instant `E_UNEXPECTED` on every cycle and as a 30-second hang. So `SetSite`
  returns `S_OK` immediately after spawning the worker; the worker owns
  `g_setSiteBusy` until the outcome is known and performs publication or session
  escape itself. SEH on the worker means the outcome is unknown: creator
  references stay retained in the stash and the callback barrier is closed. Only
  the short intra-session burst is kept: 8 attempts with
  `Sleep(20 + attempt * 25)` ms for the seconds-scale race. The IXDE STA thread
  stays alive (`g_ixdeStaMayExit`) until TAP shutdown or an explicit restart
  request.
- **Readiness gate:** the first `Advise` runs only after IXDE succeeded
  (`g_ixdeSucceeded`) or when `SetSite` is synchronous inside
  `InitializeXamlDiagnosticsEx` on the same thread, with a short bounded settle.
- **Session escape:** after a confirmed `UnadviseVisualTreeChange`
  (`g_pendingUnadviseConfirmed`), the poisoned session is fully reset —
  `RestoreAllFills` (rolls back partial walk patches and closes the callback
  barrier), a bounded drain of in-flight `OnVisualTreeChange` callbacks (at most
  5 seconds), then release of the creator references. If `Unadvise` is not
  confirmed or the drain times out, references remain in the pending stash, the
  DLL stays mapped, and no new callback is created on top of the unknown old one.
- **Fresh IXDE burst:** `TaskbarCompat_RequestFreshIxdeBurst` resets IXDE
  scheduling and wakes the IXDE STA thread (generation counter), which exits and
  lets a new thread run a fresh `RunIxdeDonorStyleBurst` → `SetSite` → new watcher
  + new `IVisualTreeService3` + new `Advise`. Cycles are separated by the backoff
  timer (2, 4, 8, 16, 20 seconds) and hard-capped (`kMaxSessionEscapeCycles = 3`
  fresh bursts). Each fresh-burst launch is accounted at the launch point, so the
  pre-stash SEH path shares the same budget. On exhaustion the path stops until
  the next external trigger (new tray interest, platform restart), which revives
  IXDE scheduling and resets the budget. On success the session is published and
  patch timers are scheduled at 1.2, 2.8, and 5.2 seconds.

If `AdviseVisualTreeChange` or SEH occurs during `SetSite`, the visual-tree
walk may already have patched MenuFlyout/HoverFlyout while the Advise session has
not been published as active. The watcher and VTS3 are retained in a pending slot
(`g_pendingWatcher` / `g_pendingVts`) so Stop or a later `SetSite` can unadvise and
restore the partial session; a failed `Unadvise` does not prove that LVT released
the callback.

- **Pending session (`g_pendingWatcher` / `g_pendingVts`):** the watcher and VTS3
  are retained from creation. Failure paths do not lose the objects. Existing
  visual-tree patches remain associated with the session; retry or Stop performs
  Unadvise/Restore through `ResolvePendingSessionIfStopping` /
  `ShutdownActiveWatcher`. Failure paths issue a defensive
  `UnadviseVisualTreeChange` to clear any partial registration; if that call
  fails, the result does not prove that LVT released the callback.
- **Retry timer:** `TaskbarTapSite::RetryPendingSession` is SEH-protected and runs
  from `WM_TIMER(kTrayIxdeRetryTimerId)` or `WM_GLASS_TASKBAR_IXDE_RETRY`. It never
  re-advises the same session: a pending session is escaped first, then a fresh
  IXDE burst is requested. Without a pending session (successful escape), the
  fresh burst is requested directly.
- **Diagnostics:** `DiagTaskbar` means the TaskbarCompat module is loaded;
  `DiagTaskbarVisualTree` is set only after successful `Advise` and publication.
  Internal diag state `3` (escape cycles exhausted or unknown outcome) is
  published as inactive — never as running — so GlassSettings shows the module
  warning dot instead of a false green.
  `DiagTaskbarIconEffects` is published by `TaskbarIconAnimationRegistry` itself:
  set when any icon effect is enabled and at least one taskbar button is
  registered, with `DiagLifecycleTaskbarIconEffects` marking the enabled-but-
  waiting phase (no registered buttons yet). The subsystem matrix uses the
  former for the green Icon Effects indicator; a loaded module without an
  active session is shown with a warning on its module dot instead of being
  reported as running.
- **Replacement by a new SetSite session:** the new session replaces the pending
  one; `RunShutdownSession` attempts to Unadvise, restore, and release the old
  session. This also handles a XAML host rebuilding its TAP without a timer retry;
  an `Unadvise` failure must not be treated as proof that the old callback is gone.
- **Diagnostics:** quiet SetSite/Retry paths are written to LogViewer through
  `SafeDebugLog`. `DebugLog` is SEH-protected so a logger access violation does not
  terminate Explorer; the text is also sent to `OutputDebugString`.

`g_setSiteBusy` serializes SetSite/Retry with `ShutdownActiveWatcher`. The thread
holding the pending session does not have it cleaned up concurrently; that thread
performs store-then-check cleanup through `ResolvePendingSessionIfStopping`.

### External reference: Windhawk Windows 11 Taskbar Styler

[Windhawk's Windows 11 Taskbar Styler](https://windhawk.net/mods/windows-11-taskbar-styler)
uses the same XAML Diagnostics / TAP / `AdviseVisualTreeChange` mechanism. Its
[source implementation](https://github.com/ramensoftware/windhawk-mods/blob/main/mods/windows-11-taskbar-styler.wh.cpp#L11774-L11823)
starts `AdviseVisualTreeChange` on a worker thread because calling it on the
current thread can hang in `Advising::RunOnUIThread`. If Advise fails, it logs
the HRESULT and prompts for an Explorer restart; it does not retry indefinitely
on the same watcher. On teardown or settings changes it detaches the watcher,
Unadvises it, and waits (bounded to five seconds) for callback threads to pass a
message barrier before releasing the old watcher
([lifecycle code](https://github.com/ramensoftware/windhawk-mods/blob/main/mods/windows-11-taskbar-styler.wh.cpp#L21800-L21864)).

Windhawk also documents that XAML Diagnostics has a single-consumer constraint,
so another diagnostics client can conflict with the Styler
([mod notes](https://windhawk.net/mods/windows-11-taskbar-styler)). Its public
[issue for `AdviseVisualTreeChange` returning `E_UNEXPECTED`](https://github.com/ramensoftware/windhawk-mods/issues/1192)
shows the same HRESULT reported here, but does not establish a root cause or a
general in-process recovery procedure. Treat this code as a reference for
threading, teardown, and conflict investigation—not as evidence that replacing
a failed watcher is safe when `UnadviseVisualTreeChange` itself fails. GlassPlatform
retains its pending session and retry policy described above; any change must
preserve the callback lifetime and module-unload guarantees.

### External reference: Windows 11 taskbar styling ideas

[ramensoftware/windows-11-taskbar-styling-guide](https://github.com/ramensoftware/windows-11-taskbar-styling-guide)
is a collection of commonly requested Windows 11 taskbar styling customizations.
Keep it as an idea and behavior reference for future analysis and possible
GlassPlatform taskbar styling work; it is not a GlassPlatform specification or
an implementation decision. Evaluate each idea against the target Windows builds,
XAML tree, existing TaskbarCompat TAP session, and the project's settings and
restore/unload lifecycle before proposing an implementation.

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
