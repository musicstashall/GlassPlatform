# GlassSettings — Layered “Stylization” Preview

The main preview in the upper-left of the **Stylization** page (`DwmThemeDetailPage`, breadcrumb `Dwm_HubTheme` — **not** “Visual Styles” / `VisualStylesPage`). It shows the current theme configuration as a stack of five cascading layers with a 3D shadow, title, and filename tooltip on each layer.

**Wallpaper and glass crossfade:** [GlassSettings-wallpaper-preview-crossfade.md](GlassSettings-wallpaper-preview-crossfade.md).

## Layers (bottom to top)

| # | Layer | Custom source | Default source |
|---|---|---|---|
| 1 | Wallpaper | — | Current desktop wallpaper (`CurrentWallpaperResolver` + shared `DisplayWallpaper` pipeline) |
| 2 | Glass | — | **Blur + glow (Win7) + tint** from the shared “Composition” pipeline (see below) |
| 3 | Reflection | `CustomThemeReflection` registry value | PNG resource **102** (`"PNG"`) from `OpenGlass.dll` — the collection's **first tile** |
| 4 | Material | `CustomThemeMaterial` registry value | RCDATA resource **2000** (`"#10"`) from the system `Windows.UI.Xaml.Controls.dll` |
| 5 | Window | `CustomThemeAtlas` registry value (+ legacy `AtlasThemeImage`) | Atlas for the **current visual style** through the theme API |

Each layer is **30 px** smaller than the previous one at the bottom and right (`Inset`), sharing the same upper-left corner. Layers 1–4 are raised using Z `Translation` and cast a `ThemeShadow` onto the layers below.

### Window (Atlas) layer

Because the native atlas generator now composes a complete closed window rectangle (`TOPFRAME` + `FRAMELEFT` + `FRAMERIGHT` + `FRAMEBOTTOM` + caption buttons) together with the atlas's own `SHADOW_*` drop shadows, `WindowLayer` has **no XAML card border and no synthetic `ThemeShadow`** (both `WindowShadowBounds` and `WindowLayer` keep `Translation="0,0,38"` only to stay above `MaterialLayer` in Z-space, and `WindowFallback` shows a placeholder card only until the image loads or on failure).

`WindowLayer` uses a **uniform compact inset origin `(7, 7)`** (`AtlasWindowOffsetX = 7`, `AtlasWindowOffsetY = 7`) and is sized to **`213×65`** **without shadows** so its right and bottom edges stay on the exact `30 px` cascade step (`[7, 7, 220, 72]`, giving a roomier miniature window while keeping clear space above the Material label pill). `ThemeImageCatalog.TryGenerateLayeredAtlasPreview` invokes `GlassSettings_GenerateAtlasPreviewWindow` / `GlassSettings_GenerateCurrentThemeAtlasPreviewWindow`, which render the window rectangle at exact `213×65` and expand the output PNG outward by the actual 1:1 visible shadow margins (`ShadowLeft`, `ShadowTop`, `ShadowRight`, `ShadowBottom`). `WindowImage` sits inside `WindowImageHost` (`Canvas`) inside `WindowShadowBounds`/`WindowShadowClip` (`340×192`, `CornerRadius="6"`, `IsHitTestVisible="False"`) at `Canvas.Left = AtlasWindowOffsetX - ShadowLeft`, `Canvas.Top = AtlasWindowOffsetY - ShadowTop`: right and bottom shadows render completely unclipped inside `[0, 0, 250, 102]`, while any outer tail of the left/top shadows beyond `(0, 0)` clips cleanly to the rounded preview card perimeter without protruding outside the card or intercepting tooltips on lower layers.

### Glass layer

Does not use `PreviewGlassAcrylicBrush`. It is built like the “Composition” hero preview:

- **Vista** (`GlassType` ≠ 1): Gaussian blur + flat tint from the active glass (`ColorizationColor` + `GlassOpacity` via `CompositionPreviewRegistryStates`).
- **Windows 7 Aero:** blur (`ColorizationBlurBalance`) + glow (afterglow) + tint (`ColorizationColorBalance`).

