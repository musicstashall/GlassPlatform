# GlassSettings — Adaptive Layout

Patterns for adapting controls to available content width. Used by spoiler headers with sliders, hero blocks with cards, and Grid-based panels.

See also: [GlassSettings-detail-cards.md](GlassSettings-detail-cards.md), [GlassSettings-slider-commit.md](GlassSettings-slider-commit.md), [GlassSettings-development.md](GlassSettings-development.md).

---

## Principles

### 1. Update layout directly on `SizeChanged`

**Preferred** (reference: [`VisualStylesPage.xaml.cs`](../../GlassSettings/Pages/VisualStylesPage.xaml.cs)):

```csharp
HeroLayoutHost.SizeChanged += (_, _) => UpdatePageLayout();
```

Do **not** add a debounce timer. WinUI 3 already coalesces `SizeChanged`; an extra 8–32 ms delay creates visible lag, allowing controls to shrink to zero before wrapping.

### 2. Use symmetric transition thresholds

Use the **same threshold** in both directions:

```csharp
var sideBySide = width >= minRequiredWidth;
```

Do not introduce asymmetric thresholds/hysteresis unless needed to prevent rapid toggling caused by content whose width changes on hover/focus. Fixed-size hero blocks do not need hysteresis.

### 3. Derive the threshold from required space, not remembered width

**Preferred** (reference: [`DwmThemeDetailPage.xaml.cs`](../../GlassSettings/Pages/Dwm/DwmThemeDetailPage.xaml.cs)):

```csharp
var minHeroBeside = PreviewWidth + Gap + CardMinWidth;
var sideBySide = width >= minHeroBeside;
```

Do not remember the width at which wrapping occurred and use it as the return threshold. A card can wrap at 664 px during a resize-width jump even though 712 px is required for a valid side-by-side layout. Returning at 665 px would restore the layout before enough space is available.

---

## Pattern 1 — spoiler headers (shared layout)

### `SpoilerHeaderGrid` columns

**Icon (`Auto`) | Title (`*`, min 150) | ControlsTable (`Auto`) | TrailingRail (`Auto`)**

| Column | Contents | Behavior when narrowed |
|---|---|---|
| 0 | Icon + dots | Static |
| 1 | Title / description | Shrinks first, down to 150 px |
| 2 | `SpoilerHeaderControlsTable` (0–2 cells) | Shrinks second; when `available < inlineMin`, the **whole table** moves to a second row, right-aligned |
| 3 | `TrailingRailPanel`: `StaticHost` (gate/static control) + chevron | **Never wraps**; gate-to-chevron spacing is `GlassSettingsToggleChevronSpacing` (8 px) |

Trailing gaps: ControlsTable → TrailingRail **8 px** (`TrailingRailPanel` left `Margin`); gate → chevron **8 px** (panel spacing). Collapse the panel when it has no StaticHost and `ShowChevron=False`, avoiding an extra 8 px on option rows.

**Gate slot:** when there is no gate (`ShowGateSwitch=False`), put `HeaderActions` in `StaticHost`; the controls table then has 0–1 cells (for example, a slider). An empty table has zero width and does not affect the threshold.

### Control cells

[`SpoilerHeaderControlCell`](../../GlassSettings/Controls/SpoilerHeaderControlCell.xaml) is an inner **label (`Auto`) | control** table:

- `ComboBox`: fixed measured width.
- `ToggleSwitch`: constrain to **44 px** (`Width`/`MinWidth`/`MaxWidth`) in a cell. The WinUI template reserves about 154 px for On/Off content; without the constraint, about 110 px of unused space remains to the right of the switch thumb.
- `CheckBox`: put its label in `Content` and use `Label=""` (not `HubInlineLabel`). `SetCellFromLegacy` automatically collapses the cell when given `HubInlineLabel` + `CheckBox`.
- `Slider` / `CreateSliderValueSuffixPanel`: clamp to **120–200 px** through [`GlassSettingsSliderMetrics`](../../GlassSettings/Controls/GlassSettingsSliderMetrics.cs).

[`SpoilerHeaderControlsTable`](../../GlassSettings/Controls/SpoilerHeaderControlsTable.xaml) supports up to two cells; spacing is `GlassSettingsRowControlSpacing`.

