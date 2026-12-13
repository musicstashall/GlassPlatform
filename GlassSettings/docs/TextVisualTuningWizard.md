# Text Ink Visual Tuning Wizard (`TextVisualTuning`)

Preview rendering: [`glasscore-text.md`](../../GlassCore/docs/glasscore-text.md) (hero / `PaintTextPreviewToBuffer`).

---

## Modules and code

| Component | Path | Responsibility |
|---|---|---|
| Wizard window | [`TextVisualTuningWindow.xaml.cs`](../../GlassSettings/TextWizard/TextVisualTuningWindow.xaml.cs) | Navigation, cache, page transitions |
| Step logic | [`TextVisualTuningWizardEngine.cs`](../../GlassSettings/Core/Text/TextVisualTuningWizardEngine.cs) | Presets, `_working`, replay, Apply/Go |
| Page cache | [`WizardPreviewCacheStore.cs`](../../GlassSettings/TextWizard/WizardPreviewCacheStore.cs) | `Ar[page]` → slot, invalidation, STA rendering |
| ArN model | [`WizardPreviewPageSlot.cs`](../../GlassSettings/TextWizard/WizardPreviewPageSlot.cs) | `ArN[6][3]`, traversal, markers |
| Slot construction | [`WizardPreviewSlotBuilder.cs`](../../GlassSettings/TextWizard/WizardPreviewSlotBuilder.cs) | Engine snapshot → ArN |
| UI from cache | [`WizardPreviewMapRenderer.cs`](../../GlassSettings/TextWizard/WizardPreviewMapRenderer.cs) | Cards, scrolling, chrome |
| Selection synchronization | [`WizardPreviewSelectionSync.cs`](../../GlassSettings/TextWizard/WizardPreviewSelectionSync.cs) | Engine ↔ markers ↔ UI |
| Bitmap (STA) | [`WizardPreviewBitmapFactory.cs`](../../GlassSettings/TextWizard/WizardPreviewBitmapFactory.cs), [`WizardPreviewRenderScheduler.cs`](../../GlassSettings/TextWizard/WizardPreviewRenderScheduler.cs) | GDI off the UI thread |
| Card | [`WizardInkPreviewCard.xaml.cs`](../../GlassSettings/Controls/WizardInkPreviewCard.xaml.cs) | Batch bitmap assignment |

### Window backdrop

The wizard window always uses Acrylic and does not read the main window's `WindowBackdrop` setting. On Windows 11 it uses `DesktopAcrylicBackdrop`. On Windows 10, a separate [`Win10AcrylicWindowBackdropService`](../../GlassSettings/Services/Win10AcrylicWindowBackdropService.cs) applies native SWCA ET4 with the same policy/fallback, startup commit, and geometry synchronization as the main window. `RootGrid` provides the transparent composition surface; nested `ThemeSceneRoot` supplies the actual user-selected control theme. See [GlassSettings-window-backdrop.md](GlassSettings-window-backdrop.md) for the shared architecture.

---

## ArN[6][3] cache structure

Each wizard **page** is stored as a root `WizardPreviewTierNode` (up to 6 rows).

| Column | `WizardPreviewMapRow` field | Contents |
|---|---|---|
| **0** | `Preset` | Leaf: `WizardPreviewBlock` + `BitmapBuffer` + `WizardSelectionPath` |
| **1** | `Nested` | Child tier (the same ArN[6][3] structure, recursively) |
| **2** | `Marker` | `0` or `1`; marks the selected row **at this tier** |

The page root is `WizardPreviewPageSlot.Root`.

Global cache: `WizardPreviewCacheStore`, a `List<WizardPreviewPageSlot?>` indexed by step.

### UI modes derived from the structure

| Mode | Condition | Example |
|---|---|---|
| **SingleTier** | No row has `Nested` | Screen 1 (fork 2), screen 5 (blend 6) |
| **Tiered** | At least one row has `Nested` | Screens 2–4 (gamma + contour / pseudo) |

`FlatGridColumns` on each tier specifies the number of flat-grid columns (2 or 3).

### Tier recursion

- Column 1 may contain a complete child `WizardPreviewTierNode`; that node's rows may themselves contain `Nested`.
- The product currently implements **two tiers** (top row + scrolling lower tier). Three-tier layouts can be added by extending `Nested` in the builder and `WizardPreviewMapRenderer`, without changing the ArN model.

