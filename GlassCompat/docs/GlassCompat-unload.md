# GlassCompat — unload contract (established)

**Reference:** `.claude/backups/2026-07-15_1017-glasscore-residual` + H58 (HostShutdown is required **only** for BlockList).
**Code:** `GlassCompat/src/GlassCompat.cpp`, `GlassCompat/src/EntryRundll.cpp`.
**Do not change** without an explicit request and runtime evidence of a regression.

## Reference-count model

| Step | Ref | Owner |
|---|---:|---|
| INCONTEXT injection | 1 | OS pin (`SetWinEventHook`) |
| GUI / MinimalUnloadWatcher: `GetModuleHandleEx` | 2 | Our pin |
| Host: `UnhookWinEvent` → deferred `FreeLibrary` | 1 | OS pin released |
| `FreeLibraryAndExitThread(our pin)` | 0 | Unloaded |

**Both** decrements are required. A single `FreeSelf` while the OS pin is alive leaves the DLL loaded (Unlocker can “easily remove” it).

## Two paths (different rules)

### Event-based shutdown coordination (2026-09)

The unload order was **fundamentally changed**: instead of blocking `SendMessage` / `SendMessageTimeout` (with timeouts and potential deadlocks), use non-blocking `PostMessage` plus named events and deterministic waits with `WaitForSingleObject(INFINITE)`.

**Key principle:** each thread removes its own subclasses.

#### Flow (path=1)

```
GlassCompat::ExecuteShutdown()
  │
  ├─ (explorer) GlassCore_BeginExplorerShellChromeRestore()  — S0: passthrough
  │    ExtendFrame/DWM until XAML CHROME_REDRAW (glass ON, policy still true)
  │
  ├─ TrySetShutdownPhase(ShutdownPhaseUiDetaching) → shared memory
  ├─ UICompat_Shutdown()  ← FIRST, before other XAML teardown (Unadvise XAML first)
  │    ├─ UICompat_StopXamlDiagnostics()
  │    │    ├─ UnhookSearchDeferIfAny()
  │    │    ├─ g_shutdownDone = true
  │    │    ├─ ShutdownActiveWatcher() → marshal WM_GLASS_UI_XAML_SHUTDOWN to UI thread
  │    │    ├─ g_ixdeStaMayExit = true (release STA IXDE thread)
  │    │    ├─ WaitForSingleObject(g_installThreadActive, 8s)
  │    │    ├─ WaitForSingleObject(g_objectCount==0 && g_serverLocks==0, 5s)  ← COM drain
  │    │    └─ return (safe: COM callbacks have completed)
  │    ├─ CoFreeUnusedLibraries()
  │    └─ return
  │
  ├─ TrySetShutdownPhase(ShutdownPhaseUiDone) → shared memory
  ├─ TaskbarCompat_Shutdown()  ← before ExplorerCompat: Unadvise/RestoreAll on tray STA
  │    │                          before RedrawWindow(Shell_TrayWnd) in ExplorerCompat_Shutdown
  │    ├─ TaskbarCompat_StopXamlDiagnostics()
  │    │    ├─ g_shutdownDone = true
  │    │    ├─ ShutdownActiveWatcher() → marshal WM_GLASS_TASKBAR_XAML_SHUTDOWN to STA
  │    │    │    ├─ active session (g_activeWatcher): RestoreAllFills + Unadvise + Release
  │    │    │    └─ abandoned session (g_pending* stash after failed Advise/SEH):
  │    │    │         same RunShutdownSession; “empty lParam” means no stash existed
  │    │    ├─ g_ixdeStaMayExit = true; drain g_installThreadActive (8s)
  │    │    └─ COM drain: PeekMessage pump + CoFreeUnusedLibraries,
  │    │         wait for objectCount==0 (~2.5 s, same model as UICompat)
  │    ├─ CoFreeUnusedLibraries()
  │    └─ return
  │
  ├─ ExplorerCompat_Shutdown()  — XAML Restore/Unadvise on STA before removing Core hooks
  │
  ├─ TrySetShutdownPhase(ShutdownPhaseCoreDetaching) → shared memory
  ├─ GlassCore_Shutdown()
  │    ├─ AnimationWorker::Shutdown()
  │    │    ├─ Count PopupIn entries with valid m_menuWindow
  │    │    ├─ PostMessage(WM_GLASS_ANIM_DETACH) → each m_menuWindow
  │    │    ├─ WaitForSingleObject(g_hAnimDetachDone, INFINITE)
  │    │    │    └─ GUI thread → SubclassProc → Detach() → atomic counter → SetEvent
  │    │    └─ localStorage.clear()  ← safe: subclasses are already removed
  │    ├─ Hooks::Uninstall()
  │    └─ return
  │
  ├─ TrySetShutdownPhase(ShutdownPhaseCoreDone) → shared memory
  ├─ TrySetShutdownPhase(ShutdownPhaseWndDetaching) → shared memory
  ├─ WndCompat_BeginShutdown()
  │    ├─ WinEventHook_Shutdown()
  │    │    ├─ g_hookInstalled = false  ← AFTER DetachAll (prevents re-subclass race)
  │    │    ├─ RestoreTrackedControlsWin32Chrome(ShutdownDetach)
  │    │    │    └─ Each *_DetachAll() → PostMessage(WM_GLASS_DETACH_*) → each window
  │    │    ├─ WaitForSingleObject(g_hDetachAllDone, INFINITE)
  │    │    │    └─ Each subclass proc → RemoveWindowSubclass → atomic counter → SetEvent
  │    │    ├─ Providers cleared, g_shutdownComplete = true
  │    │    └─ return
  │
  ├─ TrySetShutdownPhase(ShutdownPhaseWndDone) → shared memory
  └─ FreeLibrary sequence (safe: all subclasses and COM callbacks are removed)
```

