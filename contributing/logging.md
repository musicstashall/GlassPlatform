# Logging

**Related code:** `GlassShared/include/DebugLog.h`, `LogViewer/`

## Logging

Defined in `GlassShared/include/DebugLog.h`. In Release builds, all calls are
empty inline functions (zero-cost). Enabled in Debug with
`#define GLASS_ENABLE_LOGGING`.

### Message levels

| Constant | Value | When to use |
|---|---:|---|
| `DBG_NORMAL` | 0 | Normal informational flow (calls, state) |
| `DBG_IMPORTANT` | 1 | Important events: initialization, shutdown, attach/detach |
| `DBG_WARNING` | 2 | Abnormal situations that are not errors |
| `DBG_ERROR` | 3 | Errors after which work continues |
| `DBG_CRITICAL` | 4 | Critical failures that prevent further work |

### Signatures

```cpp
// With an explicit level:
DebugLog(DBG_WARNING, L"[WndCompat][ComboLBox] unexpected index: %d", index);

// Without a level — DBG_NORMAL is used:
DebugLog(L"[GlassCore][IATRegistry] Register: slot=0x%p", slot);
```

### Routing

- **LogViewer.exe** (`GLASS_LOG_SERVER`): `GlassLogServer` accepts connections and
  displays them in the UI.
- **Injected modules:** `GlassLogClient` (background thread, queue) → named pipe
  `\\.\pipe\GlassPlatform.Log` → LogViewer.
- **After modules unload:** use only `OutputDebugStringW` (the server may already
  have stopped):

```cpp
OutputDebugStringW(L"[WndCompat] diagnostics after shutdown\n");
```

Tag format: `[Module][Subsystem]`, for example `[GlassCore][ComboLBox]`,
`[WndCompat][Root]`.

### Shutdown (`GlassLogClient::Stop`)

`Stop()` waits for the worker with a **bounded** budget (~500 ms, calling
`CancelSynchronousIo` on the worker handle between polls), not an unbounded `join()`:
the worker may be blocked in `WriteFile`/`CreateFile` on the pipe and does not read
the `m_running` flag. It returns:

- `true` — the worker exited (usually after `join()`); the module can be unloaded.
- `false` — the worker is still alive: `Stop()` detached it, so unloading must be
deferred.

While the worker is alive, its `WorkerThreadProc` executes inside the module image;
`FreeLibrary` would unmap the code beneath it (dump
`ShellExperienceHost.exe.55548.dmp`, 2026-11-17: c0000005 in
`WndCompat!std::thread::join`). Therefore:

- modules export `Xxx_IsLogWorkerAlive` (a wrapper around `IsWorkerAlive()`);
- `GlassCompat::ExecuteShutdown` does not call `FreeLibrary` while the export
  returns `TRUE` (same approach as stale callbacks H91);
- `GlassCompat::FreeSelfAndExitThread` likewise does not unload itself;
- blind `ForceUnloadGlassModules` (unlock/uninstall) is deferred while the
  `InjectProcessMap` shutdown phase is neither `None` nor `CompatDone`.

The logger destructor and CRT teardown still only call `detach()` (`join` in
`DllMain`/CRT would deadlock/abort). In Release, `StopImpl` is empty: there is no
logging worker there.

### Log-level colors in LogViewer

The level constants match `DBG_NORMAL` … `DBG_CRITICAL` in the table above. The log
list text color and the fill colors of the **N / I / W / E / C** filter squares in
the middle toolbar use the same RGB values, from the single source
`LogViewer\LogViewerLevelColors.h` (list drawing: `UiMainWindow.cpp`).