---

## Selection markers (column 2)

The **source of truth for card highlighting** is the page-cache markers (`Marker == 1` on exactly one row per tier). The engine keeps a **duplicate** selection in `_selectedBlockPerPage` / `_topColumnPerPage` / `_bottomColumnPerPage` / `_bottomRowActivePerPage`; these arrays support `ReplayWorkingProfileUpTo`, `ApplyStepChoice`, and `GoNext`/`GoBack` before `PopulateFromMap`.

| Event | Behavior |
|---|---|
| **Build slot** (`WizardPreviewSlotBuilder`) | Set markers on the **root** tier from the engine; do **not** set markers on nested tiers |
| **Card click** | Engine → `OnSelectionMutated` → in-place `ApplyEngineToSlot` on the current cached page |
| **Populate / Back (cache hit)** | `RestoreEngineFromSlot` reads markers; `ApplySlotMarkersToCards` updates `IsCardSelected` |
| **Change selection on step N** | `InvalidateFrom(N+1)` + `ResetForwardSelections(N+1)`; **both are required** |

Marker API: `WizardPreviewSelectionMarkers` (`SetMarkedRow`, `FindMarkedRow`, `ClearNestedMarkers`).

---

## Selection mechanics

### Two state tracks

| Track | Location | Purpose |
|---|---|---|
| **ArN markers [column 2]** | `WizardPreviewPageSlot` in cache | Highlight cards and restore selection on Back from bitmap cache |
| **Engine arrays** | `_selectedBlockPerPage`, `_topColumnPerPage`, … | Replay `_working`, commit on `GoNext`, and provide defaults when rebuilding forward pages |

During **Populate**, markers overwrite the runtime engine state (`RestoreEngineFromSlot`). On a **click**, the engine updates markers on the current page (`ApplyEngineToSlot`). Desynchronizing these tracks commonly causes the wrong item to appear selected on the next page.

### Click path (`WizardSelectionPath`)

Each preset leaf carries `WizardSelectionPath(Row, Column, PresetIndex, Role)`:

| `Role` | Screen | `Row` | `PresetIndex` | Handler |
|---|---|---|---|---|
| `FlatBlock` | SingleTier (fork, blend) | Card index 0…N−1 | 0 | `SelectBlock` |
| `TopRow` | Tiered, top row | Gamma column 0…2 | 0 | `SelectTopColumn` |
| `BottomRow` | Tiered, child tier | **Parent** top-row column | Index in nested tier 0…2 | `SelectBottomColumn` / toggle-off |

`ApplySelection(path, toggle)` is the single entry point from `WizardPreviewMapRenderer`.

### SingleTier (flat grid)

- One marker on the root tier: `Rows[i].Marker = 1`.
- Highlighting: card `i` is selected iff `FindMarkedRow(root) == i`.
- Engine defaults on initialization: page 0 → block `0`; other pages → block `1` (middle column / blend).

### Tiered (top row + child tier)

**Top row (3 cards):**

- Marker: `root.Rows[topCol].Marker = 1`; all other root rows are `0`.
- Click: `SelectTopColumn(topCol)` **clears** the lower selection (`ClearBottomSelectionInternal`: `bottomRowActive = false`).
- Clear markers on **all** nested tiers (`ClearNestedMarkers`); the contour is off until the user selects a lower-row card.

**Child tier (9 cards in one horizontal list):**

