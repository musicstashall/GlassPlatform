# GlassSettings — Colorization Page (OpenGlassGUI “Glass colors” parity)

[`DwmColorizationDetailPage`](../../GlassSettings/Pages/Dwm/DwmColorizationDetailPage.xaml) reproduces the **Glass colors** tab from OpenGlassGUI. Sources of truth: `MainFrame.Tabs.cpp::CreateGlassColorsTab` and `MainFrame.State.cpp::UpdateUIVisibility`; key semantics: [OpenGlass README](https://github.com/ALTaleX531/OpenGlass).

**Page operation pipeline:** reference implementation for the serialized pipeline is [GlassSettings-page-pipeline.md](GlassSettings-page-pipeline.md) (GlassType pivot, Composition toggles, master OFF).

## Layout (top to bottom)

| Section | Control | Key(s) |
|---|---|---|
| Top “Composition” block | Hero layout: thumbnail on the left (outside the card) + controls card on the right | Live layer thumbnail + `GlassOverrideAccent`, `ColorizationOpaqueBlend` |
| Glass type | `Pivot` (Vista / Win7) + `GlassTypeTabHost` | `GlassType` |
| Active glass color | `ActiveColorExpander` in TabHost; `FooterContent`: **Blur radius** (Vista+Win7) → **Blur balance** (Win7 only) | `ColorizationColor(Override)` + Vista: `GlassOpacity` / Win7: `ColorizationColorBalance(Override)`, `ColorizationBlurBalance(Override)` + `BlurDeviation` (gate OFF deletes; “Default” writes 30 only if key already exists) |
| Secondary color | `SecondaryColorExpander` in TabHost | Vista: `ColorizationColorInactive` + `GlassOpacityInactive`; Win7: `ColorizationAfterglow(Override)` + `ColorizationAfterglowBalance(Override)` |
| Advanced (disclosure divider) | `SettingsDividerExpander` | `ColorizationBase*`, base-color priority (`ColorizationOpaqueBlendPriority`), `ColorizationOpacity*` |

The top control stack (right of the preview) has a fixed order:
1) `Override accent`, 2) `Opaque`.

**Blur radius** (`BlurDeviation`) is in the active-color expander footer; it is **not** part of the master card. It follows the expander gate / Default behavior (enabled when gate is ON and `!D3D`).

Top-block adaptive layout:

- The controls column in the card shrinks within **120–200 px** (`GlassSettingsSliderMetrics`).
- Once it reaches the minimum (`120`), the controls card moves to a new row below the preview.
- When the window widens, it returns beside the preview at a symmetric threshold.

Changing the Glass type tab uses [`RunSequenceAsync`](GlassSettings-page-pipeline.md#reference-glasstype-pivot-dwmcolorizationdetailpage): Animating (pivot + preview crossfade) → RegistryMutation (`CommitGlassTypeFromPivot`, reload) → Cosmetic → NoticeSync. Programmatic pivot sync during `Reload()` (`SyncGlassTypePivotFromRegistry`) does **not** commit `GlassType`: `_loading` and `_lastGlassTypePivotIndex` are set before `SelectedIndex`.

## “Default” vs gate behavior

- **Gate OFF** — **deletes** active/afterglow `*Override` values (Win7), Vista `GlassOpacity` + override, and **`BlurDeviation`** (if present). The platform and GS synchronize the popup Menu gradient to **`ColorizationColor`** (Primary) while `ColorizationColorOverride` is absent. Then reload OG.
- **Gate ON** — **creates** overrides (`Apply*Defaults`); afterward, update existing overrides only. It does **not** create **`BlurDeviation`** when enabled (only the user slider does that).
- **“Default”** on picker expanders **writes** OG defaults (`Apply*Defaults`, black color + balance); the gate remains ON. See `DwmColorRegistry.Apply*Defaults`. For **`BlurDeviation`**, write default **30** only if the key already exists; do not create an absent key (`ApplyBlurDeviationDefaultIfPresent`).

### Three distinct states (do not conflate)

| State | Registry | Picker / preview | Writes |
|---|---|---|---|
| **Gate OFF** | No `*Override`; `ColorizationColor` is popup gradient | Factual absence in picker (RGB `0`) / OG effective value from Primary | Primary sync (host/GS), not an override |
| **Gate ON** | `*Override` present | From registry / live picker | On user action |
| **Keys absent** (legacy) | No keys | OG factual defaults | None (until Primary sync) |

### Theme / accent changes

**Gate:** [`ShouldApplyDwmCompositionPolicy`](../../GlassShared/src/OpenGlassDwmPolicy.cpp) — OpenGlass pipeline/module **or** registered OG service/task. Otherwise, perform **no** writes/deletes in `HKCU\...\DWM` (including inactive reset).

**Registry writes** (delete override → Primary sync → update existing overrides / afterglow←accent):

- **External theme change** (Windows Settings, etc.) — **GlassCompat host only** ([`EntryRundll.cpp`](../../GlassCompat/src/EntryRundll.cpp): `WM_THEMECHANGED`, `ImmersiveColorSet`, `WM_DWMCOLORIZATIONCOLORCHANGED` → 300 ms debounce → `ApplyDwmPolicyOnVisualStyleChange`, hard Phase1).
- **GS tile** — native policy only if host is **not** Running; otherwise host is the writer.

With the Settings window open, **GlassSettings is a reader**: [`DesktopEnvironmentWatcher`](../../GlassSettings/Services/DesktopEnvironmentWatcher.cs) (`ThemeChanged` / `AccentChanged`) → [`ThemeDwmBaselineSync`](../../GlassSettings/Services/ThemeDwmBaselineSync.cs) (suppress + fingerprint settle + baseline) + [`DwmColorizationDetailPage`](../../GlassSettings/Pages/Dwm/DwmColorizationDetailPage.xaml.cs) picker `Reload()`. Do not show a yellow Save warning for intermediate drift.

Policy phases (strict): **1)** theme branch / visual style → remove `ColorizationColorOverride` (+ Vista inactive); select Menu key from `COLOR_WINDOW` (`IsRegistryDarkModeFromColorWindow`); **2)** Primary sync `ColorizationColor` ← Menu gradient; **3)** update existing overrides / afterglow. Send one `NotifyDwmColorizationChanged` after all phases.

