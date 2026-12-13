# GlassSettings — Wallpaper Crossfade in Previews

Shared mechanism for smoothly changing wallpapers (and related bitmap layers) across all GlassSettings hero previews and cards.

See also: [GlassSettings-stylization-layered-preview.md](GlassSettings-stylization-layered-preview.md), [DwmColorizationPage.md](DwmColorizationPage.md), [GlassSettings-visual-styles.md](GlassSettings-visual-styles.md).

---

## Centralized implementation

### Duration

| Constant | Value | Location |
|---|---:|---|
| `WallpaperPreviewCrossfade.DefaultCrossfadeDurationMs` | **500 ms** | [`WallpaperPreviewCrossfade.cs`](../../GlassSettings/Controls/WallpaperPreviewCrossfade.cs) |

The constructor default `WallpaperPreviewCrossfade(..., fadeDurationMs = DefaultCrossfadeDurationMs)` gives all new calls without an explicit duration **500 ms**.

[`UiElementCrossfade`](../../GlassSettings/Controls/UiElementCrossfade.cs) uses the same explicit duration for blur/glow (composition/stylization pass `DefaultCrossfadeDurationMs`).

**Exception (not a wallpaper change):** Vista↔Win7 crossfade on the Composition page between **two** `DwmCompositionCascadePreview` instances uses [`UiElementCrossfade`](../../GlassSettings/Controls/UiElementCrossfade.cs) with **`PivotTabContentTransition.TabChangeTotalDuration` (500 ms)**; this changes the Glass type mode, not the wallpaper.

### Double buffering and easing

| Component | Role |
|---|---|
| [`WallpaperPreviewCrossfade`](../../GlassSettings/Controls/WallpaperPreviewCrossfade.cs) | Two `Image` elements (A/B) + fallback; `CubicEase` InOut; first frame is **not** animated |
| [`UiElementCrossfade`](../../GlassSettings/Controls/UiElementCrossfade.cs) | Two `UIElement`s (blur/glow rectangles); same duration; respects `UISettings.AnimationsEnabled` |

Animation rule: `_hasWallpaperImage` / an existing `ImageSource` on the blur brush means the **first display** is instant; subsequent identity changes crossfade.

### Shared decode and pipeline

| Service | Purpose |
|---|---|
| [`DesktopWallpaperImageCache`](../../GlassSettings/Services/DesktopWallpaperImageCache.cs) | Shared **340×192** decode for simple previews (hero tile, visual styles) |
| [`CompositionWallpaperPipelineBuilder`](../../GlassSettings/Services/CompositionWallpaperPipelineBuilder.cs) | Sharp → Gaussian → blur/glow BGRA + `DisplayWallpaper`, **340×192** |
| [`CompositionWallpaperLayersCache`](../../GlassSettings/Services/CompositionWallpaperLayersCache.cs) | Background Vista+Win7 prewarm (316×168 blur) on cold start |
| [`CompositionPreviewRegistryStates`](../../GlassSettings/Services/CompositionPreviewRegistryStates.cs) | `PreviewState` from HKCU without the UI gate |

**Wallpaper identity:** `CurrentWallpaperResolver.TryGetWallpaperImageColorIdentity()` (not just the path) triggers refresh on `ImageColor` / transcoded wallpaper changes.

### Synchronized snapshot (composition / stylization glass)

On pages with blur/glow, **do not** refresh the wallpaper from `DesktopWallpaperImageCache` separately from blur — that desynchronizes the animation.

Pattern (as in [`ApplyPipelineSnapshot`](../../GlassSettings/Controls/DwmCompositionCascadePreview.xaml.cs) on Composition):

1. Wallpaper identity changes → **do not** immediately crossfade from the cache decode.
2. Run `RefreshWallpaperPipelineAsync` / `CompositionWallpaperPipelineBuilder.Build` (or use a cache hit).
3. Apply together: crossfade blur → glow (Win7) → crossfade `payload.DisplayWallpaper`.

Stylization uses [`ApplyCombinedPipelineSnapshot`](../../GlassSettings/Controls/StylizationLayeredPreview.xaml.cs) in [`StylizationLayeredPreview`](../../GlassSettings/Controls/StylizationLayeredPreview.xaml.cs).

---

## Consumers by page

| Page | Control | What animates | Notes |
|---|---|---|---|
| **Reflections dialog** | `ReflectionDesktopPreview` | Wallpaper + glass in the rectangles of actual monitors | Flat wallpaper → glass → reflection; shared watcher/cache/composition pipeline; reflection overlay retained |
| **Overview** (home) | [`DesktopWallpaperPreviewTile`](../../GlassSettings/Controls/DesktopWallpaperPreviewTile.xaml) | Wallpaper only, 148×86 | `WallpaperPreviewCrossfade`; source: `DesktopWallpaperImageCache` |
| **Visual Styles** | [`ThemeHeroPreview`](../../GlassSettings/Controls/ThemeHeroPreview.xaml) | Wallpaper only, 340×192 | `RefreshPreview` / `ForceRefreshPreview`; chrome overlay is not part of the crossfade |
| **Composition** | Two [`DwmCompositionCascadePreview`](../../GlassSettings/Controls/DwmCompositionCascadePreview.xaml) controls | Wallpaper + blur + glow (Win7) | Synchronized snapshot; inactive Vista split has separate tint logic, wallpaper is shared |
| **Stylization** | [`StylizationLayeredPreview`](../../GlassSettings/Controls/StylizationLayeredPreview.xaml) | Layer 1 wallpaper + layer 2 glass (blur+glow+tint) | Five-layer cascade; reflection/material/atlas do not crossfade with wallpaper |
| **Text and Fonts** | [`TextGlassPreviewHost`](../../GlassSettings/Controls/TextGlassPreviewHost.xaml) → `DwmCompositionCascadePreview` (`PreviewKind=WallpaperBlurBase`) | Wallpaper + glass card (blur+glow+tint+ink) | Ink overlay is **not** redrawn when wallpaper changes; see below |