Module order in `ExecuteShutdown` (see `GlassCompat/src/GlassCompat.cpp`): **UICompat → TaskbarCompat → ExplorerCompat → GlassCore → WndCompat**. The TaskbarCompat step was first recorded in this diagram on 12/12 (COM drain + stash of abandoned TAP sessions).

#### Prohibited

- `SendMessage` / `SendMessageTimeout` in the shutdown path — deadlock (GUI thread inside a GlassCore callback).
- Event-wait timeouts — `INFINITE` provides deterministic waits.
- Removing subclasses from another thread — each thread does this itself.
- Setting `g_hookInstalled=false` **before** DetachAll — race: WinEvent subclasses a new window after the snapshot is taken → stale WndProc → CFG crash.
- `FreeLibrary(UICompat)` **before** COM callbacks complete — callback enters unmapped UICompat → c0000005.

#### `ShutdownPhase` enum

```cpp
enum ShutdownPhase : uint32_t {
    ShutdownPhaseNone             = 0,
    ShutdownPhaseCoreDetaching    = 1,  // GlassCore is removing subclasses
    ShutdownPhaseCoreDone         = 2,  // GlassCore is safe to FreeLibrary
    ShutdownPhaseUiDetaching      = 3,  // UICompat is stopping COM callbacks
    ShutdownPhaseUiDone           = 4,  // UICompat is safe to FreeLibrary
    ShutdownPhaseWndDetaching     = 5,  // WndCompat is removing subclasses
    ShutdownPhaseWndDone          = 6,  // WndCompat is safe to FreeLibrary
    ShutdownPhaseCompatDone       = 7,  // ExecuteShutdown is FULLY complete
};
```

`TrySetShutdownPhase()` writes to shared memory for GlassSettings diagnostics and as a gate against blind `ForceUnloadGlassModules` (`CreateRemoteThread(FreeLibrary)` from unlock/uninstall). During phases 1–6, external unload is deferred; otherwise `FreeLibrary` could unmap the image under an executing thread (dump `ShellExperienceHost.exe.55548.dmp`, 2026-11-17: c0000005 in `WndCompat!std::thread::join+0x81`). Phase `CompatDone` is **not published** if `ExecuteShutdown` leaves any module loaded (stale callbacks or a live `Xxx_IsLogWorkerAlive` log worker); external code must not unload the remaining modules.

#### Related messages

