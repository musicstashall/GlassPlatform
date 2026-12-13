# PlatformPresenceService — Architecture

## Overview

`PlatformPresenceService` is the event-driven service that monitors Glass and OpenGlass state in GlassSettings. It provides one state snapshot to all UI pages and controls.

## Architecture

```
┌─────────────────────────────────────────────────────────┐
│                Native Layer (C++)                        │
│                                                         │
│  PlatformPresenceMonitor  ──writes──▶  Shared Memory    │
│  (bg thread, 300ms-5s poll)          (PresenceState)    │
│                                                         │
│  GlassPlatformTask queries:                             │
│  - IsGlassPlatformRunning (mutex)                       │
│  - GlassAutorunTaskExists (COM Task Scheduler)          │
│  - QueryInjectLifecycleUi (composite state)             │
│  - QueryGlassAutorunUiState (composite state)           │
│  - QueryGlassAutorunMode / QueryOrchestrationMode       │
└─────────────────────────────────────────────────────────┘
  Host writes a mapping for injected processes.
  GlassSettings buttons do not read this mapping.
                           │
                           ▼
┌─────────────────────────────────────────────────────────┐
│              PlatformPresenceService (C#)                │
│                                                         │
│  ┌──────────────┐    ┌──────────────────────────┐       │
│  │ Watcher STA  │◀───│ PresenceChanged /        │       │
│  │ 500 ms +     │    │ NotifyLifecycleChanged   │       │
│  │ direct poll  │    └──────────────────────────┘       │
│  └──────┬───────┘                                       │
│         ▼                                               │
│  ┌─────────────────────────────────────────────┐        │
│  │ NotifySubscribers(snap)                     │        │
│  │ → all Action<PresenceSnapshot> callbacks    │        │
│  │ → PresenceChanged event (back-compat)       │        │
│  └─────────────────────────────────────────────┘        │
└──────────────────────────┬──────────────────────────────┘
                           │ UI thread dispatch
                           ▼
┌─────────────────────────────────────────────────────────┐
│                   Consumers (UI)                        │
│                                                         │
│  PlatformSchedulerRow  — TaskExists, Refresh()          │
│  HomePage              — OpenGlassLine, GlassPlatformLine│
│  OpenGlassBorderPolicyCoordinator                       │
│  OpenGlassRootBackdropNoticeCoordinator                 │
│  OpenGlassUiPolicy                                      │
│  SwcaDwmBackdropNoticeCoordinator                       │
└─────────────────────────────────────────────────────────┘
```

## `PresenceSnapshot` fields

| Field | Type | Description |
|---|---|---|
| `Revision` | uint | Snapshot version (monotonically increasing) |
| `GlassState` | int | `PresenceUiState` for native architecture |
| `OpenGlassOrchestration` | int | `PresenceUiState` for OG |
| `OpenGlassPipelinePhase` | int | `PipelinePhase` (Idle/Starting/Active/Stopping) |
| `RootBackdropMode` | uint | 0=no backdrop, 1=pipeline, 2=default |
| `OpenGlassPipelineActive` | uint | 1 = backdrop pipeline active |
| `OpenGlassHostProcessRunning` | uint | 1 = OG host process is alive |
| `OpenGlassBackend` | int | `OpenGlassBackend` enum |
| `GlassAutorunState` | int | Native architecture (backward compatibility) |
| `InjectLifecycleUi` | int | Native architecture (backward compatibility) |
| `StopEventSignaled` | uint | 1 = Stop event signaled for native architecture |
| **Dual-architecture Glass** | | |
| `GlassTaskExistsX64` | uint | 1 = autorun task exists (x64) |
| `GlassTaskExistsX86` | uint | 1 = autorun task exists (x86) |
| `InjectLifecycleUiX64` | int | `InjectLifecycleUi` for x64 |
| `InjectLifecycleUiX86` | int | `InjectLifecycleUi` for x86 |
| `GlassAutorunStateX64` | int | `AutorunUiState` for x64 |
| `GlassAutorunStateX86` | int | `AutorunUiState` for x86 |
| `GlassAutorunModeX64` | int | `PlatformStartMode` for x64 (Automatic / Manual / Disabled) |
| `GlassAutorunModeX86` | int | `PlatformStartMode` for x86 |
| **OG x64 only** | | |
| `OgLegacyTaskExists` | uint | 1 = OG orchestration is installed (service or task) |
| `OgCurrentTaskExists` | uint | 1 = `OpenGlassOrchestration` is not `NoTask` |
| `OpenGlassMode` | int | `PlatformStartMode` for OG (service first, otherwise legacy task) |

Start-mode fields (`GlassAutorunModeX64/X86`, `OpenGlassMode`) are populated only by `BuildFallbackSnapshot()` — the snapshot GlassSettings builds itself; they are not in the host's shared memory. `SnapshotEquals()` compares them too, so changing mode notifies subscribers. Mode is independent of whether a component is running: `QueryTaskState(kind, arch)` returns `PlatformTaskState` (`TaskExists`, `Lifecycle`, `Autorun`, `Mode`), while `QueryTaskStateDirect` polls Task Scheduler / SCM directly (used by install gates and install/uninstall operations; mode uses a 1500 ms cache there).

