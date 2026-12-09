# 10 · Deterministic `ExecuteShutdown()` unload (S0 + phases 1–6)

Unloading injected DLLs while UI threads are active is one of the architecture's most critical paths. Since September 2026, `GlassCompat::ExecuteShutdown()` uses event-based coordination (`PostMessage` + `WaitForSingleObject(INFINITE)`, never blocking `SendMessage`) and a strict teardown order: **S0 → UICompat → TaskbarCompat → ExplorerCompat → GlassCore → WndCompat → FreeLibrary + H71/H72 + FLAET**. It records `ShutdownPhase (1..6)` and `UnloadResult` in `InjectProcessMap`.

```mermaid
sequenceDiagram
  autonumber
  participant GH as GlassHost
  participant GC as GlassCompat
  participant UI as UICompat
  participant TB as TaskbarCompat
  participant EX as ExplorerCompat
  participant CO as GlassCore
  participant WN as WndCompat
  participant IM as InjectMap
  GH->>GC: StopEvent / UnloadRequest.<pid>
  Note over GC: S0 · Unloading · DiagLoader = false
  GC->>CO: GlassCore_BeginExplorerShellChromeRestore()
  GC->>IM: TrySetShutdownPhase(UiDetaching = 3)
  GC->>UI: WM_GLASS_UI_XAML_SHUTDOWN (0xC01)
  UI->>UI: COM drain obj == 0 + locks == 0
  UI-->>GC: ShutdownPhaseUiDone (4)
  GC->>TB: CANCEL_TIMERS (0x906) + XAML_SHUTDOWN (0x901)
  TB->>TB: ShutdownActiveWatcher<br/>active and pending TAP sessions
  TB->>TB: RestoreAllFills → Unadvise → Release
  TB->>TB: COM drain<br/>scheduled delays 0.5+1+1.5+2+2.5 s
  TB-->>GC: IsShutdownComplete, up to 1.5 s
  GC->>EX: XAML_SHUTDOWN (0x801) + CHROME_REDRAW (0x803)
  EX-->>GC: Unadvise / Restore during active S0
  GC->>IM: TrySetShutdownPhase(CoreDetaching = 1)
  GC->>CO: CallGlassCoreShutdown() + WM_GLASS_ANIM_DETACH (0xD00)
  CO->>CO: Hooks::Uninstall() → ModuleHandler::Shutdown() + IATRegistry::Shutdown()
  CO-->>GC: CoreDone (2)
  GC->>IM: TrySetShutdownPhase(WndDetaching = 5)
  GC->>WN: WM_GLASS_DETACH_* (0x202..0x224)
  WN->>WN: RemoveWindowSubclass on native thread
  WN-->>GC: WndDone (6), g_hookInstalled = false
  GC->>GC: ScanStaleCallbacksBeforeFree (H91)
  GC->>CO: FreeLibrary Core → Explorer → Taskbar → UI → Wnd
  GC->>IM: ReportUnloadResult(pid, flags)
  GC->>GH: Unhook + HostShutdown (H71 ≤ 30 s)
  GH->>GH: H72 PostThreadMessage(WM_NULL), inFlight == 0
  GH->>GH: FreeLibraryAndExitThread, refcount 2 → 1 → 0
```

## Phase order and rationale

| Phase | Module | Barrier / protection |
|---|---|---|
| **S0** | `explorer.exe`: `BeginExplorerShellChromeRestore()` | `explorerframe` `ExtendFrame/DWM` becomes passthrough while XAML surfaces remain active |
| 1–4 | `UICompat` (3 → 4) | `WM_GLASS_UI_XAML_SHUTDOWN` on STA IXDE; COM drain `obj == 0 && locks == 0` (≤ 5 s); `IsComplete` ≤ 1.5 s |
| 2 | `TaskbarCompat` | `CANCEL_TIMERS` + `XAML_SHUTDOWN`; active and pending TAP sessions run `RestoreAllFills` → `Unadvise` → `Release`, strictly **before** `ExplorerCompat` |
| 3 | `ExplorerCompat` | `XAML_SHUTDOWN` + `CHROME_REDRAW` on STA, before removing `GlassCore` |
| 4 | `GlassCore` (1 → 2) | `CallGlassCoreShutdown()` under SEH H54; `WM_GLASS_ANIM_DETACH` + `Wait(∞)`; `Hooks::Uninstall()` removes registered hooks; `IATRegistry::Shutdown()` releases trampoline pages |
| 5–6 | `WndCompat` (5 → 6) | `PostMessage(WM_GLASS_DETACH_*)` → `RemoveWindowSubclass` → `Wait(∞)` → `g_hookInstalled = false` |
| 6 | `FreeLibrary` + H71/H72 | H91 `ScanStaleCallbacksBeforeFree`, then `FreeLibrary` (Core → Explorer → Taskbar → UI → Wnd); H71 waits ≤ 30 s for early `HostShutdown`; H72 sends `PostThreadMessage(WM_NULL)` when `inFlight == 0` |

`ShutdownActiveWatcher` handles both active and pending TAP sessions. If the stash is being used by `SetSite`/retry, cleanup is left to the owning thread after its stop check. An empty `lParam` on a shutdown message does not prove that no pending stash existed.

After waiting up to 8 s for the IXDE install thread, `TaskbarCompat` drains COM. Five scheduled delays (`500 + 1000 + 1500 + 2000 + 2500 ms`) total 7.5 s with `PeekMessage` and `CoFreeUnusedLibraries`. Once `objectCount` and `serverLocks` reach zero, an additional 2-second idle/message pump and recheck run: the loop exits early if counts remain zero, and continues remaining rounds if they rebound. Therefore `~2.5 s` is not the total COM-drain duration.

**Cross-module dependency.** `CHROME_REDRAW` in `ExplorerCompat` is required **after** S0; otherwise Explorer may retain a frame artifact after XAML unload.

The website makes phases S0–6 clickable and describes actions and IPC, including the full return graph.

Source: [docs.html · section 10](https://glass-platform.ru/docs.html) · ← [09](09-registry) · → [11](11-tools)