- `WM_GLASS_ANIM_DETACH = WM_APP + 0xD00` — GlassCore animation shutdown.
- `WM_GLASS_DETACH_ROOT` — WndCompat Root subclass detach.
- `WM_GLASS_DETACH_EXPLORERROOT` — WndCompat ExplorerRoot subclass detach.
- `WM_GLASS_DETACH_TOOLTIP` — WndCompat Tooltip subclass detach.
- ... (and similarly for each `*_DetachAll`).

### path=1 — Normal GUI (`GlassGuiThreadProc`)

1. At GUI-thread startup, call `OpenEvent(HostShutdown)` **immediately** (as for BlockList) and retain the handle.
2. Run `ExecuteShutdown` (Core / Wnd / Explorer / Taskbar, in order).
3. **H71:** wait up to 30 seconds for an early `HostShutdown`; otherwise fast processes (`ollama.exe`) may call FreeSelf **before** the host's `UnhookWinEvent` → OS pin remains and there is no `DLL_PROCESS_DETACH`. **Do not** call `OpenEvent` after COMPLETE (H70 → `WAIT_FAILED`: the host has already closed the named event).
4. **H72:** `PostThreadMessage(WM_NULL)` to all process threads + wake WinEvent targets + `SleepEx` (no `DispatchMessage` — H68/H69). Otherwise FreeSelf can run with the OS pin still alive in idle processes (`ollama` / `igfxEM` / `NhNotif`): HostShutdown is already OK, but deferred FreeLibrary was not delivered. `conhost.exe` has been in BlockList since 2026-08 (path=2), not path=1.
5. `FreeSelfAndExitThread(hSelf, 1)` waits for `g_winEventCallbacksInFlight==0` **before FLAET** (wake + `SleepEx`, no `DispatchMessage`). Otherwise a deferred `WinEventProc` can run after Unhook in an unmapped image (`<Unloaded_GlassCompat>`, ShellHost/Adobe 08-18).

**Prohibited on path=1:** using `ReadHostPid()==0` as “success” instead of Unhook (H55/H56); EnumWindows storms; `DispatchMessage` after FreeLibrary of Core/Wnd; late `OpenEvent(HostShutdown)` after COMPLETE; `TerminateThread` on the GUI thread from `StartCwUnloadWatcher` (UAF in unloaded GlassCompat). The watcher only requests `ExecuteShutdown` + `WM_QUIT`/wake; FLAET is done by the GUI thread after `shutdownComplete`, or by the watcher **only** if `GlassCompat_GuiThreadId==0` and the module is still loaded.

**Do not confuse with H55:** waiting for HostShutdown **after** ExecuteShutdown using the **early** handle is OK; waiting instead of Unhook or with a false PID is not.

### path=2/3 — ProcessBlockList / Forbidden (`StartMinimalUnloadWatcher`)

No GUI / no `DoInitialize`. Only a pin and watcher.

1. `Wait(StopEvent)`.
2. **H58:** `Wait(HostShutdown)` (up to 30 seconds); otherwise FreeSelf can race ahead of Unhook and leave an OS pin in `svchost` / `msedgewebview2` / `FileCoAuth` / NVIDIA Overlay.
3. Brief message pump.
4. `FreeSelfAndExitThreadWithProbe(hMod, 2|3)`.

**HostShutdown:** required on paths 2/3; on path=1 use **H71** (open early + wait after COMPLETE), not H55/H56.

INCONTEXT still loads `GlassCompat.dll` into BlockList processes (including `taskhostw.exe`, `conhost.exe`, `msedgewebview2.exe`, `Adobe CEF Helper.exe`, and any exe whose name contains `cef helper`). Full injection (GlassCore / WndCompat / GUI) is **not** performed: only the pin + MinimalUnloadWatcher. `Initialize()` and `DoInitialize()` recheck BlockList; static WinEvent classification is not the only gate. On path=2, `DrainBeforeFreeSelf` runs before FreeSelf (at least 8 rounds: wake threads + **synchronous** `SendMessageTimeout(WM_NULL)` to top-level process windows + `SleepEx`, without `DispatchMessage`; for Adobe, deferred Unhook must remove `__ClientCallWinEventProc` before FLAET). CrashGuard (UEF/VEH) is **not** installed on paths 2/3 — system unhandled C++ EH (for example, an AccountHealth toast) is not caught or written to Glass dumps.

