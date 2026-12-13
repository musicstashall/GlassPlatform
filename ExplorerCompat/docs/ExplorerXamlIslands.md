# ExplorerCompat — XAML / WinUI Islands (current state)

This document describes the `ExplorerCompat` subsystem inside `explorer.exe`: XAML Diagnostics (TAP), WinUI Islands (`DesktopWindowXamlSource`, `DesktopChildSiteBridge`), popup Islands (`PopupWindowSiteBridge`), and limitations on restoring the Explorer chrome after Stop.

> **Zone 1 (taskbar) is no longer part of ExplorerCompat.** Its UWP/WinUI patches have moved to the separate `TaskbarCompat.dll`, which has its own lifecycle.

**ExplorerCompat loading:** Windows 11 only, lazy-loaded when a `FileExplorerShellRoot` attaches (`CabinetWClass` / `ExploreWClass` → `ExplorerRoot::Attach` → `GlassCompat_EnsureExplorerCompatLoaded`). It is not loaded for every `explorer.exe` by `DoInitialize`. If the DLL is absent from the installation directory, loading is skipped. A shell-only Explorer process with no folder window does not load the module.

## Terminology

- **Island:** WinUI content inside `explorer.exe`, usually hosted by `Microsoft.UI.Xaml.Hosting.DesktopWindowXamlSource`.
- **Bridge:** HWND wrappers `Microsoft.UI.Content.DesktopChildSiteBridge` and `Microsoft.UI.Content.PopupWindowSiteBridge`.
- **TAP / XAML Diagnostics:** Diagnostics connection through `InitializeXamlDiagnosticsEx` and `IXamlDiagnostics` / `IVisualTreeService*`.
- **VTS3:** `IVisualTreeService3`, used for `GetPropertyIndex` / `SetProperty` / `ClearProperty` / `CreateInstance`.

## Runtime architecture

```
ExplorerCompat_Initialize()
│
└── WinUI session (CLSID_GlassXamlTapSite)
    ├── InitializeXamlDiagnosticsEx (FrameworkUdk) → XamlTapSite
    ├── XamlVisualTreeWatcher (IVisualTreeServiceCallback2)
    └── ZONES 2, 3, 4: popup Island, Explorer header, FolderViewIsland
```

`ExplorerCompat.dll` creates **one** WinUI IXDE session through FrameworkUdk (WinUI 3). The former UWP IXDE path and all related code (donor-order gate, Phase A/B/C, runtime gate `UnsupportedRuntime_WindowsUiXamlSystem32`) have been completely removed and are no longer used; the isolated `TaskbarCompat.dll` module handles the taskbar.

## Active patching zones

| Zone | What is patched | Translation unit |
|---|---|---|
| 3 | Explorer header (host bars: navigation, address, tabs, command bar) | `xaml/Patcher/XamlHostBarPatcher.cpp` |
| 4 | FolderViewIsland (diagnostic black background before content loads) | `xaml/Patcher/XamlHostBarPatcher.cpp` |

Compact WinUI menus (former Zone 2) have been **removed** from ExplorerCompat. Win32 menus (`Menu\\EffectType`, etc.) belong to the Popup hub / WndCompat, not this guide.

Shared helpers (VTS3, parent/name traversal, BFS) are in `xaml/Patcher/XamlHostBarPatcherCommon.cpp` (`XamlHostBarPatcher::Detail` namespace). The DWXS gate (Explorer vs. non-Explorer Island) is in `XamlHostBarPatcherPopupDwxs.cpp`.

## Where to look in the code

| File | Role |
|---|---|
| `ExplorerCompat/ExplorerCompat.cpp` | Initialize/Shutdown and WinEvent routing |
| `ExplorerCompat/xaml/XamlTapSite.cpp` | WinUI TAP site and timers (tray redraw, repatch) |
| `ExplorerCompat/xaml/XamlVisualTreeWatcher.cpp` | `OnVisualTreeChange` (Add/Remove) |
| `ExplorerCompat/xaml/XamlShutdownMarshal.cpp` | `HWND_MESSAGE` for shutdown |
| `ExplorerCompat/xaml/XamlClassFactory.cpp` | `IClassFactory` for WinUI TAP |
| `ExplorerCompat/xaml/DllGetClassObject.cpp` | WinUI CLSID routing |
| `ExplorerCompat/xaml/XamlGlassIds.hpp` | `CLSID_GlassXamlTapSite` (WinUI; UWP CLSID removed) |
| `ExplorerCompat/xaml/Patcher/XamlHostBarPatcher.{h,cpp}` | Facade + Zones 3 and 4 |
| `ExplorerCompat/xaml/Patcher/XamlHostBarPatcherCommon.{h,cpp}` | Shared VTS3 / parent / BFS helpers (`Detail`) |
| `ExplorerCompat/xaml/Patcher/XamlHostBarPatcherPopupDwxs.cpp` | DWXS gate (`Detail::DwxsShouldSkipMarkingAsPopupRoot`) |
| `ExplorerCompat/xaml/Patcher/XamlHostBarPatcherState.{h,cpp}` | Global chrome state / FolderView diagnostics |
| `GlassShared/include/GlassMessages.h` | `WM_APP` messages for XAML shutdown |

## What happens on Stop (`RestoreExplorerChrome(Full)`)

`XamlVisualTreeWatcher::ShutdownVisualTreeWatcher` → `RestoreExplorerChrome(Full)`:

