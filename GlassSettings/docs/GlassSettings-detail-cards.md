# GlassSettings — Detail Card Types

Canonical card patterns for detail pages and hub rows. Gate-spoiler headers use the shared `SpoilerHeaderGrid` layout (**3 columns**: title | actions | trailing + chevron).

See also: [GlassSettings-development.md](GlassSettings-development.md), [GlassSettings-WinUI.md](GlassSettings-WinUI.md).

---

## Choose a pattern

```text
Is there expandable content below the header?
  yes → Does the section gate registry values on/off?
          yes → SettingsSystemGateExpander
          no  → Is this an additional divider section (Pivot, nested spoilers)?
                  yes → SettingsDividerExpander
                  no  → clarify the pattern (uncommon)
  no  → Does the row navigate to another page?
          yes → SettingsNavigateRow
          no  → Is there one control in the row?
                  yes → SettingsOptionRow
                  no  → DwmOpacityGroupRow (mode + slider + gate)
```

---

## Type 1 — expandable spoiler

| | |
|---|---|
| **Control** | `SettingsSystemGateExpander` |
| **Use when** | A section has a body (color picker, `StackPanel`, etc.) and a gate that enables/disables registry values |
| **Expansion** | WinUI `Expander` (system body animation) |
| **Chevron** | Custom `FontIcon` in `SpoilerHeaderGrid`; hide the system `AnimatedIcon` |
| **Gate** | `ISettingsGateSection`, `GateToggled`, `IsGateOn` |
| **Files** | [`SettingsSystemGateExpander.xaml`](../../GlassSettings/Controls/SettingsSystemGateExpander.xaml), [`.xaml.cs`](../../GlassSettings/Controls/SettingsSystemGateExpander.xaml.cs) |
| **Reference** | [`DwmColorizationDetailPage.xaml`](../../GlassSettings/Pages/Dwm/DwmColorizationDetailPage.xaml), color spoilers |

### Chevron behavior

- Glyph is always `E76C` (right-facing); `RotateTransform` angle: 0° collapsed, 90° expanded.
- Animate over 250 ms with `CubicEase EaseInOut`. Save the angle **before** `Storyboard.Stop()`; otherwise collapse can animate 0°→0°.
- When the gate is **off**, chevron opacity is 0.4 and expansion is blocked (`Expanding` is reverted).

### Work around WinUI Expander limitations

| Problem | Solution |
|---|---|
| `ExpanderHeaderPadding` in `Expander.Resources` does not reach the template | Apply `ApplyHeaderPadding()` to the `ToggleButton` in `OnLoaded` |
| System chevron is too small / cannot be customized | `HideSystemChevron()` → `ExpandCollapseChevronBorder.Visibility = Collapsed` |
| Header hover while gate is off | Highlight only when `GateSwitch.IsOn` |

<a id="тело-спойлера-с-settingscolorpickerpanel-строгий-паттерн"></a>

### Spoiler body with `SettingsColorPickerPanel` (strict pattern)

Control: [`SettingsColorPickerPanel.xaml`](../../GlassSettings/Controls/SettingsColorPickerPanel.xaml), [`.xaml.cs`](../../GlassSettings/Controls/SettingsColorPickerPanel.xaml.cs).

**Use when:** an expanded spoiler contains `GlassAlphaColorPicker` (gradient, border color, etc.).

**Outer layout** (`LayoutRoot`): adaptive left info column | vertical divider | fixed-rail picker zone.

**Left info column** has three functional rows:

| # | Row | Contents |
|---|---|---|
| 1 | Description | Bullet + `Description`, full info-column width; height follows text |
| 2 | Body table | `FooterContent`: inner table with **column 0** labels (width = widest label), **column 1** controls (**120–200**), left-aligned; dynamic right gap = `FooterHost.Padding.Right` (shrink inset first, then column 1 down to 120) |
| 3 | Default action | Divider + “Default” button (fixed block height); flex gap (`RowDefinition *`) between rows 2 and 3 |

XAML also places a horizontal divider between rows 1 and 2 when a description or footer exists.