In Debug builds, `DllMain` ATTACH suppresses modal CRT abort()/assert dialogs (`_set_abort_behavior(0, _WRITE_ABORT_MSG)` + `_CrtSetReportMode(..., _CRTDBG_MODE_DEBUG)`) so reboot is not blocked inside BlockList processes. The message remains in OutputDebugString. The built-in BlockList is the `kBuiltInNames` array in `ProcessBlockList.h`; GlassSettings reads it through Native, with no duplicate list.

## Host (`EntryRundll::Main` → `done:`)

1. `UnhookWinEvent` (foreground + global).
2. `SendNotifyMessageW(HWND_BROADCAST, WM_NULL)` — kick deferred FreeLibrary.
3. `SignalHostShutdownComplete()` — **immediately after Unhook + broadcast** (path=1 / BlockList).
4. Cleanup presence / `ClearHostPid` / StopEvent.
5. **H71:** do not call `CloseHostShutdownEvent` on normal `done`; the named event lives until the host process exits.

Do not move `SignalHostShutdownComplete()` back to “after all cleanup” without a reason — watchers would wait longer and race FreeSelf again.

## What has already broken unload (do not repeat)

| Mistake | Symptom |
|---|---|
| Move `Engine::Initialize` out of `DllMain` + SEH (H53) | Full initialization after AV → `GlassCore_Shutdown` hang → no FreeSelf → Compat remains in many processes |
| Use `HostShutdown` on path=1 **instead of** Unhook / skip wait when `ReadHostPid()==0` (H55/H56) | False “success”, races |
| FreeSelf on path=1 **before** HostShutdown in fast processes (`ollama.exe`) | OS pin remains; no Compat DETACH (H70) |
| Call `OpenEvent(HostShutdown)` on path=1 **after** COMPLETE (H70) | `WAIT_FAILED`, FreeSelf with OS pin in conhost/services; open early (H71) |
| FreeSelf on path=1 immediately after HostShutdown without waking other threads | OS pin remains in idle GUI processes (H71 OK, no DETACH); H72 is required |
| FLAET on path=1 without draining `g_winEventCallbacksInFlight` | AV `<Unloaded_GlassCompat>` (ShellHost / Adobe CEF Helper) |
| `DispatchMessage` in MinimalUnloadWatcher on path=2 before FreeSelf | User callback into unmapped GlassCompat (Adobe CEF Helper) |
| FreeSelf on path=2 immediately when `inFlight==0`, without minimum wake rounds | KiUserCallbackDispatcher enters unmapped GlassCompat (Adobe CEF Helper) |
| FLAET on path=2 before deferred Unhook on UI threads | `__ClientCallWinEventProc` during CreateWindowEx after unload (Adobe 08-18) |
| Wake WinEvent callback threads between drain and FLAET | Wakes threads that call WinEvent after unmap (Adobe CEF Helper) |
| BlockList only in static WinEvent classification | `Initialize()` / `DoInitialize()` still load GlassCore; a second check is required |
| `TerminateThread(GUI)` in `StartCwUnloadWatcher` | Same UAF: watcher unmaps the DLL under a live GUI/WinEvent thread |
| Revert H58 on path=2 | BlockList processes retain Compat after Stop |
| Set `g_hookInstalled=false` **before** DetachAll in WinEventHook_Shutdown | Another WinEvent subclasses a window after the snapshot → stale WndProc → `FAST_FAIL_GUARD_ICALL_CHECK_FAILURE` in CTray::_MessageLoop (Explorer.exe) |
| UICompat: no COM drain before FreeLibrary | COM callback references unloaded UICompat.dll → `c0000005` Access Violation in ShellHost.exe |
| TaskbarCompat: VTC watcher not counted in `g_objectCount` + `g_shutdownDone` forced `DllCanUnloadNow=S_OK` | XAML LVT retains callback to watcher → after FreeLibrary/residual reclaim, `AddElementToLVT` reads a vtable in `<Unloaded_TaskbarCompat.dll>` → `c0000005` in explorer.exe (dump 11524, 2026-11-25). Fix: count watcher in `g_objectCount`, honest `DllCanUnloadNow`, `anyModuleKept` when residual is STILL LOADED |
| ExplorerCompat/UICompat: VTC watcher not counted in `g_objectCount`, while `g_shutdownDone` forced `DllCanUnloadNow=S_OK` | XAML LVT could retain callback to watcher after Stop → residual reclaim/external ForceUnload unmapped the image under a live vtable. Fix: include watcher in COM count, honest `DllCanUnloadNow`, `anyModuleKept` when residual is STILL LOADED |
| Free a Toolhelp zombie GlassCore without full teardown (H60/H61) | Core unloads, then AV `<unknown>` / HWiNFO hang |