### Vista: gate OFF

| Registry state | Gate | Picker | Thumbnail tint |
|---|:---:|---|---|
| No `ColorizationColorOverride` | OFF | OG factual / Primary | Compositor |
| `ColorizationColorOverride` present | ON | From registry | Live picker |

### Win7: gate OFF vs gate ON (UI and preview)

| Registry state | Gate | Picker / preview |
|---|:---:|---|
| No active `*Override` | OFF | Factual absence: RGB `0`, balance `0` |
| `*Override` present | ON | From registry / live picker |

**Gate state:** `Is*GateOn` means the corresponding override keys exist (`Win7GlassColorPolicy` / `VistaGlassColorPolicy`).

On **AccentChanged** / **ThemeChanged**: perform Primary sync and drop the theme-branch `ColorizationColorOverride`; if present, set Win7 `ColorizationAfterglowOverride` to the system accent.

## Visibility by `GlassType`

`GlassType`: `0x0` = Vista Aero (default), `0x1` = Windows 7 Aero.

| Element | Vista (0) | Win7 (1) |
|---|:---:|:---:|
| Active color title | “… and blur settings” | “… and blur settings” |
| Secondary color | Inactive (gate + picker) | Afterglow (gate + picker) |
| Active picker alpha | `GlassOpacity` | `ColorizationColorBalance` |
| Secondary picker alpha | `GlassOpacityInactive` | `ColorizationAfterglowBalance` |
| Blur radius (footer) | `BlurDeviation` (radius ↔ deviation), enabled when gate ON + `!D3D` | Same |
| Blur balance (footer) | Hidden | After radius; `Dwm_BlurLevelTitle`; enabled when gate ON |

### Two blur settings (do not confuse)

| UI | Registry | Mode | Purpose |
|---|---|---|---|
| **Blur radius** (first in Active color footer) | `BlurDeviation` | Vista + Win7 | Strength of Gaussian background blur |
| **Blur balance** (second in Active color footer) | `ColorizationBlurBalance(Override)` | **Win7 only** | Contribution of the already-blurred backdrop to the Aero shader; **not** the Gaussian radius |

Blur-balance slider tooltip: `Dwm_BlurBalanceDescription`.

## Win7 Aero shader (preview and actual composition)

OpenGlass formula (`AeroColorizationEffect.hlsl`, pre-scale in `GlassRenderer.cpp`):

```
luminance = dot(gaussian, gray)          // before blurBalance
result = blurBalance * gaussian(wallpaper)
result = luminance * afterglow + result
result = color + result
```

- `blurBalance`, `colorBalance`, `afterglowBalance` are 0..100 → /100.
- Gaussian blur always uses full `BlurDeviation`; blur balance only scales the blurred-layer contribution.
- At `blurBalance = 0` and `afterglowBalance = 0`, `IsGlassFullyOpaque` applies: backdrop blur is not drawn; the glass area remains opaque (solid tint over zero blur).

