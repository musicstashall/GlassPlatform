# GlassSettings — Tooltips (WinUI 3)

Acrylic tooltips over the window's system or SWCA material. UI strings are documented in [GlassSettings-localization.md](GlassSettings-localization.md).

---

## WinUI 3 limitation

The standard WinUI 3 `ToolTip` is drawn with an **opaque** background; `AcrylicInAppFillColorDefaultBrush` in a popup without `SystemBackdrop` falls back to a solid color without blur. In WinUI 2, tooltips had Acrylic through UWP.

An implicit `Style` without `BasedOn="{StaticResource DefaultToolTipStyle}"` **breaks** the template: rounded corners and correct layout are lost.

`EventSetter` is **not supported** in WinUI 3 — hook `Loaded` / `Opened` from code-behind only.

---

## Files

| File | Purpose |
|---|---|
| [`GlassSettings/Services/GlassSettingsToolTipService.cs`](../../GlassSettings/Services/GlassSettingsToolTipService.cs) | Single `SetToolTip` entry point; applies popup backdrop |
| [`GlassSettings/Themes/GlassSettingsToolTip.xaml`](../../GlassSettings/Themes/GlassSettingsToolTip.xaml) | Style, template without `FadeInThemeAnimation`, `ToolTipBackgroundBrush` resources |
| [`GlassSettings/App.xaml`](../../GlassSettings/App.xaml) | Merged dictionary `Themes/GlassSettingsToolTip.xaml` |

---

## API

**Always** use `GlassSettingsToolTipService.SetToolTip`, not `ToolTipService.SetToolTip` directly:

```csharp
GlassSettingsToolTipService.SetToolTip(button, GlassSettingsResources.Get("Main_BackToolTip"));
```

The string is wrapped in `ToolTip { Content = text }` with hooks. The equivalent XAML from Microsoft documentation is:

```xml
<Button Content="…" ToolTipService.ToolTip="Simple ToolTip" />
```

— in this project, Acrylic requires the service (or an explicit `ToolTip` created through the service).

---

## How Acrylic is applied

1. **Style** — `BasedOn="{StaticResource DefaultToolTipStyle}"`, with a custom `ControlTemplate` and no fade animation (background and text appear immediately, without text “drawing in”).
2. **`Loaded`** — find the parent `Popup` (`GetParent` or `GetOpenPopupsForXamlRoot`), assign `SystemBackdrop = DesktopAcrylicBackdrop`, and make the tooltip background transparent. Do not change `ShouldConstrainToRootBounds`: the popup is already open at this point.
3. **`Opened`** — fallback if the popup was not available during `Loaded`.
4. **`Closed`** — restore the themed in-app Acrylic brush through `WindowBackdropService.GetAcrylicInAppChromeBrush` (prevents a transparent background from “sticking” when an instance is reused).

Do not cache a “backdrop already applied” flag on `ToolTip` across displays — a new `Popup` is created each time.

---

## Anti-patterns

- Implicit `Style TargetType="ToolTip"` **without** `DefaultToolTipStyle` — blank/default appearance.
- Changing `Application.RequestedTheme` at runtime when `.theme` changes externally — see `WindowThemeBootstrap` (only `RootGrid.RequestedTheme` after startup).
- Polling `PointerMoved` + `GetOpenPopupsForXamlRoot` — delays backdrop application by 1–2 seconds.
- Setting `Background = Transparent` before creating `SystemBackdrop` — may produce a fully transparent tooltip.

---

## Related topics

- Window material and transparent shell: [GlassSettings-window-backdrop.md](GlassSettings-window-backdrop.md) and the `NavigationView` override in [`GlassSettingsNavigationChrome.xaml`](../../GlassSettings/Themes/GlassSettingsNavigationChrome.xaml).
- Fade at the content scroll edge (OpacityMask): [`SettingsPageShell`](../../GlassSettings/Controls/SettingsPageShell.xaml), [`SettingsScrollEdgeFade.cs`](../../GlassSettings/Core/Layout/SettingsScrollEdgeFade.cs).