| # | Element | Condition |
|---|---|---|
| 1 | Bullet + description (`Description`, `GlassSettingsSpoilerSecondaryTextStyle`) | Whenever text is present |
| 2 | Horizontal divider | If there is a description **or** `FooterContent`; stretches across the info column (`HorizontalAlignment="Stretch"`) |
| 3 | `FooterContent` | `SettingsPickerBodyLayout` table (label and control left-aligned in column 1): Win7 blur, glow rows, “No border” checkbox |
| 4 | Flex gap (`RowDefinition Height="*"`) | Always |
| 5 | Bottom divider + “Default” button (`ColorPicker_ResetDefault`) | Gate on; divider spans the info column; button is left-aligned below it. Visible when gate is on; `IsEnabled` only when reset is allowed |

**Right column:** `GlassAlphaColorPicker` on `SubtleFillColorSecondaryBrush`; vertical divider spans the full height.

**Adaptive layout:** body table uses `ResolveInfoContentWidth()`; stack/unstack is based on the LayoutRoot→PickerZone slot and `cachedMin` (captured once when content is created). Unstack when `slot >= cachedMin + 1`. Set `$env:PickerBodyLayoutTrace=1` for diagnostics. See [adaptive layout § 2b](GlassSettings-adaptive-layout.md#2b-с-пикером--settingscolorpickerpanel-body-table).

**References:** [`FlyoutKindDetailPage`](../../GlassSettings/Pages/Glass/FlyoutKindDetailPage.xaml) (gradient + border), [`RootWindowsPage`](../../GlassSettings/Pages/Glass/RootWindowsPage.xaml), [`TaskbarFlyoutPage`](../../GlassSettings/Pages/Glass/TaskbarFlyoutPage.xaml), [`DwmColorizationDetailPage`](../../GlassSettings/Pages/Dwm/DwmColorizationDetailPage.xaml).

### Spoiler body without a picker (`SettingsParameterPanel`)

Control: [`SettingsParameterPanel.xaml`](../../GlassSettings/Controls/SettingsParameterPanel.xaml), [`.xaml.cs`](../../GlassSettings/Controls/SettingsParameterPanel.xaml.cs).

**Use when:** an expanded spoiler contains parameters, a combo box, or NumberBox but no color picker (for example, window style, caption style, or Popup Animation).

**Body layout:** flat grid **column 0 | 1 | 2 | 3** (`CreateBodyTable`, `AddSingleRow`, `AddDualRow`); `UpdateParameterBodyLayout` plus dynamic `BodyHost.Padding.Right`; wrap each dual row independently as width decreases. Description and “Default” action remain unchanged.

**Column semantics:**

| Row type | Inline (enough width) | Narrow (wrapped) |
|---|---|---|
| `AddSingleRow` | column 0 label, column 1 control | Unchanged (columns 0/1) |
| `AddDualRow` | columns 0/1 primary, columns 2/3 secondary | Secondary moves below into columns 0/1 |

**Stable layout pipeline:**

1. The page builds the table in its constructor: `CreateBodyTable` → `AddSingleRow` / `AddDualRow` → `panel.BodyContent = table`.
2. Expander: `WireExpandedLayoutRefresh(() => panel.RefreshLayout())` defers layout to the next frame.
3. `RefreshLayout`: `InvalidateParameterBodyLayoutCache`, reset metrics, then `UpdateParameterLayout`. If `layoutW == 0`, retry once (maximum 3 attempts); do not enqueue indefinitely.
4. `SettingsParameterBodyLayout`: `EnsureLogicalRows` (dual rows via `DualRowPrimaryTag` or inline four-column layout; singles remain one row each); per-row `InlineMinWidth` and wrap/unwrap; resync on `HasVisualWrapMismatch`; do not set programmatic widths on leaf ComboBox/NumberBox/ToggleSwitch controls.

Details and anti-patterns: [adaptive layout § 2a](GlassSettings-adaptive-layout.md#2a-без-пикера--settingsparameterpanel-4-col-body-table).

| # | Element |
|---|---|
| 1 | Bullet + `Description` (`*BodyDesc`) |
| 2 | Top divider (automatically shown for nonempty `Description`) |
| 3 | `BodyContent` parameter body table |
| 4 | Bottom divider + “Default”: `SetDefaultActionState(gateOn, disable)` + `DefaultClick` |

**References:** [`DwmGlassDetailPage`](../../GlassSettings/Pages/Dwm/DwmGlassDetailPage.xaml) (`WindowParameterPanel`, `CaptionParameterPanel`), [`PopupHubPage`](../../GlassSettings/Pages/Glass/PopupHubPage.xaml) (`AnimationPanel`). Diagnostics: `$env:ParameterBodyLayoutTrace=1`.

### `SettingsDividerExpander` — divider spoiler (no gate)

A compact WinUI `Expander` for “Advanced” sections: a one-line header with a horizontal divider and an arbitrary `ContentProperty` body. It has **no** gate toggle and **no** card border.

| | |
|---|---|
| **Control** | `SettingsDividerExpander` |
| **Use when** | An additional settings block below primary cards expands as a whole (Pivot, nested spoilers), rather than controlling a single registry key |
| **Expansion** | System WinUI `Expander` (`ExpandDirection="Down"`) with native content-shift animation |
| **Chevron** | Custom `FontIcon` `E76C` **before** the text; system chevron hidden (`SpoilerExpanderChrome.HideSystemChevron`) |
| **Gate** | None |
| **Files** | [`SettingsDividerExpander.xaml`](../../GlassSettings/Controls/SettingsDividerExpander.xaml), [`.xaml.cs`](../../GlassSettings/Controls/SettingsDividerExpander.xaml.cs) |
| **Chrome** | [`SpoilerExpanderChrome.ApplyDividerExpanderChrome`](../../GlassSettings/Controls/SpoilerExpanderChrome.cs) |
| **Reference** | [`DwmColorizationDetailPage`](../../GlassSettings/Pages/Dwm/DwmColorizationDetailPage.xaml), “Advanced” section |

#### XAML

```xml
<ctrl:SettingsDividerExpander
    x:Name="AdvancedExpander"
    Title="{x:Bind ...}"
    Expanded="AdvancedExpander_OnExpanded">
    <StackPanel Spacing="{StaticResource SettingsCardSpacing}">
        <!-- Pivot, SettingsSystemGateExpander, SettingsOptionRow, etc. -->
    </StackPanel>
</ctrl:SettingsDividerExpander>
```

- `Title` is the text to the left of the divider (`GlassSettingsSpoilerSecondaryTextStyle`).
- **Unsaved changes while collapsed:** if the body is dirty and `IsExpanded=false`, the Expander header `ToggleButton` gets a translucent yellow `SystemFillColorCautionBackground` (Warning severity, matching the indicators), pill-shaped (`CornerRadius = height/2`). Hover strengthens the same caution fill. Without dirty changes, hover uses `SubtleFillColorSecondaryBrush`. Text and divider line do not change color. Scope comes from `UnsavedScope` or `HasUnsavedOverride`; refresh through `SettingsUnsavedIndicatorRefresh` on `DirtyChanged` (see [GlassSettings-notices.md](GlassSettings-notices.md)).
- Page content is assigned to `BodyContent` → the Expander body's `ContentPresenter`.
- `IsExpanded` proxies `RootExpander.IsExpanded`.
- `Expanded` fires on any `IsExpanded` change; refresh nested spoiler chrome after expansion.
- **Host with `Visibility=Collapsed`:** the inner Expander template may not be materialized on the first `Loaded`, leaving the system chevron on the right and an opaque header. The control listens to `RootExpander.Loaded`, retries deferred (`Normal`, up to 5 times), and performs a one-shot `LayoutUpdated`. When showing the host, call `RefreshDividerChrome()` (see hub “System”, `ApplySelectedHiveContent`).
- **Frame-cached navigation:** returning to a hub/detail page may not raise its `Loaded` again. Call `RefreshDividerChrome()` synchronously and deferred through `DispatcherQueue` in `OnNavigatedTo` / `ApplySelectedHiveContent` (see [`DwmSettingsHubPage`](../../GlassSettings/Pages/Dwm/DwmSettingsHubPage.xaml.cs), `RefreshSystemDividerChromeDeferred`).

#### Header

| Element | Behavior |
|---|---|
| Height | `MinHeight="0"`, header padding `2,0,0,0`; follows text height plus 12 px chevron |
| Section margin | `Margin="0,20,0,20"` on `RootExpander` (symmetric top and bottom) |
| Body margin | `Margin="0,20,0,0"` on `BodyHost`; gap between header and expanded content |
| Background | Transparent at rest (`SystemControlTransparentBrush`); `SubtleFillColorSecondaryBrush` only on header `ToggleButton` hover |
| Border / focus | `BorderThickness="0"`, `UseSystemFocusVisuals="false"` |
| Divider | 1 px `Border` in the `*` column, `IsHitTestVisible="False"`, centered vertically with the text |

#### Chevron

- `RotateTransform`: 0° collapsed, 90° expanded; 250 ms animation via `SpoilerExpanderChrome.AnimateChevron(FontIcon, ...)`.
- Synchronize using `RegisterPropertyChangedCallback(Expander.IsExpandedProperty, ...)` in `OnLoaded`.

#### Compared with `SettingsSystemGateExpander`

| | `SettingsSystemGateExpander` | `SettingsDividerExpander` |
|---|---|---|
| Appearance | Card (background, border, corner radius) | Transparent divider row |
| Gate | `GlassSettingsLabeledToggleSwitch` | None |
| Header min height | `GlassSettingsSystemExpanderHeaderMinHeight` (74) | Text-driven |
| Typical body | One picker / parameter panel | Pivot + several nested spoilers |

Do **not** use `ExpanderBodyTransition` or custom frame-by-frame animation; use the system `Expander` only.

**Pivot-in-body references:** [`RootWindowsPage`](../../GlassSettings/Pages/Glass/RootWindowsPage.xaml), [`DwmThemeDetailPage`](../../GlassSettings/Pages/Dwm/DwmThemeDetailPage.xaml), `PivotTabContentTransition.AnimateTabChangeAsync`.

**Anti-patterns:**

1. Do not put `FooterContent` on gradient or other spoilers; the “No border” checkbox belongs only to “Border color”.
2. Do not place the “Default” button under the checkbox; it belongs at the bottom anchor.
3. Keep the OpenGlass info card **above** the page cards, not inside the border spoiler body.
4. Do not replace `SettingsDividerExpander` with a custom `Border` + `PointerPressed`; that breaks native expansion animation.

### Gate-off visuals (shared by gated types 1 and 3)

`SpoilerHeaderGrid.ApplyGateVisual(false)`:

- Dim title, description, `HeaderActions`, and chevron (0.55 / 0.4).
- **Keep the toggle enabled** (`IsEnabled = true`) and `TrailingHost.Opacity = 1`.
- Disable card/header hover.

---

## Type 2 — navigation row

| | |
|---|---|
| **Control** | `SettingsNavigateRow` |
| **Use when** | Navigating to a child page; chevron does **not** expand a section |
| **Chevron** | Static `E76C`; clicking a non-interactive area raises `NavigateRequested` |
| **Hover** | `PointerOver` across the whole card (`SubtleFillColorSecondaryBrush`) |
| **Files** | [`SettingsNavigateRow.xaml`](../../GlassSettings/Controls/SettingsNavigateRow.xaml), [`.xaml.cs`](../../GlassSettings/Controls/SettingsNavigateRow.xaml.cs) |
| **References** | Hubs: [`DwmSettingsHubPage`](../../GlassSettings/Pages/Dwm/DwmSettingsHubPage.xaml.cs), [`GlassSettingsHubPage`](../../GlassSettings/Pages/Glass/GlassSettingsHubPage.xaml.cs) (ComboBox + `_loading`; see [GlassSettings-host-glass.md](GlassSettings-host-glass.md)). Details: [`DwmThemeDetailPage`](../../GlassSettings/Pages/Dwm/DwmThemeDetailPage.xaml) (CaptionButtons, Textures, Atlases), [`DwmGlassDetailPage`](../../GlassSettings/Pages/Dwm/DwmGlassDetailPage.xaml) (placeholder). |

### Hub vs. detail

| Context | Trailing | HeaderActions |
|---|---|---|
| Hub (DWM, Popup, …) | `GlassSettingsLabeledToggleSwitch` in `TrailingContent` | `HubRowActionsGrid` (combo/slider) |
| Detail | Often just the chevron | `null` |

**Popup hub:** disabling a section gate (Menu, etc.) uses a hosted dialog and `CustomizationCatalog.RemoveFlyoutSection` (removes the whole BWM subtree), then shows a notice. See [GlassSettings-hosted-dialog.md](GlassSettings-hosted-dialog.md) and [GlassSettings-customization-tracking.md](GlassSettings-customization-tracking.md).

`CanNavigate = false` → opacity 0.55, chevron 0.4, navigation disabled.

`SettingsNavigationHost` sets child rows to `Width = SectionList.ActualWidth`.

### Exception: System page (A11)

OpenGlass / Glass Platform spoilers place `PlatformSchedulerStackableActions` in `HeaderActions` (moves to `ActionsBelowHost` when needed). The install `ToggleSwitch` is a separate `new` control in `TrailingContent`. Dual Glass has two navigation rows (x86 and x64), each with its own gate. See [adaptive layout, pattern 1b](GlassSettings-adaptive-layout.md#паттерн-1b-platformschedulerrow-на-странице-система).

---

## Type 3 — flat control groups

No expansion or chevron (`ShowChevron="False"`).

### 3a — `SettingsOptionRow`

| | |
|---|---|
| **Use when** | One control in a row (for example, a `ComboBox`) |
| **Gate** | None |
| **Hover** | Always |
| **ContentProperty** | `HeaderActions` (child element is the control on the right) |
| **Reference** | [`DwmThemeDetailPage`](../../GlassSettings/Pages/Dwm/DwmThemeDetailPage.xaml), CaptionButtons; [`DwmColorizationDetailPage`](../../GlassSettings/Pages/Dwm/DwmColorizationDetailPage.xaml), OpaqueBlendPriority |

### 3b — `SettingsProgressActionRow`

| | |
|---|---|
| **Use when** | Flat action row with progress-fill header for a long-running download |
| **Gate** | None |
| **Hover** | Idle state only (not during download) |
| **Header** | `IconGlyph` left; green/red fill proportional to percent; percentage text between title and button |
| **Subtext** | Relative path from `GlassSettings.exe` to `{OpenGlass.dll}\symbols` |
| **Preflight** | `SymbolDownloadPreflightService` (dbghelp/symsrv) + `NetworkConnectivityService`; blockers handled by `OpenGlassSymbolDownloadDialogService` |
| **Buttons** | Download ↔ Cancel in the same trailing slot |
| **Reference** | [`DwmSettingsHubPage`](../../GlassSettings/Pages/Dwm/DwmSettingsHubPage.xaml), “Download symbols” |

### 3c — `DwmOpacityGroupRow`

| | |
|---|---|
| **Use when** | Mode (combo) + value (slider) + gate |
| **Controls** | `HubRowActionsGrid` in `HeaderActions`, toggle in `Trailing` |
| **Hover** | Only when gate is **on** |
| **Reference** | [`DwmColorizationDetailPage.xaml.cs`](../../GlassSettings/Pages/Dwm/DwmColorizationDetailPage.xaml.cs), blur slider in `ActiveColorPanel.FooterContent` (Win7) |

---

## Shared header layout (`SpoilerHeaderGrid`)

```text
Grid: Auto (Icon) | * (Title) | Auto (HeaderActions) | Auto (TrailingHost [+ Chevron])
```

| Rule | Value |
|---|---|
| Section icon | `IconGlyph` (Segoe MDL2 `FontIcon`); constants in [`SettingsSectionGlyphs.cs`](../../GlassSettings/Controls/SettingsSectionGlyphs.cs); hubs infer by ID in `AddNavigateSection` |
| Minimum title width | Title column `MinWidth = GlassSettingsSectionTitleMinWidth` (**150**); also set `TitlePanel` min width for types 1/2/3 |
| Description | `GlassSettingsSpoilerSecondaryTextStyle` (`CaptionTextBlockStyle` + `TextFillColorSecondaryBrush`); also used for header labels (toggle “On”, `HubInlineLabel`, picker body); no `TextTrimming`, wrap with `WrapWholeWords` |
| Spoiler title | `GlassSettingsSpoilerTitleTextStyle` (`BodyStrongTextBlockStyle`) |
| Toggle and chevron | Same column-3 `StackPanel`, spacing `GlassSettingsToggleChevronSpacing` (8) |
| Hub switch | `TrailingContent` / `Trailing` only, **not** `HubRowActionsGrid` |
| `HubRowActionsGrid` | Combo + slider only; no `*` column and no switch |
| Header actions | **Always right-aligned**: inline in column 2 (`HorizontalAlignment` / `HorizontalContentAlignment` = Right); when wrapped, use `ActionsBelowHost` with `HorizontalContentAlignment="Right"` |
| `MinHeight` | On the outer card `Border` only, not the inner `Grid` |
| Compact switch | `GlassSettingsLabeledToggleSwitch`: `InnerSwitch` 44×44, spacing 6 before `StateText` |

File: [`SpoilerHeaderGrid.xaml`](../../GlassSettings/Controls/SpoilerHeaderGrid.xaml).

### Adaptive opacity rows (`DwmOpacityGroupRow` + `HubRowActionsGrid`)

| Rule | Value |
|---|---|
| Minimum title-column width | `SpoilerHeaderGrid` column 1 `ColumnDefinition MinWidth` = **150** (`GlassSettingsSectionTitleMinWidth`); setting only `TitlePanel.MinWidth` lets the `*` column collapse the text |
| Wrap actions | If row width is less than icon + title (**150**) + actions + toggle, move `HubRowActionsGrid` **below** the header. Use **hysteresis**; do not recalculate from `DesiredSize` after orientation changes |
| Narrow actions block | Stack combo and slider vertically below 240 px |

References: [`DwmReflectionPickerPage`](../../GlassSettings/Pages/Dwm/DwmReflectionPickerPage.xaml), [`DwmOpacityGroupRow.xaml.cs`](../../GlassSettings/Controls/DwmOpacityGroupRow.xaml.cs).

### Hero preview (340×192)

| Resource | Value | Purpose |
|---|---:|---|
| `GlassSettingsHeroPreviewOuterWidth` | 340 | Preview frame width, including border |
| `GlassSettingsHeroPreviewOuterHeight` | 192 | Preview frame height, including border |
| `GlassSettingsHeroPreviewBorderThickness` | 3 (Thickness) | Dark outline thickness |
| `GlassSettingsHeroPreviewShadowMargin` | 0,0,8,8 | Shadow offset |

Reference: [`ThemeHeroPreview`](../../GlassSettings/Controls/ThemeHeroPreview.xaml). Preview column uses **`Width=Auto`** (not `*`); controls column uses `*`. Only the right block shrinks; the parent must not clip the preview.

**Reflector** images (not themes): `Stretch=None`, `HorizontalAlignment=Left`, `VerticalAlignment=Top`, `ClipToBounds=True` — top-left aligned, no scaling.

---

<a id="информационный-блок-settingsinfoblock"></a>

## Information block (`SettingsInfoBlock`)

Shared pattern for explanatory blocks **above** the page's main content (not a settings card or notice bar).

| | |
|---|---|
| **Control** | `SettingsInfoBlock` |
| **Use when** | Static explanation, warning, or section context; body may contain hyperlinks |
| **Files** | [`SettingsInfoBlock.xaml`](../../GlassSettings/Controls/SettingsInfoBlock.xaml), [`.xaml.cs`](../../GlassSettings/Controls/SettingsInfoBlock.xaml.cs) |
| **References** | [`DwmReflectionPickerPage`](../../GlassSettings/Pages/Dwm/DwmReflectionPickerPage.xaml), title + message; [`SystemPage`](../../GlassSettings/Pages/SystemPage.xaml), rich text with links only |

### Appearance

| Property | Value |
|---|---|
| Background | `LayerFillColorAltBrush` |
| Border | `AccentFillColorDefaultBrush`, `BorderThickness` 1, `CornerRadius` 8 |
| Padding | 16 |
| Icon | Segoe MDL2 `E946`, 27 px, `AccentFillColorDefaultBrush`, no fill |
| Title | `BodyStrongTextBlockStyle`; hidden when `Title` is empty |
| Text | `CaptionTextBlockStyle`, `TextFillColorSecondaryBrush`, `WrapWholeWords` |

### API

- **`Title` / `Message`**: plain text (XAML or code-behind).
- **`MessageTextBlock`**: for `Inlines` (hyperlinks); clear `Inlines` and do not set `Message` at the same time.
- **`IconGlyph`**: override the glyph (default `E946`).

### Anti-patterns

1. Do not build a custom `Border` + `FontIcon` on every page; use `SettingsInfoBlock`.
2. Use `SettingsPageNoticeStack` for unsaved changes and scope; do not mix notices with info blocks.
3. The green success icon (`SystemFillColorSuccessBrush`) is obsolete; use `AccentFillColorDefaultBrush` for the accent.

---

## Visual chrome (Colorization detail reference)

| Property | Value |
|---|---|
| `CornerRadius` | 8 |
| `BorderBrush` | `CardStrokeColorDefaultBrush` |
| `Background` | `LayerFillColorDefaultBrush` |
| Hover | `SubtleFillColorSecondaryBrush` |
| Gap between cards | `SettingsCardSpacing` (4) |

### Resources (`App.xaml`)

| Key | Value | Purpose |
|---|---|---|
| `GlassSettingsSystemExpanderHeaderMinHeight` | 74 | Spoilers/detail rows with title + description |
| `GlassSettingsSystemExpanderHeaderPadding` | 12,16,16,16 | Expander header padding (code-behind) |
| `GlassSettingsSystemExpanderContentPadding` | 12,4,12,10 | Spoiler body |
| `GlassSettingsOpacityRowPadding` | 12,16,16,16 | Flat, navigation, and option rows |
| `GlassSettingsOpacityRowControlSpacing` | 32 | Combo ↔ slider gap in opacity rows |
| `GlassSettingsToggleChevronSpacing` | 8 | Toggle ↔ chevron gap |
| `GlassSettingsSectionIconSize` | 20 | Section icon size |
| `GlassSettingsSectionIconMargin` | 0,0,12,0 | Gap between icon and title |
| `GlassSettingsSectionTitleMinWidth` | **150** | Minimum title column width in `SpoilerHeaderGrid` (`ColumnDefinition MinWidth`) |
| `GlassSettingsPlatformSchedulerStackableWidth` | 220 | Label + split button on System page (no toggle); see [adaptive layout, pattern 1b](GlassSettings-adaptive-layout.md#паттерн-1b-platformschedulerrow-на-странице-система) |
| `GlassSettingsHeroPreviewOuterWidth` | 340 | Hero preview width including border |
| `GlassSettingsHeroPreviewOuterHeight` | 192 | Hero preview height including border |
| `GlassSettingsHeroPreviewBorderThickness` | 3 (Thickness) | Hero preview outline thickness |
| `GlassSettingsHeroPreviewShadowMargin` | 0,0,8,8 | Hero preview shadow offset |
| `GlassSettingsSectionRowMinHeight` | 66 | Hub rows without two-line descriptions |
| `GlassSettingsInfoBlockMargin` | 0,0,0,12 | Margin below info block |

---

## Anti-patterns

1. `toolkit:SettingsCard` on detail pages: different corner radius and no hover matching this pattern.
2. `SettingsGateExpander` is legacy (frame-by-frame body animation); do **not** use it on new pages. Migrate to `SettingsSystemGateExpander`.
3. Applying `Opacity` to the whole header when gate is off dims the toggle; use `ApplyGateVisual`.
4. `Expander.Resources` for `ExpanderChevronGlyphSize` / `ExpanderHeaderPadding` does not work (`StaticResource` theme resources).
5. Fixed toggle-column widths (96/116 px) or `ToggleColumn.Width = 0` can make the switch disappear.
6. A `*` column in `HubRowActionsGrid` visually centers the toggle in the row.
7. `RelativePanel` / overlay in hub headers causes height regressions.
8. Separating toggle and chevron into adjacent columns with large margins leaves excessive space at the right edge.
9. Do not duplicate `MinHeight` on the header's inner `Grid`.

---

## Migration status

| Page / area | Controls |
|---|---|
| **Colorization** | Reference for all three types |
| **Theme** | `SettingsOptionRow` + `SettingsNavigateRow` |
| **Glass (detail)** | `SettingsNavigateRow` |
| **Flyout / Taskbar / SWCA** | Still use `SettingsGateExpander`; migration pending |
| **GlassGeneralPage** | `SettingsCard` placeholder; replace when migrated |

---

## Assistant checklist

1. Choose a type using the decision tree; do not introduce a fourth type without agreement.
2. Use `SpoilerHeaderGrid` for headers (or a wrapper from the type table).
3. `IconGlyph` is required (`SettingsSectionGlyphs`); hubs use the ID in `AddNavigateSection`.
4. Gate off: use `ApplyGateVisual`; do not disable the toggle.
5. Use `App.xaml` resources for padding and height; do not hardcode them on the page.
6. Compare against **Colorization** after layout changes.
