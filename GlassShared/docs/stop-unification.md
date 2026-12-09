# Platform shutdown through `Shared::GlassStop`

This document describes the current shutdown architecture: who initiates it, where
residual module handling runs, and the safety constraints that apply. The unload
contract inside injected processes is documented in
[`GlassCompat/docs/GlassCompat-unload.md`](../../GlassCompat/docs/GlassCompat-unload.md);
its phases, timeouts, and `path=1/2/3` semantics are independent of this coordinator.

## Shutdown initiators

| Initiator | Entry point | Behavior | Source |
|---|---|---|---|
| **GlassSettings** (Stop button) | `GlassPlatformService.StopPlatformAndWait` | `NativeHostInterop.RequestPlatformStop` → coordinator (`Reason::User`); waits for the result and displays remaining holders | `GlassSettings/Core/Platform/GlassPlatformService.cs`, `Native/OpenGlassHostTask.cpp` |
| **GlassShellExt** (desktop menu) | `DesktopShellActions.ExecutePlatformToggle` | `Shared::GlassStop::Request(Reason::User)`; displays the result if holders remain | `GlassShellExt/DesktopShellActions.cpp` |
| **GlassSetup** (install/update) | `StopGlassPlatformImpl` | `GlassStop::Request(Installer, gracefulMs=15000, allowTaskStop)`; `IRegisteredTask::Stop` is used only if the host has not exited within the graceful wait | `GlassSetup/src/InstallSupport/GlassInstallHost.cpp` |
| **GlassUnins** (uninstall) | Same path with `Reason::Uninstaller` | Same behavior; before removing MSI, also checks that the task still exists | `GlassSetup/src/InstallSupport/GlassInstallRemoval.cpp` |
| **Manual Task Scheduler stop** or external `TerminateProcess` | — | Host terminates; injected processes detect this through the abandoned `GlassPlatform.HostAlive` mutex (see “Host termination”) | `GlassCompat/src/GlassCompat.cpp` |
| **LogViewer** | `UiMainWindow_ImplPlatform.cpp` | `GlassPlatformTask::SignalPlatformStop` is the only remaining direct `SetEvent`; it does not wait | `LogViewer/Ui/MainWindow/UiMainWindow_ImplPlatform.cpp` |
| **GlassCompat CrashGuard** | `SignalPlatformStopBothArch` | `GlassStop::Request(Reason::Crash, gracefulMs=0)`; signal-only behavior | `GlassCompat/src/CrashGuard.cpp` |
| **GlassCompat HostShellWatchdog** | — | `GlassStop::Request(Reason::Crash, gracefulMs=0)` for both architectures | `GlassCompat/src/HostShellWatchdog.cpp` |
| Platform host | `rundll32 GlassCompat.dll,Main /stop` | `GlassStop::Request(Reason::External)`: signal, `UnhookWinEvent`, then exit | `GlassCompat/src/EntryRundll.cpp` |
| **GlassSetup/GlassUnins residual wake** | `GlassSettings_UnlockerW /wakeResiduals [86]` | Sends `WM_NULL` to windows/threads in processes with GlassCompat; does not load or unload modules | `GlassSetup/src/InstallSupport/GlassInstallUnlock.cpp` |

There are two supported shutdown signals: `StopEvent` (graceful shutdown, with the
host performing its full unload) and the abandoned `HostAlive` mutex (the host was
terminated, so each process exits its own injected module). `IRegisteredTask::Stop`
is only the coordinator's fallback.

## Residual module release

No layer creates a new process. The four levels are:

| Level | Owner | Process | Action |
|---|---|---|---|
| 1 | GlassCompat GUI thread | Each injected process | On `StopEvent`, run `ExecuteShutdown` for peer modules, then `FreeLibraryAndExitThread` |
| 2 | Minimal watcher (`StartMinimalUnloadWatcher`) | Separate thread in the same process | For `path=2/3` (BlockList/Forbidden), wait for `StopEvent` / `UnloadRequest` / `HostAlive`, then use FLAET |
| 3 | Host (`ForceUnloadResiduals`) | Host process (the same `rundll32` + GlassCompat that ran `/start`) | `TryRemoteRequestShutdown` uses `CreateRemoteThread` **inside the target process** to call its own `GlassCompat_RequestShutdown` export; then a graceful sweep and window/thread wake |
| 4 | OS | — | When the host exits, user32 releases its per-process INCONTEXT-hook references; remaining processes finish their own unload |

Safety rules:

- **Never** call raw `FreeLibrary` in another process (R6/R7 policy). Only the OS
  releases the user32 reference when the process handles `UnhookWinEvent` or the
  hook-owning host exits.
- Residual handling asks the process to shut down gracefully and waits; it does not
  forcibly unload another process's module.
- The final result is known only **after** the host exits.
- An idle process may release its module minutes later; this is not by itself an
  error.

## Host termination

The platform contract is: **stopping the host signals every injected process**.
This also works when the host is terminated externally:

1. The host owns `Local\GlassPlatform.HostAlive.x64` (or the corresponding
   architecture mutex).