Pipeline: [`CompositionWallpaperPipelineBuilder`](../../GlassSettings/Services/CompositionWallpaperPipelineBuilder.cs), size **316×168**; cache hit through [`CompositionWallpaperLayersCache`](../../GlassSettings/Services/CompositionWallpaperLayersCache.cs).

**Wallpaper change:** [`ApplyCombinedPipelineSnapshot`](../../GlassSettings/Controls/StylizationLayeredPreview.xaml.cs) crossfades blur, glow, and `DisplayWallpaper` **synchronously** (500 ms). A separate wallpaper decode from cache **before** the pipeline is not used.

### Reflection layer

The texture is **not scaled**: `ImageBrush` + `Stretch=None`, `AlignmentX/Y=Left/Top`, clipped to the cascade layer bounds (upper-left origin, 1:1). Opacity is controlled by `ColorizationGlassReflectionIntensity` (gate).

## Reflection and material collections

| Aspect | Reflection | Material |
|---|---|---|
| Default tile | PNG **102** from OG, first in list | RCDATA **2000**, first in list |
| Selecting default | Removes `CustomThemeReflection` from registry; checks the default item | Same for `CustomThemeMaterial` |
| Gate OFF | Removes custom value + `ColorizationGlassReflectionIntensity`; hides layer in preview | Removes custom value + `MaterialOpacity` |
| Grid layout | Width based on `maxColumns` (up to 5), aligned with material | Same |

## Code locations

| Layer | File | Role |
|---|---|---|
| Control | `GlassSettings/Controls/StylizationLayeredPreview.{xaml,xaml.cs}` | Five-layer cascade, glass pipeline, synchronized wallpaper crossfade |
| Page | `GlassSettings/Pages/Dwm/DwmThemeDetailPage.{xaml,xaml.cs}` | Collections, gate, `LayeredPreview.RefreshLayers()` |
| C# orchestration | `GlassSettings/Services/ThemeImageCatalog.cs` | Resources, atlas preview |
| Native exports | `GlassSettings/Native/AtlasPreviewGenerator.cpp` | Extract resource, theme API atlas |
| Strings | `Strings/{ru-RU,en-US}/Resources.resw` | `Stylization_Layer_*`, `Dwm_DefaultReflectionTile` |

## Defaults from live resources

- **Reflection and material** — extracted from the corresponding DLL resources through `GlassSettings_ExtractResourceImage`.
- **Window for current style** — `GlassSettings_GenerateCurrentThemeAtlasPreviewWindow` through the theme API + `CompositePreview` (`shadowsOutsideTarget = true`).

## Behavior and refresh

- `RefreshLayers()` — called from `DwmThemeDetailPage.Reload()`; wallpaper + glass use the pipeline when identity changes.
- `RefreshWallpaperLayer()` — `DesktopEnvironmentWatcher.WallpaperChanged` (page-level debounce).
- `RefreshLayerEffects()` — opacity only for reflection/material (gate sliders).
- Window layer — async atlas with `_refreshGeneration`.

## Relationship to “Composition”

The cascade architecture (`Inset`, `ThemeShadow`, labels) is shared with [`DwmCompositionCascadePreview`](../../GlassSettings/Controls/DwmCompositionCascadePreview.xaml). On **Stylization**, the glass layer is a **composite** of blur/glow/tint in one cascade slot (inset 30), not separate cards as on **Composition** (inset 24).

**“Text and Fonts”:** uses the same pipeline and Vista/Win7 selection by `GlassType`; cascade is wallpaper → one glass card (blur+glow+tint+ink inside), without separate blur/glow/tint cards (`PreviewKind=WallpaperBlurBase` in [`DwmCompositionCascadePreview`](../../GlassSettings/Controls/DwmCompositionCascadePreview.xaml)).

See also: [Atlas thumbnail construction](GlassSettings-atlas-preview.md).