```csharp
row.HeaderControlsTable.SetCell(0, "Effect", effectCombo);
row.HeaderControlsTable.SetCell(1, "Corners", cornerCombo);
// Legacy HubInlineLabel:
row.HeaderControlsTable.SetCellFromLegacy(0, hubInlineLabel);
```

### Shared layout engine

| Component | File |
|---|---|
| Layout engine | [`SpoilerHeaderLayoutEngine.cs`](../../GlassSettings/Controls/SpoilerHeaderLayoutEngine.cs) |
| Host (`SizeChanged`) | [`SpoilerHeaderLayoutHost.cs`](../../GlassSettings/Controls/SpoilerHeaderLayoutHost.cs) |
| Row bridge | [`SpoilerHeaderRowLayoutBridge.cs`](../../GlassSettings/Controls/SpoilerHeaderRowLayoutBridge.cs) |
| Metrics | [`SpoilerHeaderLayoutMetrics.cs`](../../GlassSettings/Controls/SpoilerHeaderLayoutMetrics.cs) |

**Inline shrink order (two phases):**

1. Shrink the controls table max→min (slider 200→120) while the title remains at its natural width. The slider shrinks first.
2. Shrink the title to 150 px while the controls table stays at min width. The title shrinks last.
3. Stack when `available < inlineMin`.

When width increases, reverse the sequence: grow title to natural width, then controls (slider 120→200). With no slider (fixed combo/toggle), `controlsMin == controlsMax`; only the title flexes.

**Title-to-controls gap:** **10 px** (`GlassSettingsTitleControlsGap` / `TitlePanel` right `Margin`). Included in `MeasureInlineMinWidth` and `controlsBudget`.

**Inline clamp:** after `ApplyInlineWidths(budget)`, set the table's **`MaxWidth = budget`** (do not set a fixed `Width`) and left-align cells. Fixed-width combos remain visible and the table does not stretch beyond its content.

**Stack/unstack threshold:** `inlineMin = fixedRails + title(150) + TitleControlsGap + controlsTable.MeasureMinWidth()`; do not use manual estimates. Unstack when `available >= inlineMin + 1 px` (symmetric ±1 px).

Row controls attach the host in `Loaded`:

```csharp
_layoutHost.Attach(RootBorder, HeaderChrome, ActionsBelowHost,
    SpoilerHeaderRowLayoutBridge.CreateOptions(HeaderChrome, hasGateRail: true),
    () => GateSwitch.IsOn);
```

### Controls using adaptive layout

| Control | Notes |
|---|---|
| `SettingsSystemGateExpander` | Gate → StaticHost; `ShowGateSwitch=False` → actions in StaticHost |
| `SettingsFlatGateRow` | Call `RefreshHeaderLayout()` after directly changing the table |
| `SettingsNavigateRow` | Stackable controls → ControlsTable; toggle → StaticHost |
| `SettingsOptionRow` | Combo/toggle in ControlsTable; `hasGateRail: false`; no trailing rail |
| `DwmOpacityGroupRow` | Combo → StaticHost (split); slider → cell 0 |

Minimum spoiler-title width: `GlassSettingsSectionTitleMinWidth` = **150 px**.

### Header anti-patterns

- `HeaderActionsInlineWidthEstimate` is obsolete; width is measured automatically.
- `HubRowActionsGrid` is obsolete; use two cells in `SpoilerHeaderControlsTable`.
- `SliderBelowHeaderOnly` / `SpoilerHeaderAdaptiveLayout` were replaced by StaticHost + ControlsTable.
- Do not debounce header `SizeChanged` with a timer.
- Do not use 48 px hysteresis to unstack headers; use ±1 px.

### Right-align header actions

| State | Host | Alignment |
|---|---|---|
| Inline (in header) | `SpoilerHeaderGrid.HeaderActionsHost` | Root `HeaderActions`: `HorizontalAlignment="Right"`; do not align it under the title column |
| Wrapped (new row) | `ActionsBelowHost` | `HorizontalContentAlignment="Right"`; child controls use `HorizontalAlignment="Right"` (except suffix Grid: inner `Slider` remains `Stretch`) |

`SettingsSystemGateExpander`, `SettingsFlatGateRow`, `DwmOpacityGroupRow`, and `SettingsNavigateRow` use `SpoilerHeaderAdaptiveLayout.ApplyActionsAlignment`.