The cascade preview's blur layer ([`Win7AeroPreviewCompositor`](../../GlassSettings/Core/Dwm/Win7AeroPreviewCompositor.cs)) is **opaque** BGRA (`alpha = 255`); at `blurBalance = 0` it is a black rectangle (backdrop contribution = 0), not transparent wallpaper; as balance rises, it is linear `gaussian × balance`. **Glow** uses `BuildAfterglowStage`: **`(1 − luminance(gaussian)) × afterglow`**, premultiplied BGRA (OG literal is `luminance × afterglow`; preview uses perceptual parity: **darker background → brighter glow**, white background → transparent); at `afterglowBalance = 0`, it is transparent. **Tint** is a flat brush over glow (`ColorizationColorBalance` masks glow; there is no spatial map).

## `Blur radius` (donor conversion)

OpenGlassGUI parity (`MainFrame.Core.cpp`):

- `radius -> deviation`: `deviation = clamp((radius * 10 + 2) / 3, 0..100)`
- `deviation -> radius`: `radius = clamp((deviation * 3 + 5) / 10, 0..30)`
- `deviation = 30` is treated as default and deleted from the registry (`DeleteDwmValue*`), not written.

### `UseDirect3DRendering=1` limitation

- The top **Blur radius** control is disabled (`IsEnabled = false`).
- The UI forcibly displays radius `3` (as in the donor).

## Picker RGB / alpha protocol

Two independent channels (OpenGlass `colorToDwordIgnoreAlpha` parity):

- **Color write** — RGB/BGR only through `DwmMirrorRegistry.ToDwordPreserveAlpha`; the picker's alpha does not overwrite the alpha byte in the color DWORD.
- **Picker alpha slider** — separate opacity/balance key (0–100), linear scale `percent = round(alpha × 100 / 255)`.
- **Load** — RGB from color DWORD; picker alpha from balance/opacity (not from the color DWORD alpha byte).

When gate is ON, write RGB only; write balance/opacity when the user changes it. When gate is OFF, Vista writes an SWCA preset (`ColorizationColor` + `GlassOpacity`); Win7 writes SWCA BGR + balance **35**, blur **50**, afterglow **20**.

**Read vs write defaults:** when keys are **absent**, UI and cascade preview read OG factual values (`Win7GlassColorPolicy.ReadFactual*`, `VistaGlassColorPolicy.ReadOgFactual*`) without substituting GlassSettings write defaults (black, blur 50, etc.). Presets are written only for gate OFF and “Default” (`ApplyActiveGateOff*`, `DwmColorRegistry.ApplyActiveColorDefaults`).

## Advanced: base color / base opacity

- **Base color:** Pivot (Transparent / Maximized / Opaque) → `BaseColorTabHost` → expander + picker; mode in header. In Auto / From theme, the expander is visually disabled (`IsExpansionEnabled=false`).
- **Base opacity:** Pivot (Normal / Maximized window) → `BaseOpacityTabHost` → two [`DwmOpacityGroupRow`](../../GlassSettings/Controls/DwmOpacityGroupRow.xaml) controls (`UseOpenGlassModeWithoutGate`).

## “Default” behavior matrix

| Section | Action |
|---|---|
| Active color | Gate OFF: clear overrides (+ Vista `GlassOpacity`) + delete `BlurDeviation` if present; “Default” (gate ON): OG black + balances + `BlurDeviation=30` **only if the key already existed** |
| Secondary (Vista) | Gate ON: armed without a write (like Win7 afterglow); gate OFF: `DeleteDwmValue` inactive + `GlassOpacityInactive`; “Default”: OG defaults |
| Secondary (Win7) | Gate OFF: accent + afterglow balance **20**; “Default”: OG black + afterglow balance |
| Blur radius | Gate OFF → delete; “Default” → write 30 if present; master OFF on the card does **not** affect it |
| Base color (tab) | `DeleteDwmValue` for current `ColorizationBase*` |

## Sliders and pickers (live preview)

Parity with [`DwmThemeDetailPage`](../../GlassSettings/Pages/Dwm/DwmThemeDetailPage.xaml.cs) (Intensity / Parallax) and the pickers on this page:

