# 14 · TaskbarCompat and XAML VisualTree UI indicators

In the “Processes” table (`InjectRuntimeModuleTable`), the Taskbar module cell uses
`ModuleBits.Taskbar` to show that `TaskbarCompat.dll` is loaded. Its diagnostic
state is based on the separate `DiagFlags.TaskbarVisualTree` bit, which is set
only after `AdviseVisualTreeChange` succeeds and the TAP session is published.
The “XAML VisualTree” matrix row uses the same active-session bit.

## What the flags indicate

| Field | Value | Confirmed meaning |
|---|---:|---|
| `ModuleBits.Taskbar` | `1` | `TaskbarCompat.dll` is loaded in the process |
| `DiagFlags.Taskbar` | `1` | TaskbarCompat initialization completed, or GlassCompat republished the flag because the module is loaded |
| `DiagFlags.TaskbarVisualTree` | `1` | Taskbar TAP successfully advised and published an active VisualTree session |
| `DiagFlags.TaskbarVisualTree` | `0` | No active Taskbar VisualTree session is currently confirmed |

`DiagLifecycleTaskbar` aliases `DiagTaskbar`; it describes TaskbarCompat module
initialization and is not an `IXDE_OK` signal. `DiagLifecycleTaskbarVisualTree`
is separate and indicates that the TAP session is starting. Therefore, a loaded
module without `DiagTaskbarVisualTree` is not rendered as a successful patch
session. The matrix shows `XAML VisualTree` as green only when the active bit is
set, yellow while its lifecycle bit is set, and absent otherwise.

The Taskbar module cell uses `ProcessStatusColors.Starting` as a warning color
whenever the module is loaded but `DiagTaskbarVisualTree` is unset. Its tooltip is
intentionally cautious: an active session is not confirmed, so taskbar patches
may not be applied. This is a failure/degraded indicator, not proof of a
particular HRESULT or root cause.

A successful initial `Advise` or `RetryPendingSession` publishes the active flag.
Failed `Advise` attempts leave the session inactive. Timer retries are limited to
five delayed attempts and continue only when `Unadvise` succeeded; if `Unadvise`
fails, references are retained to avoid releasing code that XAML may still call.
See [section 06](06-win11-xaml) for the retry and teardown policy.

## Related implementation

- `TaskbarCompat/xaml/XamlDiagInit.cpp` — IXDE scheduling and lifecycle setup.
- `TaskbarCompat/xaml/TaskbarTapSite.cpp` — active/pending TAP sessions, retry budget, diagnostic publication, and cleanup.
- `GlassShared/include/InjectProcessMap.h` and `GlassSettings/Services/NativeHostInterop.InjectMap.cs` — shared flag definitions.
- `GlassSettings/Controls/InjectRuntimeModuleTable.xaml.cs` — module warning and subsystem matrix rendering.

Historical context: [Windhawk Taskbar Styler reference](https://windhawk.net/mods/windows-11-taskbar-styler),
[source](https://github.com/ramensoftware/windhawk-mods/blob/main/mods/windows-11-taskbar-styler.wh.cpp#L11774-L11823),
and [issue #1192 (`E_UNEXPECTED`)](https://github.com/ramensoftware/windhawk-mods/issues/1192).
← [10](10-unload) · → [11](11-tools)