- In ArN, each root row has a `Nested` tier with 3 presets; the UI **flattens** them into one row: `[col0₀,col0₁,col0₂, col1₀,col1₁,col1₂, col2₀,col2₁,col2₂]`.
- Flat index `i` maps to `parentRow = i / nestedPerRow`, `childCol = i % nestedPerRow` (`nestedPerRow` is usually 3).
- Highlight a lower card only when both conditions hold:
  - `parentRow == FindMarkedRow(root)` (the same top column is selected);
  - `childCol == FindMarkedRow(root.Rows[parentRow].Nested)` (a marker exists in that selected column's nested tier).
- If the top column is selected but its nested tier has no marker, **no** lower card is selected. This represents “contour off” when only gamma is selected.

**Clicking a lower card:**

- Use `toggle: true` for the bottom row; `PressedCallback` (not `CardPressed`) is more reliable inside a `ScrollViewer`.
- If `path.Row != _topColumn`, **ignore** the click; a preset in another column of the scrolled strip must not change the selection.
- Clicking the **already selected** lower card again (`toggle && bottomActive && bottomCol matches`) calls `ClearBottomSelection`; the contour is removed while the top column remains selected.

### Selection defaults (initialization and forward reset)

| Field | Page 0 | Pages 1…4 |
|---|---|---|
| `_selectedBlockPerPage` | `0` | `1` |
| `_topColumnPerPage` | — | `1` (middle column) |
| `_bottomColumnPerPage` | — | `0` |
| `_bottomRowActivePerPage` | — | `false` |

If a paired page has no marker after restore, use `topRow = 1` as fallback.

### Required click sequence

```
CardPressed / PressedCallback
  → Engine.ApplySelection(path, toggle)
  → Select* (early return if selection is unchanged)
  → OnSelectionMutated:
       ReplayWorkingProfileUpTo(step)     // update _working immediately
       ResetForwardSelections(step + 1)   // reset engine defaults for later pages
       SelectionChanged(step)
  → Window.OnEngineSelectionChanged:
       ApplyEngineToSlot(cache[step])     // markers on current page
       InvalidateFrom(step + 1)           // null cached pages step+1…
       SyncSelectionChrome()
       ScrollBottomRowToTopColumn()
```

Do **not** call `ConfigurePage` or rebuild the current page on a click. Update markers in place and invalidate only forward pages.

---

## Resetting selection

### Local reset (top-column change)

`SelectTopColumn` calls `ClearBottomSelectionInternal`; nested cache markers are cleared on the next `ApplyEngineToSlot`. The preview profile uses the new column's gamma **without** a contour (`ApplyPseudoOff` in `BuildGammaContourChoiceProfile`).

### Toggle off the lower tier

Clicking the active lower card again sets `bottomRowActive = false` and clears nested markers. This is the wizard branch without pseudo on screens 2–3.

### Reset forward pages (selection changes on step N)

Two parallel actions are required; **both must be performed** to avoid regressions:

| Action | Effect | If omitted |
|---|---|---|
| `InvalidateFrom(N+1)` | Clears `Ar[N+1]…` in cache | Old bitmaps and markers reappear on Back/forward navigation |
| `ResetForwardSelections(N+1)` | Resets `_topColumnPerPage` and other engine defaults | Rebuilt slots receive the **old** engine selection; the next step stays selected |

After invalidation, the next visit to step N+1 calls `SlotBuilder.Build` → `ApplyEngineToSlot` with reset engine defaults.

### Back versus changing selection

| Navigation | `_working` | Cache / markers |
|---|---|---|
| **Back** | Does not replay the entire chain | Cache hit restores bitmap and markers as on the previous visit |
| **Change selection on current step** | `ReplayWorkingProfileUpTo` | Current page: update markers in place; forward pages: invalidate + reset |

`GoBack`/`GoNext` call `RestorePageSelection(step)` from the **engine arrays**; `PopulateFromMap` then reconciles from **cache markers**. On a cache hit, the markers are canonical for the UI.

---

## Card dependencies in tiered lists

```
Top:  [G0] [G1●] [G2]     ← root.Marker on row 1
                │
Bottom: … G1₀  G1₁●  G1₂ … ← only nested row parentRow=1; marker on G1₁
       └─ 9 cards in the strip, about 3 visible in the scroll viewport
```

| State | Top selected | Bottom selected |
|---|---|---|
| Gamma only | `root.Rows[k].Marker=1` | None (`childMarked = -1`) |
| Gamma + contour | Same `k` | `root.Rows[k].Nested.Rows[j].Marker=1` |
| Change top column | New `k` | Clear nested markers; scroll to section `k` |

Engine bottom-block indexing (`BottomPresetIndex(topCol, j) = 3 + topCol×3 + j`) matches the leaf order from `CollectDescendantPresets`.

---

## Scrolling the child tier

### Layout

- Nine cards in a horizontal `StackPanel` inside a `ScrollViewer`.
- Row viewport width: `3 × TextLayerFootprintWidth + 2 × CardSpacing` = **1004** px; `WizardCardListHostWidth` = **1016**; `WizardCardListRowHorizontalSpill` = **6** px on each side, same for the top and bottom tiers. `WizardCardListAreaHeight` = **412** (includes **16 px** `WizardCardRowInteractiveShadowSpillBottom` for hover/selection). Divider spacing `WizardChromeSectionGap` is **12 px**.
- **Window:** `WindowHeight` = **712** px. The top information block is fixed for **4** hint lines (`WizardInfoBlockHeight` = **148**). Footer: `FooterChromeHeight` = **2×12 + 32** = **56** px (excluding `pad.Bottom`); buttons are centered in the band and do not stretch between pages. The bottom divider is lifted by `FooterDividerLift` (**12** px using margin, without moving buttons).
- `HorizontalScrollMode = Disabled`: users do **not** scroll with gestures; only programmatic `ChangeView` moves the row. Otherwise scrolling can capture pointer input and break lower-card clicks.

### Offset formula

After `UpdateLayout()`:

```
topMarked = FindMarkedRow(root);  if < 0 → 1
firstPreset = topMarked * nestedPerRow
offsetX = firstPreset * (TextLayerFootprintWidth + CardSpacing)   // 340 px per step
ScrollViewer.ChangeView(offsetX, null, null, disableAnimation: false)
```

Example: `topMarked = 2`, `nestedPerRow = 3` → `firstPreset = 6` → scroll by 6×340 px to the third group (G2₀…G2₂).

### When scrolling is requested

| When | Method |
|---|---|
| After page reveal | `RevealPopulatedPage` → `ScheduleScrollBottomRowToTopColumn` |
| After click / selection change | `OnEngineSelectionChanged` → `ScrollBottomRowToTopColumn` |
| Before ScrollViewer is loaded | `Schedule…` subscribes to `Loaded`, then calls `TryScroll` once |

**Important:** scroll from **`topMarked` in cache markers**, not from unsynchronized engine state; otherwise Back may show the wrong group.

### Click handling in the scroll row

- Bottom row: `PressedCallback` with deduplication in `RaiseCardPressed` (~15 Hz).
- Top row: `CardPressed` event.
- `HostInListView = true`; shadow/translation are cleared so cards form a compact row.

---

## Regression cases to avoid

| Symptom | Cause | Rule |
|---|---|---|
| All previews look identical | Set `SampleText`/`IsDarkTheme` in the initializer **before** `SuppressPaintInputRepaint`; `RepaintAsync` with default `Profile` overwrites `SetPreviewBitmap` | Suppress **before** paint DPs; after `await` in `RepaintAsync`, check `_batchPreviewApplied` |
| Selection on step N+1 is not cleared after changing N | `InvalidateFrom` called without `ResetForwardSelections` | Always perform **both** in `OnSelectionMutated` |
| Selection remains stuck after Back despite another click | UI reflects engine while cache has different markers | Populate → `RestoreEngineFromSlot`; click → `ApplyEngineToSlot` |
| Lower row is highlighted by default on first entry | Nested markers were set during `Build` | Build markers only on **root**; set nested markers after user selection |
| About a one-second pause on Back with cache hit | `RevealPopulatedPage` waits for `animTask` and always shows `ProgressRing` | Cache hit: ring off; populate and reveal before/in parallel with animation |
| Lower-card clicks do not arrive | `ListView`, scroll consumer, or only `CardPressed` | Use `StackPanel` + `PressedCallback`; programmatic scrolling only |
| Scroll moves to the wrong group | Offset uses `_engine.TopColumn` without syncing markers | Read `FindMarkedRow(root)` from the cache slot |
| Clicking G0₁ changes contour while G1 is selected | Missing `path.Row != _topColumn` guard | Ignore a bottom-tier click belonging to another parent row |

---

## Cache lifecycle

```
First visit to page N
  → SlotBuilder.Build (EnsurePageConfigured + snapshot → ArN)
  → RenderAllCellsAsync (STA, all leaves recursively)
  → SetPage(N)

Back to page N (cache hit)
  → TryGetCompletePage → PopulateFromMap (no re-render)
  → showLoadingRing: false; reveal finishes before animation completes

Change selection on N
  → ReplayWorkingProfileUpTo(N) — revert _working immediately
  → InvalidateFrom(N+1)
  → update current-page markers in place

WM_THEMECHANGED (wizard window)
  → CaptureAllPageMarkers (column 2) → ClearAll
  → for pages 0…StepIndex: SlotBuilder.Build → ApplyTo (markers) → RenderAllCellsAsync (new IsDarkTheme)
  → PopulateFromMap for current page; prompt uses AppThemeVisualResolver.ResolveThemeBrush

GoNext
  → ApplyStepChoice (commit to _working)
  → step++
```

Do **not** fully `ConfigurePage` and replay all previous steps on **Back**. Bitmaps come from cache; Back does not globally roll back `_working`, which is replayed only when selection changes on the current step.

---

## Preview rendering

1. **STA thread:** `WizardPreviewRenderScheduler` (one background thread with `[STAThread]`).
2. **Buffer:** `TextPreviewNative.PaintProfileToBuffer` produces straight-alpha BGRA **without** opaque compositing (as on the “Text & Fonts” hero); size **284×136**, card **316×168** (`GlassSettingsTextLayerPreviewOuterWidth/Height`).
3. **UI:** `WizardInkPreviewCard` has a transparent card background and ink over the window Acrylic. Call `SuppressPaintInputRepaint` **before** setting `SampleText`/`Profile`, then call `SetPreviewBitmap`. Otherwise a deferred `RepaintAsync` with the default profile overwrites the bitmap.

Batch mode: `SuppressLoadedRepaint`, `SetPreviewBitmap` → `_batchPreviewApplied`; after `await` in `RepaintAsync`, check `_batchPreviewApplied`.

---

## Navigation and animation

- Cross-slide: 500 ms. On **cache hit**, no `ProgressRing`; populate and reveal before awaiting `animTask`.
- On **cache miss**, show the ring until rendering is ready; populate in parallel with the transition using `ContinueWith` + `DispatcherQueue`.
- For child-tier scrolling, see **“Scrolling the child tier”** above.

---

## Engine: key contracts

| API | Purpose |
|---|---|
| `ReplayWorkingProfileUpTo(step)` | Reset `_working` from baseline, replay choices `0..step-1`, then preview the current step |
| `ApplySelection(path, toggle)` | Card click → `SelectBlock` / `TopRow` / `BottomRow` |
| `SelectionChanged` | Window invalidates forward pages and syncs markers/chrome |
| `RestoreFlatSelection` / `RestorePairedSelection` | Restore from cache markers without replay |

Paired pages: `IsPairedPage` is true for steps 1, 2, and 3 when `branchHasPseudo`.

---

## Anti-patterns

| Avoid | Reason |
|---|---|
| Repainting cards through DPs after batch bitmap assignment | Race condition → identical previews (see regression cases) |
| `InvalidateFrom` without `ResetForwardSelections` | Selection remains stuck on later steps |
| Invalidating the current page on click | Loses cache hit when navigating Back |
| Setting default nested markers during build | False selection highlight in the child tier |
| Calling `ConfigurePage` on GoBack | Unnecessary rebuild; cache already has the bitmap |
| Manually scrolling the lower row (`HorizontalScrollMode.Enabled`) | Clicks and offset drift from markers |
| Opaque bitmap compositing (`CompositeStraightAlphaOverBackground`) | Hides Acrylic; ink cannot be judged on glass |
| GDI+ | Project policy |

See **“Regression cases to avoid”** above for symptoms and fixes.

---

## Extending the wizard (new screen / third tier)

1. Add the branch to `ConfigurePage` / the engine preset builder.
2. In `WizardPreviewSlotBuilder`, create ArN rows using `Preset` and, when needed, `Nested` in column 1.
3. For a new tier, extend `WizardPreviewMapRenderer.BuildTiered` (or the recursive UI builder).
4. Set markers on the root during build; set nested markers only after user selection.
5. On selection changes, use `InvalidateFrom` to preserve the invariant that forward presets are never stale.

See also: [GlassSettings-development.md](GlassSettings-development.md), [GlassSettings-hosted-dialog.md](GlassSettings-hosted-dialog.md) (modal child dialog).