- Use `SettingsSliderCommit.Attach(..., CommitMode.LiveImmediate)`; on Composition, **Blur radius** and **Blur balance** use `liveDebounceMs: 100` (`SettingsSliderCommit.LivePreviewDebounceMs`).
- Debounced live update: after 100 ms, read `Slider.Value` and `canCommit` on the **UI thread**, then `Task.Run` → `Write*LivePreview` / `WriteBalancePairLivePreview` + `NotifyDwmColorizationNow` (no `MarkDirty`).
- Pickers: `UseLivePreview` + `ColorLivePreview` — gate/value on UI thread, registry write in `Task.Run`; call `RefreshCompositionPreview(LiveSlider)` immediately (tint/glow without blur); call `MarkDirty` at gesture end (`ColorChanged` / `Commit*Gesture`).
- Blur radius: `CommitBlurRadiusGesture` + `LostFocus` performs final flush and `MarkDirty` (including keyboard edits without a pointer gesture); call `CancelExternalPreviewRefresh` before commit or deferred `RefreshCompositionPreviewFromRegistry` will revert the thumbnail.
- Blur balance: `CommitBlurBalanceGesture` + `LostFocus` performs final flush before `MarkDirty` (as for blur radius), or `RefreshCompositionPreviewFromRegistry` will revert the thumbnail to the old registry value.
- See [GlassSettings-slider-commit.md](GlassSettings-slider-commit.md).

## Cascading live preview (top block)

- Control: two [`DwmCompositionCascadePreview`](../../GlassSettings/Controls/DwmCompositionCascadePreview.xaml) instances in the page's `CompositionPreviewHost` + [`UiElementCrossfade`](../../GlassSettings/Controls/UiElementCrossfade.cs) (**500 ms** = `PivotTabContentTransition.TabChangeTotalDuration`, only when switching the GlassType pivot Vista↔Win7; crossfade runs **in parallel** with the pivot content slide/fade during Animating; before crossfade call `RefreshCompositionPreviewStatesFromRegistry`; sliders/gates/reload do not crossfade, only update fills).
- **Vista** (3 layers): `Wallpaper` → `Blur` → `Tint`; tint uses [`VistaGlassPreviewCompositor`](../../GlassSettings/Core/Dwm/VistaGlassPreviewCompositor.cs) (`BuildActiveTintArgb` / `BuildInactiveTintArgb`). Without inactive color: one tint inset from blur by **24 px** on right/bottom (same cascade step as wallpaper→blur; not inset×3).
- **Vista inactive split** (gate ON / registry key exists): shared wallpaper + single blur; two independent tint rectangles (`CornerRadius=6`, `ThemeShadow`); each width = `tintWidth/2 + 20 px`; height = `blurHeight − 48 px` (`Inset × 2`); active above blur; inactive at `Y = +24 px` from blur top, right edge = `blurWidth − 24 px`; labels below: “Active tint” / “Inactive tint”. **Split trigger:** live (`BuildVistaPreviewState`) uses `IsInactiveGateOn()` (armed or key); load/pivot (`RefreshCompositionPreviewStatesFromRegistry`) checks only whether `ColorizationColorInactive` exists. **Inactive gate ON/OFF** uses [`ApplyInactiveSplitLayout`](../../GlassSettings/Controls/DwmCompositionCascadePreview.xaml.cs): split host + tint only (snap, no 150 ms fade); wallpaper/blur pipeline is not rebuilt.
- **Win7** (4 layers): `Wallpaper` → `Blur` → `Glow` → `Tint` (afterglow below tint, as in the Aero shader).
- Blur layer: sharp wallpaper cache (async, `kernelRadius=0`) + synchronous `ApplyBlurLayerSync` on each `ApplyState` tick (except hidden cascade during slider drag — see below). **Wallpaper change** (identity): background sharp→gaussian→blur/glow bitmap pipeline on `Task.Run`; old layers remain visible until ready; one [`ApplyPipelineSnapshot`](../../GlassSettings/Controls/DwmCompositionCascadePreview.xaml.cs) crossfades blur → glow → `DisplayWallpaper` **500 ms** ([`WallpaperPreviewCrossfade.DefaultCrossfadeDurationMs`](../../GlassSettings/Controls/WallpaperPreviewCrossfade.cs) + [`UiElementCrossfade`](../../GlassSettings/Controls/UiElementCrossfade.cs)); first display is instant; blur sliders update only the front brush, without crossfade. See [GlassSettings-wallpaper-preview-crossfade.md](GlassSettings-wallpaper-preview-crossfade.md).
- **Deferred blur (hidden cascade):** while dragging **Blur radius** / **Blur balance**, the visible cascade recomputes blur live; the hidden cascade updates tint/glow/wallpaper only (`skipBlurRecompute`, wallpaper crossfade without blur/glow); full blur is computed on thumb release (`Commit*Gesture` / `LostFocus`, scope `Full`).
- **Win7 compositor** (`Win7AeroPreviewCompositor`):
  - **Blur** — linear `gaussian × (balance / 100)`, opaque BGRA; gaussian comes from the sharp cache keyed by wallpaper + radius; balance 0 → opaque black (backdrop = 0).
  - **Glow** — `(1 − dot(gaussian, gray)) × afterglow` (afterglow RGB already multiplied by balance); luminance from the **full** gaussian before blurBalance; premultiplied BGRA; balance 0 → **transparent**; uses `ImageBrush`, not a flat picker color.
  - **Tint** — flat `SolidColorBrush` = active color RGB × alpha from `ColorizationColorBalance` (over glow; additive in OG, alpha-over in the UI).