## HWiNFO (related Core bug; do not break Compat)

HWiNFO often has **multiple** `HWiNFO64.exe` processes (UI + sensors/helper). INCONTEXT loads GlassCompat into **each**. Stop must unload both independently (each has its own GUI thread / FreeSelf).

AV in `DllMain` / `Engine::Initialize` → `LoadLibrary(GlassCore)` returns NULL while the Toolhelp image is still present. **Do not** call `FreeLibrary` by Toolhelp base without a teardown proven safe; see H60/H61. A residual Core module is tolerable until the AV is fixed; do not change Compat unload.

## Loader subsystem (module load/unload diagnostics)

The Loader subsystem tracks the lifecycle of peer modules (GlassCore, WndCompat, ExplorerCompat, TaskbarCompat, UICompat) through shared memory.

### Diagnostic bits

| Bit | Type | Meaning |
|---|---|---|
| `DiagLoader` (1u << 8) | `DiagFlags` | Modules loaded (Running) |
| `DiagLifecycleLoader` (1u << 8) | `DiagLifecycle` | Module-loading phase (Starting) |

### Lifecycle diagram

```
DoInitialize() BEGIN
  └─ TrySetDiagLifecycle(DiagLifecycleLoader, true)   → Starting (yellow)
  └─ LoadLibrary(Core, Wnd, Explorer, Taskbar, UICompat)
DoInitialize() COMPLETE
  └─ TrySetDiagFlag(DiagLoader, true)                  → Running (green)
  └─ TrySetDiagLifecycle(DiagLifecycleLoader, false)

ExecuteShutdown() BEGIN
  └─ TrySetDiagFlag(DiagLoader, false)                 → Stopping (gray via isProcessStopping)
  └─ FreeLibrary sequence
  └─ TryClearPid()                                     → removed from list
```

**Important:** the Loader lifecycle bit is set **only** during loading (`DoInitialize`). It is **not** set during unload (`ExecuteShutdown`); the UI uses `isProcessStopping` (state == Unloading) to show gray, avoiding a yellow dot during unload.

### UICompat COM lifecycle

UICompat uses COM objects (IXDE, TAP, visual-tree watcher) with callbacks in XAML processes (`ShellHost.exe`, `StartMenuExperienceHost`). On unload:

1. `UICompat_Shutdown()` → `UICompat_StopXamlDiagnostics()`.
2. `ShutdownActiveWatcher()` marshals shutdown to the UI thread through `SendMessageTimeoutW`.
3. **COM drain:** wait for `g_objectCount==0 && g_serverLocks==0` (up to 5 s). `g_objectCount` includes TAP and the VTC watcher; this is critical. Otherwise `FreeLibrary(UICompat.dll)` can unmap the DLL while a COM callback still references its code.
4. `CoFreeUnusedLibraries()` lets COM unload the DLL if `DllCanUnloadNow()==S_OK`.

**Without COM drain:** `c0000005` Access Violation in ShellHost.exe (`<Unloaded_UICompat.dll>+0x11eae2`).

### TaskbarCompat COM lifecycle

The same path as UICompat (TAP + visual-tree watcher with callbacks on the tray STA), plus two facts from the 12/12 incident (explorer PID 9608):

