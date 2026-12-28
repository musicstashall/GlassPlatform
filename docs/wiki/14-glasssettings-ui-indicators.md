# 14 · TaskbarCompat and XAML VisualTree UI indicators

In the “Processes” table (`InjectRuntimeModuleTable`), the Taskbar module cell uses
`ModuleBits.Taskbar` to show that `TaskbarCompat.dll` is loaded. Its diagnostic
state is based on the separate `DiagFlags.TaskbarVisualTree` bit, which is set
only after `AdviseVisualTreeChange` succeeds and the TAP session is published.
The “XAML VisualTree” matrix row uses the same active-session bit. The
“Icon Effects” matrix row reports the icon-animation subsystem as its own
entry, published by `TaskbarIconAnimationRegistry`.

## What the flags indicate

| Field | Value | Confirmed meaning |
|---|---:|---|
| `ModuleBits.Taskbar` | `1` | `TaskbarCompat.dll` is loaded in the process |
| `DiagFlags.Taskbar` | `1` | TaskbarCompat initialization completed, or GlassCompat republished the flag because the module is loaded |
| `DiagFlags.TaskbarVisualTree` | `1` | Taskbar TAP successfully advised and published an active VisualTree session |
| `DiagFlags.TaskbarVisualTree` | `0` | No active Taskbar VisualTree session is currently confirmed |
| `DiagFlags.TaskbarIconEffects` | `1` | Icon-animation effects are enabled in settings and attached to at least one registered taskbar button |
| `DiagFlags.TaskbarIconEffects` | `0` | The icon-effect subsystem is disabled, stopped, or enabled but has no registered buttons yet |

`DiagLifecycleTaskbar` aliases `DiagTaskbar`; it describes TaskbarCompat module
initialization and is not an `IXDE_OK` signal. `DiagLifecycleTaskbarVisualTree`
is separate and indicates that the TAP session is starting. Therefore, a loaded
module without `DiagTaskbarVisualTree` is not rendered as a successful patch
session. The matrix shows `XAML VisualTree` as green only when the active bit is
set, yellow while its lifecycle bit is set, and absent otherwise.

`DiagLifecycleTaskbarIconEffects` mirrors `DiagTaskbarIconEffects` and marks the
“enabled, waiting for buttons” phase: the registry publishes green when any icon
effect (hover combo, attention pulse, or launch bounce) is enabled and at least
one `TaskListButton` is registered, yellow while effects are enabled but no
button has registered yet — for example, a session whose button Adds were still
deferred — and clears both bits when every effect is disabled or the module
stops. `TaskbarCompat_GetIconEffectsDiagState` exposes the same 0/1/2 state so
GlassCompat can republish it when the process map is rebuilt.

The Taskbar module cell uses `ProcessStatusColors.Starting` as a warning color
whenever the module is loaded but `DiagTaskbarVisualTree` is unset. Its tooltip is
intentionally cautious: an active session is not confirmed, so taskbar patches
may not be applied. This is a failure/degraded indicator, not proof of a
particular HRESULT or root cause.

A successful `Advise` — including on a fresh session created by session escape
after a failed cold-start `Advise` — publishes the active flag. A failed
`Advise` is never retried on the same session beyond a short burst: after a
confirmed `Unadvise`, the session is released and a fresh IXDE burst creates a
new one, up to a capped number of escape cycles; exhaustion is published as
inactive, so the module keeps its warning dot instead of showing a false
running state. If `Unadvise` cannot be confirmed, references are retained to
avoid releasing code that XAML may still call. See
[section 06](06-win11-xaml) for the recovery and teardown policy.

## Related implementation

- `TaskbarCompat/xaml/XamlDiagInit.cpp` — IXDE scheduling and lifecycle setup.
- `TaskbarCompat/xaml/TaskbarTapSite.cpp` — active/pending TAP sessions, session-escape budget, diagnostic publication, and cleanup.
- `TaskbarCompat/xaml/TaskbarIconAnimationRegistry.cpp` — icon-effect registration and `DiagTaskbarIconEffects` publication.
- `GlassShared/include/InjectProcessMap.h` and `GlassSettings/Services/NativeHostInterop.InjectMap.cs` — shared flag definitions.
- `GlassSettings/Controls/InjectRuntimeModuleTable.xaml.cs` — module warning and subsystem matrix rendering.

Historical context: [Windhawk Taskbar Styler reference](https://windhawk.net/mods/windows-11-taskbar-styler),
[source](https://github.com/ramensoftware/windhawk-mods/blob/main/mods/windows-11-taskbar-styler.wh.cpp#L11774-L11823),
and [issue #1192 (`E_UNEXPECTED`)](https://github.com/ramensoftware/windhawk-mods/issues/1192).
← [10](10-unload) · → [11](11-tools)
