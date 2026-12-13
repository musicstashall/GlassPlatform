# Popup Hub — Menu / Tooltip Advanced Settings

A concise reference for custom rendering in **PopupHub** (Separate Settings → Menu / Tooltip).

## Menu General

**UI:** `PopupHubPage` → `MenuGeneralSettingsExpander` (Menu only, separate settings). Header subtitle: “Advanced technical settings”; when expanded, a single `SettingsColorPickerPanel` (description, RGB color picker without alpha, footer: threshold → UWP → no system shadow → modern style).

**Registry helper:** `GlassSettings/Core/Menu/MenuRootRegistry.cs`.

| Key | UI | Runtime |
|---|---|---|
| `Menu\NoSystemDropShadow` | “No system shadow” toggle | `MenuSubclass.cpp` |
| `Menu\EnableImmersiveStyle` | Expander gate + “Modern menu style” toggle | `MenuSubclass.cpp` |
| `Menu\NoModernAppBackgroundColor` | Footer toggle | `GlassCore/Hooks/MenuHooks.cpp` |
| `Menu\ColorTreatAsTransparent` | RGB color picker (no alpha slider) | `QueryMenuIconBackgroundColorRemovalContext` → `SpriteEffect` (RGB comparison; alpha is ignored) |
| `Menu\ColorTreatAsTransparentThreshold` | NumberBox 0–510 | Same |

**Icon background:** no separate gate; write only when a color is explicitly selected or when the threshold changes while its key already exists. “Default” removes `ColorTreatAsTransparent*`.

**Scope:** `Menu\ColorTreatAsTransparent*` affects **only** popup-menu icons. Ribbon / ListView / TreeView use separate `Root\Control\{Kind}\ColorTreatAsTransparent*` keys (Root-window page → Advanced); see [RootAdvancedIconBackground.md](RootAdvancedIconBackground.md).

All PopupHub writes use `liveFlyout: false` (no `ScheduleFlyoutReload` / live preview).

Shared flyout settings (Effect, Gradient, Border, Corners, Animation) are covered under TF Config General and are not duplicated here.

## Menu Advanced

**UI:** `GlassSettings/Pages/Glass/PopupHubPage` → `MenuAdvancedExpander` → Hot / DisabledHot / Focusing / Separator pivot.

**Registry:** `HKCU\Software\StanislavKa\GlassPlatform\Menu\...` (schema matches TF/BWM).

| Key | Purpose |
|---|---|
| `Menu\EnableCustomRendering` | Master switch (absent by default = 0 in Core) |
| `Menu\{Kind}\*` | Per-kind: Disabled, colors, CornerRadius, Width, EnableThemeColorization, ThemeColorizationType |

### Gate (global)

- **ON** on any pivot tab → immediately set `Menu\EnableCustomRendering = 1` (`liveFlyout: false`).
- **OFF** on any tab → if the **baseline snapshot** contains no saved parameters for **other** kinds (excluding the current pivot), silently delete the current kind subkey and master; otherwise confirm, then wipe **all** kind subkeys and the master. The decision is based on the snapshot, not the live registry.
- **“Default”** → `DeleteKindSubKey` for the current kind; the gate and master are **not** changed.

Turning the gate OFF / wiping deletes the entire `Menu\{Kind}` **subkey** (`DeleteSubKeyTree`), not just values — including REG_SZ `ThemeColorizationType`.

The dot on **all** pivot tabs indicates unsaved `EnableCustomRendering` (master) **or** unsaved parameters for that kind.

Coordinator: `GlassSettings/Core/Menu/MenuCustomRenderingCoordinator.cs`.

### Runtime (GlassCore)

- `QueryMenuCustomRenderingContext` — parity with BWM/TF v3.1.1 (`Settings.cpp`).
- `MenuRendering.cpp` — MPI_HOT: custom D2D, then system DTB fallback.
- Separator: D2D line when custom; if `Separator\Disabled=1`, BLACKNESS only (no system); otherwise system fallback (BWM).
- `Separator\CornerRadius` is **not** read at runtime (no-op); hidden in UI.

## Tooltip Advanced

**UI:** `TooltipAdvancedExpander` — **Text Color** (`DarkMode_Color` / `LightMode_Color`, RGB-only at runtime) + margins. Gradient fill is in the main “Gradient Color” section, not here.

**Registry:** `ToolTip\DarkMode_Color`, `LightMode_Color`, `MarginsType`, `Margins_*` (Core: `Tooltip\`).

Runtime: `QueryTooltipRenderingContext` → `ARGBToCOLORREF` (alpha ignored) → `SetTextColor` in `TooltipHooks.cpp`; margins in `GetThemeMargins`. The UI picker has no transparency slider.

Gate OFF: no dialog; if subkeys exist, delete all `ToolTip\*` and sync the baseline (no live reload).

Registry helper: `GlassSettings/Core/Tooltip/TooltipRenderingRegistry.cs`.

## References

- TF Config: TranslucentFlyoutsConfig → Menu / Tooltip tabs.
- Runtime: TranslucentFlyouts v3.1.1 / BWM `ApiEx.cpp`, `MenuRendering.cpp`.