1. `TaskbarCompat_Shutdown()` → `TaskbarCompat_StopXamlDiagnostics()`; marshal shutdown to the STA (`SendMessageTimeoutW`, 15+30 s). `ShutdownActiveWatcher` cleans up both the active session and an abandoned `g_pending*` entry (a stashed failed SetSite/TAP session: `RestoreAllFills` already ran in the walk event, but `Advise` failed, leaving registry patches with no active session). `Unadvise` is defensive (return value is not critical); `Release` runs at the end of `RunShutdownSession`.
2. **COM drain** (since 12/12): `CoFreeUnusedLibraries` + a `PeekMessage` pump until `objectCount==0` (~2.5 s); objects are counted through `AddRef`/`Release` transitions. Before this fix, only UICompat had a drain: `FreeLibrary` was cancelled for an orphaned COM object in `TryDropIxdeResidualModule` (“freeing blocked: objectCount=1”), leaving TaskbarCompat loaded in explorer after platform Stop (evidence: “DLL already loaded”; reloading then injected into explorer).

Stop-log marker indicating that the TAP session was never published (patches may remain):

- Original log: `WM_GLASS_TASKBAR_XAML_SHUTDOWN: пустой lParam, Taskbar TAP отсутствует` — “empty lParam; Taskbar TAP is absent”.
- Original log: `Shutdown: nothing to stop` — no active session to stop.

### Source files

| File | Functionality |
|---|---|
| `GlassShared/include/InjectProcessMap.h` | `DiagLoader`, `DiagLifecycleLoader` (bit 8) |
| `GlassCompat/src/GlassCompat.cpp` | `DoInitialize()`, `ExecuteShutdown()`, `RepublishDiagFlagsFromLoadedModules()`, `ClearDiagFlagsInMap()` |
| `UICompat/xaml/XamlDiagInit.cpp` | `UICompat_StopXamlDiagnostics()`, COM drain (`g_objectCount` / `g_serverLocks`) |
| `UICompat/xaml/UiTapSite.cpp` | `ShutdownActiveWatcher()`, marshal shutdown to UI thread |
| `UICompat/xaml/DllGetClassObject.cpp` | `DllCanUnloadNow()`, `g_objectCount` / `g_serverLocks` / `g_shutdownDone` |
| `TaskbarCompat/xaml/XamlDiagInit.cpp` | `TaskbarCompat_StopXamlDiagnostics()`, COM drain (12/12) |
| `TaskbarCompat/xaml/TaskbarTapSite.cpp` | `ShutdownActiveWatcher()`, `g_pending*` stash, `RetryPendingSession` (TAP/Advise self-healing) |
| `GlassSettings/Services/NativeHostInterop.InjectMap.cs` | `InjectDiagFlags.Loader`, `InjectDiagLifecycle.Loader` |
| `GlassSettings/Controls/InjectRuntimeModuleTable.xaml.cs` | `("Loader", DiagLoader, Compat)` row in `DiagMatrixRows` |

## Verification after unload changes

- path=1: `path1 wait HostShutdown` `value1=0` / `value2=1`, then `path1 wake deferred unload`, then `FreeSelf` and `GlassCompat DLL_PROCESS_DETACH` (including ollama/conhost/igfxEM/NhNotif).
- path=2: `BlockList wait HostShutdown` appears before FreeSelf, followed by DETACH; after Stop, Compat is absent from BlockList processes.

## Related objects

