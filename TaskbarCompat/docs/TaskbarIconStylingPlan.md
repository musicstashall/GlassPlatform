# Temporary plan: taskbar icon styling effects

**Status:** working plan for future analysis and implementation; not a product commitment. Keep this note out of the public wiki. Candidate 1 is implemented as an initial opt-in; runtime validation on Windows is still required. The idea catalogue is [ramensoftware/windows-11-taskbar-styling-guide](https://github.com/ramensoftware/windows-11-taskbar-styling-guide).

## Candidate effects

1. **One-shot hover bounce** — when the pointer enters a taskbar icon, its visual content performs one short, damped up-and-down bounce and settles. First implementation target.
2. **Idle hover breathing** — while the pointer remains over an icon, it gently and periodically rises/falls; stop smoothly when the pointer leaves.
3. **Attention pulse** — pulse or bounce a button a few times when its app requests attention, without replacing Windows' attention state indicator.
4. **Launch/restore bounce** — play a short damped bounce when an app launches, its taskbar button appears, or its window is restored/activated from the taskbar.
5. **Pointer-following magnification** — scale the hovered icon, optionally with a diminishing scale wave across neighbors (Dock-like). Higher layout/clipping/compatibility risk; evaluate separately.

## Shared implementation constraints

- Integrate with TaskbarCompat's existing XAML Diagnostics / TAP watcher; do not introduce a second Diagnostics consumer.
- Prefer transforming button content rather than the button/root HWND, so the hit-test target and taskbar window geometry remain unchanged.
- Handle button add/remove, setting changes, disable, and module shutdown; restore animation state and detach every event handler before watcher teardown/unload.
- Validate on supported Windows builds and DPI configurations, including interactions with native taskbar transitions and other XAML styling mods.
- Expose settings on GlassSettings' Taskbar page under the XAML **Icon appearance and behavior** spoiler; persist under `HKCU\Software\StanislavKa\GlassPlatform\Tray\Xaml` and reload TaskbarCompat through the existing XAML reload path.

## First effect scope

Candidate 1 is implemented as an opt-in one-shot hover bounce, disabled by default. It does not resize or reposition the taskbar window. The initial animation uses a conservative 5-DIP amplitude and 420-ms duration; verify hit testing, clipping, disable/reset behavior, and lifecycle safety on Windows before expanding the option set.
