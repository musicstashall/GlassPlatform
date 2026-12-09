# GlassSettings — Slider Commit Contract

Pattern for writing slider settings to the registry. Modes: **Deferred** (250 ms) and **LiveImmediate** (parity with OpenGlassGUI `wxEVT_SLIDER`).

See also: [GlassSettings-notices.md](GlassSettings-notices.md) (notice deferral), [GlassSettings-host-glass.md](GlassSettings-host-glass.md) (DWM notification).

---

## Modes

| Mode | When | Registry + notification | MarkDirty |
|---|---|---|---|
| `Deferred` (default) | BWM, legacy DWM detail pages | 250 ms debounce or flush on release | On each commit |
| `LiveImmediate` | DWM live sliders (Textures) | **Every** `ValueChanged` via `WriteDwmDwordLivePreview` / `WriteDwmDwordOrDelete(..., livePreview: true)`; optional `liveDebounceMs: 100` | **At the end of the gesture** (`onGestureCommitted`) |

LiveImmediate separates **preview** (registry + `NotifyDwmColorizationNow` on Dwm) from **housekeeping** (notice, Overview); otherwise the thumb “sticks” because `MarkDirty` runs on every tick.

---

## Rule for DWM live sliders

For sliders that should update DWM in real time (like OpenGlassGUI `wxEVT_SLIDER`):

1. **Attach** only through `SettingsSliderCommit.Attach(..., CommitMode.LiveImmediate)`, **not** a raw `ValueChanged` handler.
2. **Preview on every tick:** call `WriteDwmDwordLivePreview` or `WriteDwmDwordOrDelete(..., livePreview: true)` in `onCommit`; registry write + immediate notification, **without** `MarkDirty`.
3. **Housekeeping at gesture end:** call `MarkDirty` in `onGestureCommitted`; `SettingsSliderCommit` automatically calls notice (`InvalidateDismissOnMutation`) on `PointerReleased`.
4. **Delete-when-default (OpenGlass):** use `WriteDwmDwordOrDelete`: intensity `0`, parallax `13`, material opacity `0` → delete the key instead of writing a DWORD.
5. **After `Reload()`:** call `SettingsSliderCommit.SyncCommittedValue(slider, slider.Value)`.

---

## Deferred contract

| Event | Action |
|---|---|
| `PointerPressed` | `EnterSliderGesture`; update UI immediately; no registry write |
| `ValueChanged` | `onPreview`; debounce **250 ms** (`ConfigureAwait(false)`); run `onCommit` in **`Task.Run`** |
| `PointerReleased` | Flush + `ExitSliderGesture` |

---

## LiveImmediate contract

| Event | Action |
|---|---|
| `PointerPressed` | `EnterSliderGesture` |
| `ValueChanged` | `onPreview` + `onCommit` through **`Task.Run`** (live preview, no MarkDirty) |
| `PointerReleased` | `onGestureCommitted` (MarkDirty) + notice |

---

## API

```csharp
SettingsSliderCommit.Attach(
    slider,
    canCommit: () => !_loading,
    onPreview: _ => UpdateLabel(),
    onCommit: value => SettingsSession.Current.WriteDwmDwordOrDelete(
        "Key", (uint)value, v => v == 0, livePreview: true),
    SettingsSliderCommit.CommitMode.LiveImmediate,
    onGestureCommitted: () => SettingsSession.Current.MarkDirty(),
    liveDebounceMs: SettingsSliderCommit.LivePreviewDebounceMs);
```

After `Reload()`:

```csharp
SettingsSliderCommit.SyncCommittedValue(slider, slider.Value);
```

---

## Reference implementation: Textures page

File: [`DwmThemeDetailPage.xaml.cs`](../../GlassSettings/Pages/Dwm/DwmThemeDetailPage.xaml.cs).

| Control | Wiring |
|---|---|
| `IntensitySlider`, `ParallaxSlider`, `MaterialOpacitySlider` | `ConfigureSliderRows()` → `AttachGateSliders()` — `LiveImmediate` + `WriteDwmDwordOrDelete` |
| Opacity rows | `DwmOpacityGroupRow` — `UseOpenGlassOpacitySemantics = true` |

---

## Reference implementation: Colorization page

File: [`DwmColorizationDetailPage.xaml.cs`](../../GlassSettings/Pages/Dwm/DwmColorizationDetailPage.xaml.cs).

| Control | Keys | Wiring |
|---|---|---|
| Active / Secondary picker α | `GlassOpacity*`, `Colorization*Balance` | Picker alpha ↔ balance/opacity; RGB uses `ToDwordPreserveAlpha` |
| Blur level | `ColorizationBlurBalance(Override)` | `ActiveColorPanel.FooterContent` — `LiveImmediate`, commit when active color gate is on |
| Base opacity ×4 | `ColorizationOpacity*` | `DwmOpacityGroupRow` (`UseOpenGlassModeWithoutGate`) in `BaseOpacityTabHost` |

Glass type uses `Pivot` + `GlassTypeTabHost` (active color + secondary). Pivot sequence: collapse → animate → commit `GlassType`.

After reloading the blur slider, call `SettingsSliderCommit.SyncCommittedValue`.
