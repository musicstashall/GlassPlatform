# 14 · TaskbarCompat UI indicator and the limits of `DiagTaskbar`

In the “Processes” table (`InjectRuntimeModuleTable`), the “Task” cell uses two `InjectProcessMap` fields: `ModuleBits.Taskbar` and `DiagFlags.Taskbar`. When the module is loaded but the diagnostic flag is unset, the UI shows a warning-colored dot and the `Runtime_TaskbarIxdeNotActive` tooltip.

## What the flag actually indicates

| Field | Value | Confirmed meaning |
|---|---:|---|
| `ModuleBits.Taskbar` | `1` | `TaskbarCompat.dll` is loaded in the process |
| `DiagFlags.Taskbar` | `1` | Set when `TaskbarCompat_Initialize` completes, or republished by `GlassCompat` because the module is loaded |
| `DiagFlags.Taskbar` | `0` | The flag is not currently published; this alone does not establish whether TAP/`Advise` succeeded |

`DiagLifecycleTaskbar` aliases the same `DiagTaskbar` flag; it is not an independent `IXDE_OK`. `TaskbarCompat_Initialize` sets the flag after setup, and `GlassCompat::RepublishDiagFlagsFromLoadedModules` sets it when `TaskbarCompat` is loaded. Therefore, `DiagFlags.Taskbar == 1` **does not prove** that `AdviseVisualTreeChange` succeeded or that XAML patches were applied; `0` is not a definitive TAP failure signature either. `InjectProcessMap` has no separate IXDE/TAP success bit for this UI path.

The warning condition in `InjectRuntimeModuleTable` is `ModuleBits.Taskbar == 1` and `DiagFlags.Taskbar == 0`. It uses `ProcessStatusColors.Starting` (`#E6BE00`) and this tooltip:

> TaskbarCompat module loaded, but XAML VisualTree (IXDE) subsystem is not active — taskbar patches were not applied.

The tooltip describes a suspected cause, not a verified TAP state. A successful `RetryPendingSession` publishes the watcher and resumes patch timers, but does not change `DiagTaskbar`; a successful retry alone does not turn the dot green. `RowVisual.AppliedDiagFlags` triggers redraw when the flag actually changes.

## Related implementation

- `TaskbarCompat/xaml/XamlDiagInit.cpp` — IXDE scheduling and lifecycle setup.
- `TaskbarCompat/xaml/TaskbarTapSite.cpp` — active/pending TAP sessions, `Advise` retry, and cleanup; see [section 06](06-win11-xaml).
- `GlassSettings/Controls/InjectRuntimeModuleTable.xaml.cs` — warning condition for the Task cell.

Historical context: PR #39 · ← [10](10-unload) · → [11](11-tools)