- The page passes raw BGR + balance percentages (like `GlassRenderer` pre-scale), not picker ARGB.
- Live synchronization: `GlassType`, active/afterglow BGR + balances, `ColorizationOpaqueBlend`, `GlassOverrideAccent`, `BlurDeviation`, `ColorizationBlurBalance`.
- Layer labels do not inherit opacity/tint from visual content.
- HKLM/HKCU conflict notice is intentional.

### External preview updates

- Subscription follows the shared `DwmThemeDetailPage` pattern: `Hook/Unhook` in `Loaded/Unloaded`, `DesktopEnvironmentWatcher` + debounce timers.
- `WallpaperChanged` → `RefreshWallpaperLayer` on the cascade (wallpaper identity, not just path); blur/glow + wallpaper use one synchronized snapshot and **500 ms** crossfade, without full reload or empty-blur flash.
- `ThemeChanged` schedules a page `Reload()`.
- External DWM changes (snapshot watch → `SettingsSession.DirtyChanged`) refresh preview from registry without manual polling.

## Unsaved-change indicators

- Expanders use scope for the active Glass type tab (`ActiveColorWin7Scope` / `ActiveColorVistaScope` in `DwmColorizationScopeCatalog`), including **`BlurDeviation`**. Top-card keys (`GlassOverrideAccent`, `ColorizationOpaqueBlend`) have separate indicators on their rows (`CompositionCardScope`).
- Composition card: accent / opaque rows track their own keys; master toggle OFF deletes **only** these two keys. It does **not** affect **`BlurDeviation`** (radius is in the expander). **Master ON:** `armed` **or** at least one card key exists in registry (`_compositionMasterArmed` / `IsCompositionCardActive()`); armed without a write behaves like an expander gate ON.
- Dirty tracking for delete-on-default keys: **absent ≡ default DWORD** (e.g. `GlassOverrideAccent=0` in the snapshot and absent after OFF compare equal; OpenGlassGUI parity). After Composition toggles switch OFF, `WriteCompositionBoolToggle` calls `RefreshSessionNoticeProgrammatic()` so a clean scope clears its notice; `ReloadCompositionMaster` does not re-enter the master handler (`_loading`).
- The Glass type tab shows a dot **only** for an unsaved `GlassType` key, on the tab matching the **current** value (Vista = key absent/0, Win7 = `1`). After Apply/Revert, it behaves like the expanders.

## Manual validation checklist

- Top block: thumbnail is outside the card (as in `DwmThemeDetailPage`); controls card (accent / opaque) sits to its right and moves below only after the controls column reaches minimum width.
- Blur radius in expander footer: master OFF does **not** affect it; gate OFF **deletes** it; Default writes 30 **only if the key already existed**; enabled when gate ON + `!D3D`.
- Win7 preview layers: `Wallpaper`, `Blur`, `Glow`, `Tint` (glow below tint); Vista has no `Glow`.
- Layer labels stay readable and do not change opacity with their layer.
- Win7 blur balance 0 + black active color → dark/black glass in thumbnail (shader parity at 0).
- Win7 blur balance 10–50%: blur layer is brighter due to linear preview gamma; tooltip shows the actual percentage.
- Continuous drag of **Blur radius** and **Blur balance** (Win7): blur follows the thumb in the **visible** cascade; hidden cascade catches up on release.
- Vista inactive split: gate ON (armed) → two tints immediately in live preview; after pivot/reload, split only if `ColorizationColorInactive` exists in registry; inactive rect is **24 px** below active; inactive live picker is enabled when gate is ON.
- Win7 glow: dark-weight map afterglow (darker wallpaper → brighter); tint overlays glow according to color balance.
- `Opaque` is no longer placed in the `ActiveColorExpander` header.
- **Blur radius** writes `BlurDeviation` live; with `UseDirect3DRendering=1`, the slider is disabled and displays `3`.
- `Override accent` writes/deletes `GlassOverrideAccent` live.
- Color/opacity/secondary/blur-balance changes update thumbnail layers without reloading the page.
- `ColorizationColor` (without Override) is reflected in the hub override badge and in the Composition customization count.