- `GlassPlatform.StopEvent` — signals GUI / watcher exit.
- `GlassPlatform.HostShutdown` — “host Unhook completed” (path=1 H71 + paths 2/3).
- `GlassPlatform.HostAlive.<arch>` — **dead-man switch**. A mutex with DACL `WD+AC` that the host owns for its entire lifetime and **never** releases; host-thread death abandons it. In an injected process, any successful acquisition (`WAIT_OBJECT_0` or `WAIT_ABANDONED_0`) means the host is dead. Immediately call `ReleaseMutex` after acquiring it so other waiting processes also receive the signal. Needed when `StopEvent` never arrives: `TerminateProcess` from Task Scheduler (battery transition, End task) or host crash. **This does not change unload order:** it is only an additional, earlier reason to stop waiting. Path=1 still waits for `HostShutdown` after `ExecuteShutdown` (H71); paths 2/3 wait after `StopEvent` (H58). If host death is confirmed, the wait ends immediately instead of timing out after 30 seconds; the final state is unchanged.
- `Local\\GlassHostPid` — do not use as a substitute for HostShutdown on path=1.
- `Local\\GlassPlatform.InjectMap.x64` / `.x86` — **diagnostics only** for GlassSettings (PID/kind/modules/diag/subclass). Not an unload barrier: do not wait on the map in FreeSelf / path=1 or change HostShutdown order for it. Legacy `Local\\GlassPlatform.InjectMap` is read-only fallback.
- `Local\\GlassCompat.UnloadRequest.<pid>` — per-PID request from the monitor. **Not** a replacement for global `StopEvent`. Semantics: Alive + host alive (path=1) → `ExecuteShutdown` modules, **without** Compat `FreeSelf` while the INCONTEXT hook is alive; paths 2/3 → FreeSelf as after Stop; residual / HostShutdown already signaled → teardown + FreeSelf while GUI/watcher is alive. Do not change path=1/2/3 order during a **global** stop.

## Diagnostics

Diagnostics use the platform's standard log (`GlassLogClient` → shared log, `DebugLog` output); there is no separate unload-instrumentation channel. When modules unload unreliably and GlassCompat remains loaded, inspect:

- **Refcounts and pins.** Inside a process, `Shared::ModuleRef::RemoteMask(pid)` shows which of our modules remain mapped (`bit0` is `GlassCompat`). A remaining `mask==1` after `ExecuteShutdown` is normal: it is the INCONTEXT reference from `SetWinEventHook`, released only by the OS after the process handles `UnhookWinEvent`. The module must not be unloaded then, and external `FreeLibrary` is never called based on this reference alone.
- **Stale callbacks.** Before `FreeLibrary` of peer modules, `ExecuteShutdown` scans process windows (`ScanStaleCallbacksBeforeFree`). If callbacks into a module being unloaded remain, `[Shutdown] <module> kept: stale callbacks in %u windows` reports the number of affected windows. Unload is deferred rather than forced.
- **Residual sweep** (`ForceUnloadResiduals` → `SweepCompatLeftoversOnce`): for a candidate with `mask==1` (Compat only) that is not marked `Alive` in the injection map, request graceful shutdown and “nudge” windows/threads, waiting 0.6 s. If it remains, leave the module loaded until the process exits.

Unload policy (the rest follows from this):

- The platform **never calls** raw `FreeLibrary` / `CreateRemoteThread(FreeLibrary)` in foreign processes. The INCONTEXT hook reference cannot be removed externally: an external `FreeLibrary` is a use-after-unmap because user32 still holds a pointer to our code (the crash happens after unmapping). Therefore, residual sweep uses only graceful shutdown; `os_refs=1` is normal, not an error.
- Exclude a process from trust by **blocking its load**, not its initialization: the `DLL_PROCESS_ATTACH` gate (`GlassCompat/DllMain.cpp`) reads `%LOCALAPPDATA%\\GlassPlatform\\attach-gate.txt`; on denial, `DllMain` returns `FALSE`. Configure through host environment variables `GLASS_ATTACH_GATE` (`deny` by default, `allow` for trusted processes only, `0` / `off` to disable), `GLASS_ATTACH_GATE_EXTRA` (semicolon-separated list), and registry `HKCU\\Software\\StanislavKa\\GlassPlatform\\BlockList` / `AttachList`. GlassSettings shows denied processes as “rejected”: `DllMain` writes the injection-map slot itself (the `ModuleCompat` bit), because execution never reaches `Initialize`. Publish a slot on every denial: the host creates and clears the map on startup, so publishing only once per process would make rejected processes invisible after a platform restart. Additionally, at startup the host (`RepublishCachedAttachDenials`) republishes slots from `Local\\GlassCompatGateDeny_<pid>` markers; otherwise a “quiet” process into which user32 no longer tries to load the DLL would disappear from the list until another event occurs in it.
