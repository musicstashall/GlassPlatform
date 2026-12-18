# Temporary plan: taskbar icon styling effects

**Status:** working plan for future analysis and implementation; not a product commitment. Candidates 1–5 are implemented in the GlassSettings taskbar icon appearance section; runtime validation on Windows is still required. The idea catalogue is [ramensoftware/windows-11-taskbar-styling-guide](https://github.com/ramensoftware/windows-11-taskbar-styling-guide).

## Candidate effects

1. **One-shot hover bounce** — when the pointer enters a taskbar icon, its visual content performs one short, damped up-and-down bounce and settles. First implementation target.
2. **Idle hover breathing** — while the pointer remains over an icon, it gently and periodically rises/falls; stop smoothly when the pointer leaves.
3. **Attention pulse** — pulse or bounce a button a few times when its app requests attention, without replacing Windows' attention state indicator.
4. **Launch/restore bounce** — play a short damped bounce when an app launches, its taskbar button appears, or its window is restored/activated from the taskbar.
5. **Pointer-following magnification** — scale the hovered icon with a diminishing scale wave across nearby taskbar buttons (Dock-like), responding continuously to pointer movement.

## Shared implementation constraints

- Integrate with TaskbarCompat's existing XAML Diagnostics / TAP watcher; do not introduce a second Diagnostics consumer.
- Prefer transforming button content rather than the button/root HWND, so the hit-test target and taskbar window geometry remain unchanged.
- Handle button add/remove, setting changes, disable, and module shutdown; restore animation state and detach every event handler before watcher teardown/unload.
- Validate on supported Windows builds and DPI configurations, including interactions with native taskbar transitions and other XAML styling mods.
- Expose settings on GlassSettings' Taskbar page under the XAML **Icon appearance and behavior** spoiler; persist under `HKCU\Software\StanislavKa\GlassPlatform\Tray\Xaml` and reload TaskbarCompat through the existing XAML reload path.

## Implemented scope

- Candidate 1 is an opt-in one-shot hover bounce (5-DIP amplitude, 420-ms duration).
- Candidate 2 is a gentle repeating hover breathing effect (2-DIP amplitude, 1.1-s cycle) that settles back to rest on pointer exit.
- Candidate 3 is a finite three-pulse attention response (up to 8% scale, 900-ms duration). It is a separate opt-in setting from the hover-effect combo, subscribes to the taskbar button's `VisualStateGroup.CurrentStateChanged` events, and starts on entry to a `RequestingAttention*` state. Its scale channel is independent of the hover effect's translation channel, so both can run concurrently; native attention-state visuals remain untouched.
- Candidate 4 is an additive, 5-DIP damped bounce (520 ms) when a taskbar button is tapped or newly loaded after a 3-second startup grace period. The per-button content-panel visual is translated, while hover translation and attention scale remain on descendant visuals; all effects use separate composition channels and can overlap without changing XAML layout or taskbar HWND geometry. A short per-button cooldown avoids duplicate launch/tap pulses.
- Candidate 5 is an independent opt-in pointer magnification wave: the hovered taskbar button scales up to 1.35×, with a linear falloff across neighbors within three button widths. Pointer movement updates the scale directly; pointer exit, unload, setting disable, and module shutdown restore scale and center points. It uses content-panel scale, separate from descendant Attention scale and translation effects.
- All five effects transform XAML button visuals only; they do not resize or reposition the taskbar window.
- All five are available in the GlassSettings **Icon appearance and behavior** section. Verify hit testing, clipping, adjacent-button transforms, launch/tap triggers, visual-state transitions, pointer exit, and unload/reset behavior on Windows.
