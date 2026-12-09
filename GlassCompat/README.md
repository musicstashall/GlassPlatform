# GlassCompat

**Related code:** `GlassCompat/`

### GlassCompat — dual operating modes

**Host mode** (inside `Rundll32.exe`):
- `EntryRundll.cpp::Main()` creates `InstanceMutex`, `StopEvent`, and `GlassHostPid`.
- Installs the global `SetWinEventHook(WINEVENT_INCONTEXT)`.
- Starts `GlassLogServer` (the logging server).
- Waits for `/stop` or closure through `AttachConsole`.

**Injected mode** (inside GUI processes):
- `DllMain` → `GlassCompat_WinEventProc` is registered as an OS WinEvent callback.
- `DoInitialize()` → `GlassGuiThreadProc` runs on a separate thread.
- Blocked processes (from `ProcessBlockList`) get an unload-watcher thread: it waits for `StopEvent`, then calls `FreeLibraryAndExitThread`.
- Unblocked processes: `GlassGuiThread` loads GlassCore + WndCompat, waits for `StopEvent`, then unloads them.

### GlassCompat — important details

- `s_shouldSkip` is evaluated once using `std::call_once`; it is `true` for processes in `ProcessBlockList` or for the host process.
- Blocked processes receive an unload-watcher thread using `GetModuleHandleExW` + `FreeLibraryAndExitThread`.
- **Unload contract (do not break):** [docs/GlassCompat-unload.md](docs/GlassCompat-unload.md) — path=1 does not wait for HostShutdown; paths 2/3 do (H58).
- **Load gate (R7).** `DllMain` decides whether to load the module into a process: the built-in deny list (`ProcessBlockList` + applications that have crashed in a foreign stack), then `GateIsAlwaysTrusted` (host, `explorer.exe`, shell hosts), then `%LOCALAPPDATA%\\GlassPlatform\\attach-gate.txt` with fail-closed behavior. A denial is cached per process using mutex `GlassCompatGateDeny_<pid>`, so repeated `LoadLibrary` calls from user32 do not reevaluate it. A “rejected” slot is published on every denial and republished at host startup (`RepublishCachedAttachDenials`) from denial markers because the injection map exists for only one platform session. The denial path does not write a log (R12i).
- **Rejected processes.** A gate denial writes an injection-map slot with the `ModuleCompat` bit, so excluded processes appear as “rejected” in GlassSettings.

## Documentation

| Topic | Document |
|---|---|
| Unload (path=1 vs. BlockList) | [docs/GlassCompat-unload.md](docs/GlassCompat-unload.md) |
| Platform architecture | [ARCHITECTURE.md](../ARCHITECTURE.md) |
| PlatformPresenceService | [GlassSettings/docs/PlatformPresenceService-architecture.md](../GlassSettings/docs/PlatformPresenceService-architecture.md) |

- `ReadHostPid()` / `WriteHostPid()` — operate on `Local\\GlassHostPid`; `s_hostPidMapping` retains the handle for the host's entire lifetime.
- `GlassLogClient` — in Debug builds, starts in every injected process. `Stop()` is called before `FreeLibraryAndExitThread`; `EnsureConnected` checks `m_running` in its retry loop.