### Triggers

| Event | Typical handler |
|---|---|
| `DesktopEnvironmentWatcher.WallpaperChanged` | ~120 ms debounce → refresh page preview |
| Cold start | `DesktopWallpaperImageCache.BeginLoad`; `CompositionWallpaperLayersCache.BeginPrewarm` (if OG UI is exposed) |
| Blur cache invalidation | Wallpaper change → invalidate + prewarm again |

---

## Text and Fonts specifics

[`TextGlassPreviewHost`](../../GlassSettings/Controls/TextGlassPreviewHost.xaml.cs) wraps `DwmCompositionCascadePreview` with `PreviewKind = WallpaperBlurBase` — a **wallpaper → glass card** cascade (blur+glow+tint+ink inside the card, inset as on Composition). `GlassType` selects the Vista/Win7 state (as for the Glass layer on Stylization).

**Ink overlay** (`TextOverlayA/B` inside the glass card, above tint): `TextPreviewNative.PaintToBuffer` → `SetTextOverlay`. The bitmap is **independent** of wallpaper (straight-alpha BGRA).

When wallpaper changes:

- only [`RefreshBackdropAsync`](../../GlassSettings/Controls/TextGlassPreviewHost.xaml.cs) → `Cascade.RefreshWallpaperBlurFromRegistryAsync()` is called;
- `RepaintTextLayerAsync` is **not** called (avoids an unnecessary A↔B flash swap);
- [`ApplyPreviewKindChrome`](../../GlassSettings/Controls/DwmCompositionCascadePreview.xaml.cs) does **not** hide `TextOverlay*` during refresh (that previously caused a one-time flicker before the crossfade).

Text is redrawn only when the theme/accent or ink settings change (`ApplyGlowState` / `RepaintTextLayerAsync`).

---

## Stylization specifics

See [GlassSettings-stylization-layered-preview.md](GlassSettings-stylization-layered-preview.md).

In brief:

- **Glass layer** — not a static acrylic brush: blur + glow (Win7) + tint from [`CompositionPreviewRegistryStates`](../../GlassSettings/Services/CompositionPreviewRegistryStates.cs) + `GlassType`; Vista uses the active glass color.
- **Reflection layer** — 1:1 crop from the upper-left (`ImageBrush`, `Stretch=None`); default PNG 102 is the first collection tile (same as material).
- **Collections** — Gate OFF removes custom value + intensity; layout uses `maxColumns` to align with material.

---

## Composition specifics

Full details: [DwmColorizationPage.md](DwmColorizationPage.md) (“Cascading live preview” section).

- Live drag of blur radius/balance: visible cascade recomputes blur synchronously; hidden cascade uses `skipBlurRecompute` until the gesture commits.
- Win7 glow: `(1 − luminance) × afterglow`, premultiplied BGRA.

---

## Wallpaper-change regression checklist

1. First display of a page — no fade (instant).
2. Second and later changes — **500 ms**; wallpaper and blur start **together** (composition, stylization, text).
3. **Text and Fonts** — text remains visible throughout the background crossfade.
4. **Visual Styles** / home card — wallpaper-only crossfade, with no extra repaint.
5. Cold start + navigate to **Composition** — 316×168 cache hit without an empty blur flash.

---

## File index

| File | Role |
|---|---|
| `Controls/WallpaperPreviewCrossfade.cs` | Crossfade between two `Image` elements; 500 ms constant |
| `Controls/UiElementCrossfade.cs` | Crossfade blur/glow rectangles |
| `Controls/DwmCompositionCascadePreview.*` | Composition cascade + WallpaperBlurBase (wallpaper → glass+ink) |
| `Controls/StylizationLayeredPreview.*` | Stylization cascade + combined snapshot |
| `Controls/TextGlassPreviewHost.*` | Text-page wrapper |
| `Controls/ThemeHeroPreview.*` | Visual Styles hero |
| `Controls/DesktopWallpaperPreviewTile.*` | Home wallpaper card |
| `Services/CompositionWallpaperPipelineBuilder.cs` | Blur pipeline |
| `Services/CompositionWallpaperLayersCache.cs` | Prewarm / cache hit |
| `Services/DesktopWallpaperImageCache.cs` | Shared wallpaper decode |
| `Services/CurrentWallpaperResolver.cs` | Path + identity |
| `Services/DesktopEnvironmentWatcher.cs` | Wallpaper / theme events |
