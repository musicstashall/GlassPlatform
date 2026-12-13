# GlassSettings — NumberBox Commit Contract

Unified contract for manual numeric input on detail pages. Implementation:
[`SettingsNumberBoxCommit`](../../GlassSettings/Services/SettingsNumberBoxCommit.cs).

## Behavior

- Typed and pasted text remains pending until `Enter` is pressed.
- Spin buttons and `Up` / `Down` / `PageUp` / `PageDown` keys commit immediately.
- `Enter` normalizes and commits pending input.
- On focus loss, the system `NumberBox.ValueChanged` also applies common range/step normalization, then commits.
- Before the first character of manual editing, the service caches the current value. `Escape` restores that cached value, removes focus, and suppresses `ValueChanged`; therefore parameter writes, dirty state, notices, and live reload are not triggered.
- Before commit, the value is clamped to `Minimum..Maximum` and rounded to the nearest `Minimum + N * SmallChange`; midpoint values round up.
- After a programmatic `Reload`, the page must call `SyncCommittedValue` to discard pending input and accept the loaded value as the baseline.

Like a live slider, a regular NumberBox operates **outside** `RunSequenceAsync`: the page callback retains the normal gate/loading guards, registry write, live reload, dirty state, and notice behavior.

## Wiring

```csharp
SettingsInteractionDeferral.WhenNumberBoxCommitOnEnter(box, parameterPanel);
SettingsNumberBoxCommit.Attach(
    box,
    canCommit: () => !_loading && expander.IsGateOn,
    onCommit: value => WriteParameter((uint)value));
```

After loading the value:

```csharp
box.Value = ReadParameter();
SettingsNumberBoxCommit.SyncCommittedValue(box, box.Value);
```

If another action reads the current NumberBox value (for example, a color picker saves a color together with its threshold), call `SettingsNumberBoxCommit.Flush(box)` before reading it.

## Page ranges

- Popup animation: durations `0..5000`, StartRatio `0..100`, step `1`;
- Menu item: CornerRadius `0..10`, step `1`; Width `0..10000`, step `1000`;
- Tooltip margins: `0..1000`, step `1`;
- Menu and Root icon threshold: `0..510`, step `1`;
- DWM: RoundRectRadius `0..50`, TextGlowSize `0..100`, step `1`.

Popup ranges are checked against `TranslucentFlyoutsConfig-master`; DWM ranges against `OpenGlassGUI`. The duration step remains `1` in GlassSettings: donor step `100` does not produce a valid grid for stock values `350`, `250`, and `87`.

## Anti-patterns

- Writing a parameter from a raw page-level `NumberBox.ValueChanged` handler.
- Re-reading mutable `NumberBox.Value` inside a deferred callback instead of using the passed normalized value.
- Programmatic `Reload` without `SyncCommittedValue`.
- Handling Enter locally or implementing rounding separately on each page.