## Event-driven model

### Subscribe / Unsubscribe

```csharp
// Subscribe — receives the current snapshot immediately and updates when it changes
PlatformPresenceService.Instance.Subscribe(snap =>
{
    // snap is the current state
    // Callback runs on the UI thread
});

// Unsubscribe
PlatformPresenceService.Instance.Unsubscribe(callback);
```

### `PresenceChanged` (backward compatibility)

```csharp
PlatformPresenceService.Instance.PresenceChanged += OnPresenceChanged;
```

Existing consumers continue to use `PresenceChanged`. The `Subscribe/Unsubscribe` pattern is available to new consumers.

## Watcher

The `PlatformPresence.Watcher` thread collects the Glass and OpenGlass button snapshot while GlassSettings is open. The host's shared memory is not the source for these fields: the DWM process cannot see dual-architecture Glass state.

1. **STA thread** — COM calls (Task Scheduler, SCM) stay on this thread.
2. **500 ms** interval or immediate wake (`PresenceChanged`, `NotifyLifecycleChanged`).
3. **Direct poll** — `BuildFallbackSnapshot()` (mutex, Task Scheduler, SCM, start mode). The entire task tree is not traversed on the UI thread.
4. **Change detection** — `SnapshotEquals()`; notify only on actual changes.
5. **NotifySubscribers** — callbacks and `PresenceChanged` are dispatched to UI through `DispatcherQueue.TryEnqueue`.

## Lifecycle

```
Attach(dispatcher)
    → RefreshSnapshot(forceNotify: true)
    → SyncFallbackPoll() — start fallback polling if needed

StartPresenceWatchAfterShellReady()
    → EnsurePresenceWait() — named wait thread
    → RefreshSnapshot(forceNotify: true, raiseEvent: true)

Subscribe(callback)     ← UI controls
Unsubscribe(callback)   ← UI controls on Unloaded

NotifyLifecycleChanged() ← after Glass Start/Stop
    → InvalidateOGCache() — expire cache while preserving last OG state
    → SignalWatcherRefresh()
    → RaisePresenceTimed() — update UI immediately, even if snapshot is unchanged (clear busy state)

Dispose()
    → Cancel all threads
    → Join with timeout
```

## Consumers

| Consumer | Reads | Method |
|---|---|---|
| `PlatformSchedulerRow.TaskExists` / `Refresh()` | `QueryTaskState(kind, arch)` → `PlatformTaskState` (`GlassTaskExistsX64/X86`, `OgLegacyTaskExists`, `OgCurrentTaskExists`, `OpenGlassOrchestration`, `InjectLifecycleUiX64/X86`, `GlassAutorunStateX64/X86`, `GlassAutorunModeX64/X86`, `OpenGlassMode`) | Snapshot |
| `PlatformSchedulerRow` install gate and install/uninstall operations | `QueryTaskStateDirect` (Task Scheduler / SCM directly) | Direct; operations run off the UI thread |
| `HomeStatusSummary.QueryGlassPlatformUi(arch)` | `InjectLifecycleUiX64/X86`, `GlassAutorunStateX64/X86`, `GlassAutorunModeX64/X86` | Snapshot |
| `HomeStatusSummary.OpenGlassLine()` / `GetOpenGlassStatus()` | `OpenGlassOrchestration`, `OpenGlassMode` | Snapshot |
| `OpenGlassBorderPolicyCoordinator` | `OpenGlassPipelineActive` | Snapshot |
| `RootBackdropModePolicy` | `RootBackdropMode` | Snapshot |

## Data flow

```
Glass x64 ─┐
Glass x86 ─┼─▶ BuildFallbackSnapshot() → _snapshot
OG        ─┘         ▲
                     │ wakes watcher
        PresenceChanged / NotifyLifecycleChanged

Host still writes its mapping (injected processes).
GlassSettings buttons read only _snapshot.
```

## Anti-patterns

- ❌ Do not call `GlassPlatformService.GlassAutorunTaskExists()` on the UI thread — use the snapshot.
- ❌ Do not call `OpenGlassHostService.QueryOpenGlassHostUiState()` on the UI thread — use the snapshot.
- ❌ Do not traverse the Task Scheduler tree on the UI thread or clear the last OG state on `InvalidateOGCache`; otherwise the OpenGlass button may appear gray while Glass is starting.
- ❌ Do not wait for schtasks, mutex, or Glass startup baseline on the UI thread.
- ❌ Do not build status from a direct mode poll on the UI thread — use `Mode` from `QueryTaskState` (snapshot). `QueryTaskStateDirect` is only for install gates and install/uninstall operations; mode there uses a 1500 ms cache.
- ❌ Do not subscribe twice without unsubscribing — `AddSubscriber()` uses reference counting.
- ✅ Use `Subscribe(cb)` for new consumers.
- ✅ Use `PresenceChanged` for backward compatibility.