2. Each injected process waits in its GUI loop on `StopEvent`, `UnloadRequest`, and
   `HostAlive` through `WaitForMultipleObjects`.
3. If the host is terminated (Task Scheduler End, Task Manager, or crash), the
   mutex becomes abandoned and the wait returns `WAIT_ABANDONED_0`.
4. The process releases the mutex for the next waiter, runs `ExecuteShutdown`, and
   exits through `FreeLibraryAndExitThread`.
5. `path=2/3` processes use the same mutex in `StartMinimalUnloadWatcher` and FLAET.
6. After the hook-owning host process dies, the OS releases its INCONTEXT references;
   remaining processes complete their unload themselves.

A forcibly terminated host cannot run its own `UnhookWinEvent`, `host_broadcast`,
or `ForceUnloadResiduals`. That is expected: each peer process handles its own
shutdown, and the OS releases the hook owner's references on process exit.

`StartMinimalUnloadWatcher(1)` is also started when the GUI thread cannot be
created or initialized, so a process that received the DLL through global
INCONTEXT injection but no longer receives `WinEventProc` still has a liveness
wait.

### Waking residuals

`GlassSettings_UnlockerW /wakeResiduals [86]` is the implemented wake-up path
(W2). It sends `WM_NULL` to windows and threads in processes with GlassCompat but
does **not** call `LoadLibrary` or `FreeLibrary`. It is used by Setup/GlassUnins
when requested through `GlassStop::Options::wakeResiduals`. A persistent watchdog
task (W3) is not used; process-local `HostAlive` handling covers host termination
without adding a scheduled task that Setup/Unins would need to create and remove.

Helpers use only existing `GlassSettings.Native` code, not injected Glass modules.
They must not load our modules into foreign processes or call `FreeLibrary` there.
They exit on their own within the bounded helper lifetime.

## Coordinator API and sequence

The coordinator is in GlassShared and is statically linked into Setup, Unins,
ShellExt, and the GlassSettings Native host.

```cpp
namespace Shared::GlassStop
{
    enum class Reason : int
    {
        User = 0,
        Installer = 1,
        Uninstaller = 2,
        Crash = 3,
        External = 4,
        HostDead = 5,
    };

    struct Options
    {
        Reason reason = Reason::User;
        DWORD gracefulMs = kDefaultPlatformShutdownWaitMs;
        DWORD hostGoneMs = 5000;
        bool allowTaskStop = false;
        bool wakeResiduals = false;
        // No option for forcing FreeLibrary in another process: prohibited by R6/R7.
    };

    struct Result
    {
        bool hostGone = false;
        bool hostKilledByTask = false;
        unsigned residualProcesses = 0; // read-only InjectModuleScan result
        DWORD elapsedMs = 0;
        const wchar_t* failedPhase = L""; // "" | "dead_probe" | "signal" | "host" | "busy" | "already_stopped"
        unsigned residualPidCount = 0;
        DWORD residualPids[16]{};
    };

    Result Request(PlatformArch arch, const Options& options) noexcept;
    Result Request() noexcept; // Reason::User for the current architecture
    unsigned SnapshotResiduals(PlatformArch, DWORD* outPids, unsigned maxPids) noexcept;
    unsigned WakeResidualProcesses(PlatformArch, DWORD* outPids, unsigned maxPids) noexcept;
}
```

`Request` in `GlassShared/src/GlassStop.cpp` follows this sequence:

1. For `Reason::HostDead`, take a residual snapshot and, if `wakeResiduals` is set,
   wake residuals. Set `failedPhase="already_stopped"`; do not signal or stop a task.
2. If the platform is already stopped, set `hostGone=1` and
   `failedPhase="already_stopped"`, then snapshot residuals.
3. Call `SignalPlatformStop`, the only place that sets `StopEvent`. On failure,
   set `failedPhase="signal"`.
4. Call `TryBeginLifecycleBusy` and immediately `EndLifecycleBusy`; busy covers
   signaling only, not the wait.
5. If requested, wake residuals **before** waiting (the initiating process may
   exit along with its caller).
6. `WaitForPlatformStopped(gracefulMs)` and record `hostGone`.
7. If the host remains and `allowTaskStop` is set, call
   `StopOrphanAutorunTaskInstance`, then wait up to `hostGoneMs`.
8. Snapshot residuals (`CollectResiduals` → read-only `InjectModuleScan`); if
   requested, wake them and take another snapshot.
9. Call `RefreshInjectResidualSticky`; use `failedPhase="host"` if the host remains.

Invariants:

- Never call `FreeLibrary` in another process (R6/R7).
- Do not change unload phases or `path=1/2/3` semantics; see
  [`GlassCompat/docs/GlassCompat-unload.md`](../../GlassCompat/docs/GlassCompat-unload.md).
- `StopEvent` keeps its name and meaning for compatibility with already installed
  versions and manual `/stop`.
- `LifecycleBusy` is held only around signal publication, not throughout a wait.

Managed-code export:

```cpp
__declspec(dllexport) int WINAPI GlassSettings_RequestPlatformStop(int arch, int reason, int options);
```
