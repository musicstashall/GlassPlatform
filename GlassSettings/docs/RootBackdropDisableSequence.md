# Live OFF, ON, and Stop for Root Backdrop

This procedure applies to `Root\NoBackdrop` and registered roots/controls. Code entry points: [`RootBackdropLiveReload`](../Core/Platform/RootBackdropLiveReload.cs), [`RootEvents::ReapplyOpenRootBackdrops`](../../GlassCore/src/Subsystems/RootEvents.cpp), [`WndCompat::ApplyBackdropPolicyToTrackedRoots`](../../WndCompat/Root/RootSubclass.cpp), and [`RestoreWin32Chrome`](../../WndCompat/Root/Win32ChromeRestore.cpp).

## Policy values

| Setting / runtime state | Value | Meaning |
|---|---:|---|
| `Root\NoBackdrop` absent or `0` | — | Root backdrop is allowed |
| `Root\NoBackdrop=1` | — | Backdrop is disabled |
| `RootBackdropMode` in snapshot/cache | `0` | Off |
| `RootBackdropMode` in snapshot/cache | `1` | DWM/OpenGlass pipeline |
| `RootBackdropMode` in snapshot/cache | `2` | SWCA |

`RootBackdropMode` is not a separate registry key. It is derived from `NoBackdrop` and the DWM/OpenGlass snapshot. Live OFF is a soft disable: hooks, subclasses, and tracking lists remain installed, while runtime policy and visual paths switch to Off. Stop is a separate full detach.

## Live OFF (`NoBackdrop=1`)

1. GlassSettings writes `Root\NoBackdrop=1` and calls `RootBackdropLiveReload.NotifyNoBackdropChange(1)`.
2. `NotifyRootNoBackdropChanged` publishes mode `0`. `PublishRootBackdropMode` sends **one** `SignalReloadRender` when the mode changes; `RootBackdropLiveReload` also resets the local GlassCore fingerprint.
3. On reload, each participating injected process runs `GlassCore_ReapplyOpenRootBackdrops`: refreshes the root policy cache, synchronizes OpenGlass settings, and removes backdrop-scoped hooks and the separate ScrollBar IAT. LogViewer is excluded from the platform-wide sweep; GlassSettings/tool-host retains its local preview policy.
4. WndCompat updates its policy cache and calls `RestoreWin32Chrome(LiveNoBackdrop)` in this order:
   - `NotifyExplorerRootBackdropPolicyChanged(false)` synchronously delivers the XAML policy to the XAML Advise thread. Only HostBar is restored there (`HostBarOnly`); XAML popup islands are excluded from live-OFF restoration.
   - Tracked roots are processed on their owner threads. On Windows 11 Explorer roots, perform NC restoration and redraw; for other roots, restore applicable chrome/class-brush/blur state.
   - Release the classic menu-bar hold.
   - Update policy for tracked controls (TreeView, ListView, Button, DirectUI, Rebar, ToolBar, ScrollBar, TrackBar, Explorer islands).
5. After the WndCompat sweep, Core synchronizes the ExplorerFrame hook to the now-disallowed policy, runs shell chrome/root redraw, and calls `ExplorerCompat_PostLiveDisableChromeRedraw`. The final XAML finisher is also marshalled to the XAML Advise thread.

**Do not duplicate the reload.** `RootBackdropLiveReload` must not add `NotifyDwmColorizationChanged` or a separate `SignalReloadRender` on top of `PublishRootBackdropMode`; that causes a second sweep. Resetting the fingerprint is not reload delivery. Live OFF does not call `Root_DetachAll`.

## OpenGlass ownership on Windows 10 Explorer

For `CabinetWClass` / `ExploreWClass` with OpenGlass active, OpenGlass retains ownership of non-client chrome. This does not prevent Glass from separately applying its configured DWM root blur:

- DWM apply skips clearing blur/frame and `DwmExtendFrameIntoClientArea`, which could alter OpenGlass chrome; an allowed Glass DWM blur enable is performed separately.
- In the SWCA path, an OpenGlass-owned root is not rewritten. When handing off state, Glass clears its own timers, animation/blur-rect cache, and tracking without resetting OpenGlass frame settings.
- Successful Glass DWM blur enable on Windows 10 is marked with `GlassPlatform.Win10DwmBlurApplied`. On live OFF or Stop, `OnRootDetach` disables blur only if the marker exists and removes it after a successful call. If teardown fails, the marker remains.
- Cleanup does not call `DwmExtendFrameIntoClientArea` or reset OpenGlass margins/NC attributes.

## Reverse sweep: ON (`NoBackdrop=0`)

1. Runtime mode changes to `1` (DWM/OpenGlass pipeline active) or `2` (SWCA); a mode change triggers reload.
2. Core refreshes its policy cache and enables backdrop-scoped hooks.
3. WndCompat first rescans previously skipped root/host windows, then reapplies root policy on owner threads.
4. ExplorerCompat receives `allowed=true` and applies HostBar policy on the XAML Advise thread; tracked controls and pending startup redraw are then updated.

Popup materials (`Menu`, `DropDown`, `ToolTip`) use their own registry sections; the taskbar uses the separate `Tray\` / `Tray\Xaml` policy.

## Stop / full detach

Stop is not Live OFF; do not reuse the `HostBarOnly` sweep ordering for it. During shutdown, XAML code performs a full restore and then removes Advise; taskbar/control/root hooks and subclasses are subsequently removed through `Root_DetachAll`. `OnRootDetach` performs ownership-aware cleanup: on Windows 10 Explorer/OpenGlass, it disables only Glass DWM blur marked by Glass, then clears Glass timers/cache/tracking; it does not reset OpenGlass margins or NC attributes.

## Exceptions and separate paths

| Window / scenario | Behavior |
|---|---|
| `Shell_TrayWnd` / `Shell_SecondaryTrayWnd` | Separate taskbar policy `Tray\`; not root backdrop policy |
| `ComboLBox` | Keeps its special backdrop/paint path; not treated as an ordinary root |
| Root classes in `RootBackdropPolicy::IsHwndBackdropExempt` | Excluded from root backdrop apply |
| XAML popup islands (Zone 2) | Excluded from live HostBarOnly restore; full restore is part of shutdown |
| LogViewer | Isolated: local host fixes SWCA mode; platform-wide root reapply is a no-op |
| GlassSettings preview/tool host | In-process preview retains its own policy and does not lose backdrop due to global OFF |

For XAML HostBar operations, `IVisualTreeService` / `SetProperty` must run only on the XAML Advise thread. Live OFF uses HostBarOnly; Stop performs full restore followed by Unadvise.