Avoid left-aligned inline actions, two star columns for Title + Slider (Slider must be `Auto`), fixed outer `Width` on suffix panels (use `ApplyAdaptiveSliderPanelWidth`), a 200 px `MaxWidth` on the Slider column when the suffix panel can reach 248 px, early returns that skip slider-width recalculation in stacked mode, and recursively setting right alignment on suffix-Grid children (`IsSliderValueSuffixPanel`), which breaks the track's star column.

---

<a id="паттерн-1b-platformschedulerrow-на-странице-система"></a>

## Pattern 1b — `PlatformSchedulerRow` on the System page

As on Popup pages ([`PopupHubPage.xaml.cs`](../../GlassSettings/Pages/Glass/PopupHubPage.xaml.cs)), create controls independently with `new`; do **not** extract children from another `UserControl`. WinUI can throw `ArgumentException` when assigning such a child to `ContentPresenter.Content`.

| Element | Creation | Placement | Wraps? |
|---|---|---|---|
| `PlatformSchedulerStackableActions` | `new` standalone `UserControl` | `HeaderActions` → `ActionsBelowHost` when width is insufficient | **Yes**, right-aligned |
| Install `GlassSettingsLabeledToggleSwitch` | `new GlassSettingsLabeledToggleSwitch()` | `TrailingContent` (column 3 + chevron) | **No** |
| Split ↔ toggle gap | `GlassSettingsSplitButtonSpoilerMargin` (0,0,8,0) | — | — |
| Split width | `GlassSettingsSplitButtonWidth` (**140** = status + `SplitFlyoutPartWidth` 36) | — | — |
| Inline estimate | `GlassSettingsPlatformSchedulerStackableWidth` (**230**) | — | — |

**Dual Glass (OS x64 + Settings x64):** two pattern-1b navigation rows, “Glass Platform x86” and “Glass Platform x64”. Each has its own `PlatformSchedulerStackableActions` in `HeaderActions` and its own install gate in `TrailingContent` (install/remove only its architecture). OpenGlass still uses one pair.

### Required connection order

1. Call `AddNavigateSection` so the navigation row is in the visual tree (`SectionList.Children`).
2. Call `AttachToNavigateRow(navRow)`:
   - Set `HeaderActions = stackable` and `TrailingContent = installGate`.
   - For Dual, make independent x86 and x64 calls; do not share a gate.
   - Set `HeaderActionsInlineWidthEstimate` to `GlassSettingsPlatformSchedulerStackableWidth` (230).
3. Keep logic in `PlatformSchedulerRow` (a class without XAML, not a `UserControl`).

```csharp
_ogRow = new PlatformSchedulerRow { Kind = PlatformSchedulerKind.OpenGlass };
_ogNav = NavHost.AddNavigateSection(/* … */);
_ogRow.AttachToNavigateRow(_ogNav);
```

`SettingsNavigateRow` assigns `TrailingContent` to `HeaderChrome` only after the navigation row is `Loaded`.

### Layout after navigation

On first navigation to System, `RootBorder` can be **0 px** wide for the first frame. [`SpoilerHeaderLayoutHost`](../../GlassSettings/Controls/SpoilerHeaderLayoutHost.cs) performs a one-shot retry (max 3) when `available <= 0`; the page also calls `RefreshHeaderLayout()` on navigation rows in a deferred pass after `Loaded`:

```csharp
_ogNav?.RefreshHeaderLayout();
_glassNav?.RefreshHeaderLayout();
_glassNavX86?.RefreshHeaderLayout();
_glassNavX64?.RefreshHeaderLayout();
```

For a navigation row with `TrailingContent` (toggle), use `CreateOptions(..., hasGateRail: trailing is not null)` to reserve `TrailingToggleRail` before the toggle is fully measured.

Inline threshold follows pattern 1: padding + icon + **title (150)** + `HeaderActions` (~220) + **toggle rail** (~52) + chevron. `ActionsUnstackHysteresis` = 48.

Files: [`PlatformSchedulerRow.cs`](../../GlassSettings/Controls/PlatformSchedulerRow.cs), [`PlatformSchedulerStackableActions.xaml`](../../GlassSettings/Controls/PlatformSchedulerStackableActions.xaml), [`SettingsNavigateRow.xaml.cs`](../../GlassSettings/Controls/SettingsNavigateRow.xaml.cs), [`SystemPage.xaml.cs`](../../GlassSettings/Pages/SystemPage.xaml.cs).

