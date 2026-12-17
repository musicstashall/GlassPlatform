# 08 · Two-layer IPC, kernel objects, and binary sections (176 B / 108 B)

Modules run in separate processes and isolation levels (including `AppContainer`), so coordination uses two channels: centralized window messages in `GlassMessages.h` (`WM_APP + 0x201..0xD00`), and binary shared-memory sections plus named kernel objects (Event / Dead-Man Mutex / Named Pipe).

## Channel 1 · window messages

| Channel | Range | Purpose |
|---|---|---|
| WndCompat | `WM_APP + 0x201..0x227` | `WM_GLASS_ATTACH_ROOT`, non-blocking `WM_GLASS_DETACH_*`, `REAPPLY_ROOT/TASKBAR_BACKDROP`, `DWMCOLORIZATION_DISPATCH`, `FLYOUT_CLIENT_REFRESH` (`0x225`), `SWCA_TINT_ANIM` (`0x226` → timer `0x4751`), `SWCA_TITLEBAR_REASSERT` (`0x227`) |
| Explorer / Taskbar / UI | `WM_APP + 0x801..0xC05` | STA marshaling for XAML lifecycle: Explorer `0x801..0x80B`, Taskbar `0x901..0x907` (`IXDE_RETRY` `0x907` retries TAP/Advise), `GlassCompat Ensure` `0xB01..0xB06`, UICompat `0xC01..0xC05` |
| `WM_GLASS_ANIM_DETACH` | `WM_APP + 0xD00` | Safely detach the menu-animation subclass on its native UI thread |

## Channel 2 · kernel objects

| Object | Name | Purpose |
|---|---|---|
| `StopEvent.<arch>` | `GlassPlatform.StopEvent.{x64,x86}` | Global stop signal for GUI threads and `MinimalUnloadWatcher` in all injected processes |
| `HostShutdown.<arch>` | `GlassPlatform.HostShutdown.{x64,x86}` | H71/H58: host completed `UnhookWinEvent` + `WM_NULL` broadcast; protects against racing the OS pin |
| `HostAlive.<arch>` | `GlassPlatform.HostAlive.{x64,x86}` | **Dead-Man Mutex** (SDDL `WD+AC`): `WAIT_ABANDONED_0` immediately signals host death |
| `UnloadRequest.<pid>` | `Local\\GlassCompat.UnloadRequest.<pid>` | Targeted soft unload of modules in one process, requested by the GlassSettings monitor |
| `InjectMap` | `InjectMap.{x64,x86}` | Diagnostic map of `512 × 176 B` slots (seqlock) |
| `TrayXamlPolicy` | `TrayXamlPolicy.v4` | 108 B taskbar policy with DACL `WD+AC` for `AppContainer` |
| `GlassPlatform.Log` | `\\.\\pipe\\GlassPlatform.Log` | `GlassLogClient` logging pipe |

## `InjectProcessMap::Slot` layout (176 B)

`Local\\GlassPlatform.InjectMap.{x64,x86}` · 16 B header (`magic = 0x4D504947 'GIPM'`, `ver = 2`, `slotCount = 512`) → 90,128 B · `#pragma pack(push, 4)` · `sizeof(Slot) == 176`.

| Offset | Field | Size | Purpose |
|---|---|---:|---|
| `+0` | `seq` | 4 B | `LONG`, accessed via `std::atomic_ref`; lock-free seqlock: odd means a write is in progress |
| `+4` | `pid` | 4 B | Process ID |
| `+8` | `kind` | 1 B | Injection type |
| `+9` | `path` | 1 B | Load path (regular / CoreWindow / IXDE) |
| `+10` | `state` | 1 B | `Attached` / `Unloading` / `Dead` |
| `+11` | `reserved` | 1 B | — |
| `+12` | `moduleBits` | 4 B | `0x01` Compat · `0x02` Core · `0x04` WndCompat · `0x08` ExplorerCompat · `0x10` TaskbarCompat · `0x20` UICompat |
| `+16` | `unloadResult` | 4 B | `UnloadResult` flags |
| `+20` | `diagFlags` | 4 B | Diagnostic flags |
| `+24` | `diagLifecycle` | 4 B | Lifecycle state |
| `+28` | `subclassTotal` | 4 B | Active subclass count |
| `+32` | `subclassKindMask` | 8 B | Subclass-type mask |
| `+40` | `exeName[64]` | 128 B | Image name as `wchar_t[64]` |
| `+168` | `shutdownPhase` | 4 B | `ShutdownPhase 0..6` |
| `+172` | `reserved2` | 4 B | — |

The reader (`GlassSettings`) retries a slot read until the even `seq` values before and after the copy match. Native readers, including CrashGuard, use acquire loads for shared `seq` and `pid` fields so reads do not write to a `FILE_MAP_READ` view. Writes by the injected process are never blocked.

Source: [docs.html · section 08](https://glass-platform.ru/docs.html) · ← [07](07-appcontainer) · → [09](09-registry)