1. `RestoreHostBarPropertyPatches(diag)` — removes host-bar patches (Zone 3).
2. `RestoreDiagBackgrounds(diag)` — restores diagnostic FolderView backgrounds (Zone 4).
3. Restores `IShape::put_Fill` / `IBorder::put_Background` from local maps of original values.

## Live NoBackdrop OFF vs. Stop (Explorer header)

| | Stop / shutdown | Live `NoBackdrop=1` (toggle OFF) |
|---|---|---|
| TAP | `UnadviseVisualTreeChange` | Remains active |
| Header (Zones 3+4) | `RestoreExplorerChrome(Full)` | `RestoreExplorerHostBarChrome` → `RestoreExplorerChrome(HostBarOnly)` |
| Full `RestoreExplorerChrome(Full)` | Yes | **No** |
| `g_disableHostBarPatching` | Temporarily during restore | `true` while OFF; cleared by `ExplorerCompat_OnRootBackdropPolicyChanged(TRUE)` and `ApplyExplorerHostBarChrome` before FullReplay |

Entry point: `ExplorerCompat_OnRootBackdropPolicyChanged(FALSE)` → `XamlTapSite::OnRootBackdropDisabled` → **`RestoreExplorerHostBarChrome`** (restores Zones 3+4, runs paint pump, **without** GDI undo/redraw). Win32 redraw happens later through **`ExplorerCompat_PostLiveDisableChromeRedraw`** (GDI undo + CHROME + SizeToggle). When enabled: `OnRootBackdropEnabled` → **`ApplyExplorerHostBarChrome`** (`ApplyExplorerChrome(FullReplay)`, prime, `CHROME_REDRAW`).

More details: [RootBackdropDisableSequence.md](../../GlassSettings/docs/RootBackdropDisableSequence.md), Explorer section.

## Important limitations and observations

### 1) Restoring the header after live OFF: first toggle works; repeated OFF fails

**Symptom:** after the **first** `NoBackdrop=OFF`, the header appears restored. After another ON→OFF toggle, restoration is partial again (middle row, inactive tabs, and bar backgrounds).

**Mechanism (confirmed by `RestoreHostBar` logs):**

| Cycle | `restoredByOriginal` | Restore path | Visual result |
|---|---:|---|---|
| First OFF | > 0 | `SetProperty(original IInspectable)` + `ClearProperty` + sync UI `ClearValue` | OK |
| Second OFF | 0 | `ClearProperty` + UI `ClearValue` only | Failure |

On the first patch, `TrySetHostBarBrushProperty` saves the theme brush in `g_hostBarOriginalInspectables` if `GetProperty` returns a handle. The COM references are released during restore. On a later patch, `GetProperty` on the VTC thread often returns **0** (the value comes from Style/Default, not Local), so no original value is captured. Restore then degrades to `ClearProperty`, which is insufficient for a complete theme reapply.

`ClearProperty` / `DependencyObject.ClearValue` are **not useless**: they work together with `restoredByOriginal` on the first cycle. The conclusion “ClearProperty never restores” is an artifact of the one-time capture.

**Code:** `XamlHostBarPatcherRestoreHostBar.cpp` (`RestoreHostBarPropertyPatches`), `XamlHostBarPatcherPatch.cpp` (`TrySetHostBarBrushProperty`). Internal API: `XamlHostBarPatcherPrivate.h`.

**Next step (not implemented):** pin originals for the process lifetime, or snapshot the effective brush through `GetPropertyValuesChain` on the UI queue when `oldValue==0`.

### 2) Avoid synchronous waits on the UI queue during Stop

The Island DispatcherQueue drains unreliably during Stop. Additional work must be **batched** or **fire-and-forget**; avoid repeated `WaitForSingleObject` calls for each property.

### 3) Avoid synchronous UI-queue calls during patching

Attempts to capture original values through synchronous marshaling to the UI queue during Add events degrade UX, causing noticeable delays or hangs while creating a window. Only fast operations are allowed during patching.

### 4) SWCA / DwmSetWindowAttribute(SystemBackdrop) on popup HWNDs

ExplorerCompat's host-bar/chrome code does not call `SetWindowCompositionAttribute` or `DwmSetWindowAttribute(DWMWA_SYSTEMBACKDROP_TYPE)` on a `PopupWindowSiteBridge` HWND for menus; the separate WinUI menu patcher has been removed.

## Diagnosing `explorer.exe` crashes (faulting module / stack)

To identify the **module and offset** for an access violation (including header menus / WinUI):

1. **Without a dump — Event Viewer:** `eventvwr.msc` → Windows Logs → **Application**. Find entries from *Application Error* / *Windows Error Reporting* for `explorer.exe`; the event usually lists *Faulting application name*, *Faulting module name*, and *Fault offset*.
2. **CrashGuard dump:** the platform writes minidumps for injected processes to `%LOCALAPPDATA%\\GlassPlatform\\Crashes\\{exe}.{pid}.dmp` (registry key `HKCU\\Software\\StanislavKa\\GlassPlatform\\Crashes`: `DumpFolder`; set `MiniDumpWithFullMemory=1` for a full dump — see `GlassCompat/Include/CrashGuard.h` and the root `README.md`). After reproducing the issue, open the `.dmp` in Visual Studio (**Open → File**) or WinDbg Preview; the exception report contains the call stack and faulting module.
3. **Live debugger:** attach Visual Studio to `explorer.exe`, enable breaking on unhandled exceptions, and reproduce the issue. The exception dialog shows the instruction pointer and stack; useful for one-off confirmation.
4. **Disable LocalDumps:** run the same script with `-Action Disable`.