**Anti-patterns:**

- Putting the entire `PlatformSchedulerRow` in `TrailingContent` makes the toggle move when actions wrap.
- Exporting a `StackPanel` / `ToggleSwitch` from inside one `UserControl` into both `HeaderActions` and `TrailingContent` can crash navigation.
- Using `CreateOptions(..., hasGateRail: false)` with `TrailingContent` clips the split button on the first frame (trailing initially measures as chevron-only).
- Relying only on `SizeChanged`, without a retry for `available <= 0`, leaves the split button misaligned/clipped until manual resize.

---

## Pattern 2 — Expander body (not the header)

The spoiler **header** (`SpoilerHeaderGrid`, `SpoilerHeaderLayoutEngine`) follows [Pattern 1](#pattern-1--spoiler-headers-shared-layout). Do not mix header rules with body layout.

<a id="2a-без-пикера--settingsparameterpanel-4-col-body-table"></a>

### 2a. Without a picker — `SettingsParameterPanel` (four-column body table)

| Rule | Behavior |
|---|---|
| Container | `BodyHost` → [`SettingsParameterBodyLayout.CreateBodyTable`](../../GlassSettings/Controls/SettingsParameterBodyLayout.cs) |
| Columns | **0** label \| **1** control \| **2** label \| **3** control; dual rows use `AddDualRow`, single rows use `AddSingleRow` |
| Width budget | `ResolveBodyContentWidth()` = `LayoutRoot.ActualWidth` − **44 px padding** (28+16) |
| Dynamic inset | `BodyHost.Padding.Right` after `UpdateParameterBodyLayout`; do not apply inset when `metrics.TableWidth <= 0` |
| **Shrink phases** | **A:** reduce right inset (`BodyHost.Padding.Right`) while table remains at max content width. **B:** inset reaches min; shrink table to `minRowContent`. **C:** when `layoutW < row.InlineMinWidth`, wrap only that dual row (columns 2/3 move below); unwrap at `layoutW >= InlineMinWidth + 1`. |
| Implementation | A→B→C: `ComputeTableWidthAndInset` + `ClampTableWidthToBudget`; slider tracks **120–200 px**; wrap **dual rows only** (`AddDualRow`) |
| `cachedMin` | `InlineMinWidth` per dual row (inline four-column state); `CachedMinInlineWidth` is the max. Cache on first inline layout; clear with `InvalidateParameterBodyLayoutCache` / `RefreshLayout()`. |
| Single rows | `AddSingleRow` always uses columns 0/1; never wraps or merges with another single row into a pseudo-dual row |
| Dual rows | `AddDualRow`: primary in columns 0/1, secondary in columns 2/3 (inline); tag the primary control with `DualRowPrimaryTag` for `EnsureLogicalRows` |
| Leaf controls | ComboBox / NumberBox / ToggleSwitch use style `MinWidth`/`Width`; do not call `ClearValue` or set programmatic `MaxWidth`. Programmatic width is for Slider only. |
| `table.Width` | Engine-provided compact width; never set `Width = 0` while Grid children exist (or `ClearValue(Width/MaxWidth)`) |
| Expand layout | `WireExpandedLayoutRefresh` → `RefreshLayout()` (invalidate + layout); one-shot retry, max 3 frames, when `layoutW == 0`; never re-enqueue indefinitely for `layoutW <= 0` |
| Gate inside divider | `SettingsDividerExpander` → `SettingsSystemGateExpander` → `SettingsParameterPanel`: refresh on both expansions (`AdvancedExpander_OnExpanded` for gate chrome and `WireExpandedLayoutRefresh` on gate → `RefreshLayout()`) |
| `layoutW <= 0` | Return early for a collapsed Expander; relayout on `SizeChanged` / expansion |
| Resources | `GlassSettingsParameterBodyInnerPairGap` (12), `GlassSettingsPickerBodyLabelControlGap`, `GlassSettingsPickerBodyTableRightInset`; use `TryGetValue` in `ReadResource` |
| Description / default | Row 0 description; row 3 default action |
| Diagnostics | `$env:ParameterBodyLayoutTrace=1` → `[ParameterBodyLayout]` |

Files: [`SettingsParameterPanel.xaml`](../../GlassSettings/Controls/SettingsParameterPanel.xaml), [`.xaml.cs`](../../GlassSettings/Controls/SettingsParameterPanel.xaml.cs), [`SettingsParameterBodyLayout.cs`](../../GlassSettings/Controls/SettingsParameterBodyLayout.cs), [`SettingsSystemGateExpanderLayout.cs`](../../GlassSettings/Controls/SettingsSystemGateExpanderLayout.cs) (`WireExpandedLayoutRefresh`).

References: [`DwmGlassDetailPage`](../../GlassSettings/Pages/Dwm/DwmGlassDetailPage.xaml) (window/caption styles), [`PopupHubPage`](../../GlassSettings/Pages/Glass/PopupHubPage.xaml) (`AnimationPanel`), [`DwmSettingsHubPage`](../../GlassSettings/Pages/Dwm/DwmSettingsHubPage.xaml) (`HooksPanel`, gate inside divider).

**Parameter-body anti-patterns:**

- Indexing `Application.Current.Resources[key]` without `TryGetValue`; missing keys can throw `COMException`.
- Scheduling/re-enqueueing a deferred layout pass for every `layoutW == 0`; this can hang the UI when the panel is in a collapsed Expander.
- `ApplyControlColumnWidth` + `ClearValue(MinWidth)` on ComboBox; the control can be 0 px before template application.
- Setting NumberBox `MaxWidth` below its style width (150) during resize can make it disappear.
- Letting `tableWidth > layoutWidth` without a clamp puts columns 2/3 outside the Expander clip.
- Applying `ApplyBodyHostInset(layoutWidth)` when `maxRowContent == 0`; padding consumes all body width.
- Merging two consecutive `AddSingleRow`s into one dual row (manually or through `EnsureLogicalRows` heuristics); the second control moves into columns 2/3 of another row (regression examples: classic border toggle, glow mode).
- Global wrapping across the whole table; single rows always stay in columns 0/1, and only rows with `HasSecondary` wrap.

<a id="2b-с-пикером--settingscolorpickerpanel-body-table"></a>

### 2b. With a picker — `SettingsColorPickerPanel` (body table)

See [the `SettingsColorPickerPanel` body pattern](GlassSettings-detail-cards.md#тело-спойлера-с-settingscolorpickerpanel-строгий-паттерн) for the complete left-column description.

Outer `LayoutRoot` table: adaptive info column | divider | fixed-rail picker.

Inner `FooterContent` body table: column 0 labels (width = widest label via `SyncLabelColumnWidths`), column 1 controls **120–200 px**; dynamic gap comes from `FooterHost.Padding.Right` (shrink inset first, then column 1).

| Rule | Behavior |
|---|---|
| Panel width constraint | `GetLayoutHostWidth()` = `LayoutRoot.ActualWidth` (fallback `ActualWidth`); do **not** use `InfoColumn.ActualWidth` as budget |
| Inline info-content budget | `ResolveInfoContentWidth` = host − picker rail − divider − **info padding (28+16=44)**; do **not** subtract `BodyTableRightInset` (computed only) |
| `FooterContent` body table | `UpdateBodyTableLayout(table, layoutWidth)` → compact `table.Width = label + track + trailing`; after update apply inset with `ApplyFooterHostInset(metrics.RightInset)` |
| Column-1 track | **120–200 px** through `ComputeBodyTableTrackAndInset`: shrink inset first, then column 1 |
| Inline/stack threshold | LayoutRoot → PickerZone slot; `cachedMin` = padding + `EstimateMinimumInfoContentWidth`, captured once when panel content is created; `cachedPickerRail` is measured from picker column |
| Inline ↔ stacked | Stack if `slot < cachedMin`; unstack if `slot >= cachedMin + 1 px` (stacked prediction: `host − cachedRail − separator`). Do not use `EstimateInlineMinWidth` / `PickerInlineRail`. |
| Diagnostics | `$env:PickerBodyLayoutTrace=1` → Debug Output `[PickerBodyLayout]`; see [`SettingsPickerBodyLayoutTrace.cs`](../../GlassSettings/Controls/SettingsPickerBodyLayoutTrace.cs) |
| Difference from composition hero | Hero has no picker/inset host; do not copy `ApplyCompositionTableWidth` to picker body |
| `FooterContent` | Body table for blur, glow rows, checkbox (auto-wrap through `NormalizeFooterContent`) |
| Hidden footer | `SetFooterContentVisible(false)` excludes it from the threshold (Vista blur) |
| Default button | Bottom anchor in the left column (`DefaultActionPanel`), not below the checkbox |
| Info-column dividers | Top and bottom dividers span full column; `DefaultActionPanel` stretches, button is left-aligned |

Files: [`SettingsColorPickerPanel.xaml`](../../GlassSettings/Controls/SettingsColorPickerPanel.xaml), [`.xaml.cs`](../../GlassSettings/Controls/SettingsColorPickerPanel.xaml.cs), [`SettingsPickerBodyLayout.cs`](../../GlassSettings/Controls/SettingsPickerBodyLayout.cs).

---

## Pattern 3 — Hero blocks with cards

### References

| Page | Hero block | Example |
|---|---|---|
| `DwmThemeDetailPage` | Preview + “Rendering policy” card | [`DwmThemeDetailPage.xaml`](../../GlassSettings/Pages/Dwm/DwmThemeDetailPage.xaml) |
| `VisualStylesPage` | Preview + Quick Actions cards | [`VisualStylesPage.xaml`](../../GlassSettings/Pages/VisualStylesPage.xaml) |

### XAML structure

```xml
<Grid x:Name="HeroLayoutHost" ColumnSpacing="24" RowSpacing="16">
    <Grid.ColumnDefinitions>
        <ColumnDefinition x:Name="PreviewColumn" Width="Auto" />
        <ColumnDefinition x:Name="ActionsColumn" Width="2*" MinWidth="200" />
    </Grid.ColumnDefinitions>
    <Grid.RowDefinitions>
        <RowDefinition Height="Auto" />
        <RowDefinition Height="Auto" />
    </Grid.RowDefinitions>
    <Border x:Name="PreviewCard" Grid.Row="0" Grid.Column="0" />
    <Border x:Name="ActionsCard" Grid.Row="0" Grid.Column="1" />
</Grid>
```

Preview footprint: **350×196 px**. Use a direct `SizeChanged` handler (no timer). Compute `minHeroBeside = PreviewFootprint + Gap + CardMinWidth`; current reference values are 350 + 24 + 340 = **714 px**. Use the same `width >= minHeroBeside` threshold in both directions.

When side-by-side, place preview left and card right; set card height to preview height if required. When stacked, place preview above the card and clear the card's `MaxHeight`. Update `Grid.SetColumn/Row/ColumnSpan` as the mode changes.

`CardMinWidth` must be the minimum width at which card contents remain usable (buttons do not wrap and text is not clipped). Optional Debug logging may report measured width, threshold, and transition; remove it after diagnosis or guard it with `#if DEBUG`.

### Nested content in the “Rendering policy” card

The checkboxes inside this card use an adaptive inline/stacked layout; see [`DwmThemeDetailPage.xaml.cs`](../../GlassSettings/Pages/Dwm/DwmThemeDetailPage.xaml.cs).

Hysteresis is appropriate here because the card width changes when the outer hero switches between side-by-side and stacked. Without it, the inner checkboxes can rapidly toggle around the threshold. Keep the threshold and hysteresis in the page's current layout metrics; do not duplicate stale sample constants.

---

## Pattern 4 — Grid tiles with dynamic columns

For `ItemsView` using `UniformGridLayout` (theme tiles, reflections, materials), adapt automatically with `MaximumRowsOrColumns`; no manual calculation is needed.

Reference: [`DwmThemeDetailPage.xaml.cs`](../../GlassSettings/Pages/Dwm/DwmThemeDetailPage.xaml.cs), `UpdateTilesLayout` for empty-state visibility.

---

## Pattern 5 — Hosted dialogs

A body with content-aware layout implements [`IHostedDialogAdaptiveBody`](../../GlassSettings/Services/HostedDialogTypes.cs). After `ApplyHostedDialogBounds`, the host calls `OnHostedDialogBoundsChanged(EffectiveWidth, EffectiveHeight)` through `MainWindow.NotifyHostedDialogBodyBounds`. Do not debounce inside the body; debounce only `DialogBoundsHost`.

The body may override `GetHostedDialogMinWidth()`. The host reads it before `HostedDialogBoundsHelper.Compute`. When the body's layout mode changes, call `HostedDialogHostContext.RequestBoundsRefresh()`.

The body may also subscribe to its own `SizeChanged`, as `SpoilerHeaderLayoutHost` does.

File-picker reference: [`ExecutableFilePickerPanel`](../../GlassSettings/Controls/Processes/ExecutableFilePickerPanel.xaml.cs) + [`ExecutableFilePickerLayoutMetrics`](../../GlassSettings/Services/ExecutableFilePickerLayoutMetrics.cs): compact at `width <= 583`, inline at `width >= 585`, ±1 px hysteresis; minimum shell widths **534** (compact) / **584** (inline).

Bounds area: `HostedDialogHost` on `RootGrid`, `RowSpan="2"`, after the overlay, with `Margin.Top = AppTitleBar.ActualHeight`; see [hosted dialog vertical bounds](GlassSettings-hosted-dialog.md#vertical-bounds-area).

See also [GlassSettings-hosted-dialog.md](GlassSettings-hosted-dialog.md).

---

## Checklist for new adaptive elements

### Spoiler with sliders

- [ ] `ActionsBelowHost` uses `HorizontalContentAlignment="Right"` in XAML.
- [ ] `UpdateActionsLayout()` calls `SpoilerHeaderAdaptiveLayout.UpdateLayout`.
- [ ] Subscribe to `SizeChanged` directly, without a timer.
- [ ] Set `HeaderActionsInlineWidthEstimate` based on measured `DesiredSize` where still applicable.
- [ ] In `SpoilerHeaderGrid`, Title is `*`; Slider is `Auto`, 120–200 px.
- [ ] Use 48 px hysteresis only for unstacking where the control's current policy requires it.
- [ ] Verify right alignment when actions wrap.

### Hero block with cards

- [ ] Grid has 2 columns + 2 rows, `ColumnSpacing=24`, `RowSpacing=16`.
- [ ] Subscribe to `SizeChanged` directly, without a timer.
- [ ] Compute `minHeroBeside = PreviewWidth + Gap + CardMinWidth`.
- [ ] Use the symmetric `width >= minHeroBeside` condition in both directions.
- [ ] Update `Grid.SetColumn/Row/ColumnSpan` for elements on transition.
- [ ] Optionally constrain card height in side-by-side mode.
- [ ] Add temporary Debug logging only when needed for diagnosis.

---

## Anti-patterns

- **Debounce timer for layout:** adds 8–32 ms of lag and allows controls to collapse before wrapping.
- **Unjustified asymmetric thresholds:** can cause inconsistent return behavior. Use hysteresis only when changing inner content width causes oscillation.
- **Remembering the width at wrap time:** a resize jump can record a width below the true side-by-side minimum, causing premature unstacking.
- **`Frame.GoBack()` from a breadcrumb:** unrelated to layout, but often touched alongside hero navigation; see [development — breadcrumb and Back](GlassSettings-development.md#navigation-breadcrumb-and-back).

---

## Two-cell action + slider arrangement

In stacked mode, constrain the **entire** `SpoilerHeaderControlsTable` to the actual `ActionsBelowHost` viewport. Do not give each cell the full available width. Subtract fixed cells and gaps from one shared budget first, then distribute the remainder through `ApplyInlineWidths`; preserve the 120–200 px track policy. `SpoilerHeaderLayoutHost` also observes changes to below-host width without a timer because the outer Expander can be wider than the inner header viewport.

For an action + slider pair, `StackFixedActionBelowSlider` is opt-in (enabled on the reflection collection header). Below the sum of both **measured** cell minimums and `GlassSettingsRowControlSpacing`, stack the slider in the upper row (the second header row) and the action below it (third row). Right-align both; use the shared 8 px vertical gap. Return to one row at `available >= measuredMin + 1 px`. The shared layout engine remains responsible for returning the whole table inline. Reset row/column/span and alignment on each transition so repeated resizes do not accumulate a third row or stale constraints. Pages must not implement their own `SizeChanged` handlers, timers, estimates, or threshold logic.
