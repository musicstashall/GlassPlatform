# GlassSettings — Visual Styles (ThemeManager)

An alternative manager for **Windows system themes** (`.theme` → `.msstyles`). Do not confuse this with **DWM → Theme** (Atlas / Reflection settings in the OpenGlass registry).

See also: [GlassSettings-development.md](GlassSettings-development.md), [GlassSettings-localization.md](GlassSettings-localization.md).

---

## Purpose and code map

| Area | Path / API |
|---|---|
| UI page | `GlassSettings/Pages/VisualStylesPage.xaml` |
| Colors page | `GlassSettings/Pages/ThemesColorsPage.xaml` |
| Desktop Background page | `GlassSettings/Pages/ThemesDesktopBackgroundPage.xaml` — hero + “Personalize background” disclosure |
| Background service | `DesktopBackgroundService.cs` — BackgroundType, fit, Solid/Spotlight apply, picture + history |
| Hero preview | `GlassSettings/Controls/ThemeHeroPreview.xaml` |
| Chrome glyph (96×96) | `GlassSettings/Controls/ThemePreviewChromeGlyph.xaml` |
| Grid tile | `GlassSettings/Controls/VisualStyleTile.xaml` |
| `.theme` catalog | `GlassSettings/Services/VisualStyleCatalog.cs` |
| User Themes | `UserThemeCatalog.cs` — `Custom.theme` + named themes; grid: `GetThemesForGrid()` |
| Theme deletion | `ThemeDeleteService.cs`, `ThemeDeleteDialogService.cs` — stock aero/aerolite under `Resources\Themes` cannot be deleted; custom themes there and `Custom.theme` can. A unique custom `.msstyles` deletes its pack folder; otherwise only the `.theme` file is removed. Active library: show “switch theme first” dialog. |
| Save / OG section | `UserThemeSaveService`, `OpenGlassThemeSection` (`[Glass.OpenGlass]`), `ThemeFileSectionWriter` |
| Personalization | `WindowsPersonalizationService`, `AccentColorNameHelper` |
| AppMode / accent preview | `ThemeAppModeHelper.cs`, `ThemeAccentColorHelper.cs`, `ThemePreviewChromeModeResolver.cs`, `ThemeDisplayNameResolver.cs` |
| Chrome palette | `ThemePreviewChromePalette.cs` |
| Wallpaper / watchers | `CurrentWallpaperResolver.cs`, `DesktopEnvironmentWatcher.cs`, `RegistryValueChangeWatcher.cs` |
| GlassSettings window theme | `WindowThemeBootstrap.cs` — `AppsUseLightTheme` only (does not use `AppMode` from `.theme`) |
| BWM registry | `GlassSettingsRegistry.cs` → `EnableSystemFont` |
| Theme application | `VisualStyleThemeManager.cs`, `ThemeManager2.cs`, `ThemeApplyFallback.cs` |
| Native ordinal #65 + DWM | `GlassSettings_ApplyVisualStyleAndDwmPolicy` → `ThemeHelper::SetSystemVisualStyle` + `OpenGlassDwmPolicy` |
| SecureUxTheme | `SecureUxThemeMsiService.cs`, `SecureUxThemeService.cs` — per-machine MSI under `%ProgramData%\Packages\GlassPlatform\Current`; IFEO/COM via package CA; Native only queries and prepares stock style before removal |

Navigation: **Visual Styles** item (`NavThemes`, tag `themes`). The title appears only in the breadcrumb. Drill-down pages: **Colors** (`Breadcrumb_ThemesColors`), **Desktop Background** (`Breadcrumb_ThemesDesktopBackground`).

Hero quick actions (2×2): **Background** (live label from `BackgroundType`) · **Accent color** · **Digital signature** (SecureUxTheme4 toggle) · **Text and Fonts**. The **Current theme** disclosure header shows the theme name and **Apply theme fonts** checkbox (`EnableSystemFont`).

### Background label and Desktop Background page

Mode source: `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Wallpapers\BackgroundType`.
The hub **Background** button label is `Themes_BackgroundSlideshowFormat` for an active slideshow (`BackgroundType=2` + live); **otherwise it always uses** `Themes_BackgroundSpotlight` (“Windows Spotlight”).

The **Desktop Background** page contains `ThemeHeroPreview` and a `SettingsSystemGateExpander` with a mode ComboBox (Picture / Solid color / Slideshow / Windows Spotlight). On entry, `RefreshAll`, and `WallpaperChanged`, the UI performs a read-only sync from registry/COM (no heal/remember/apply). `TryGetSlideshowAlbum` is read-only for UI and does not call `Remember*`. Writes occur only after user action. After `.theme` apply, `TryNormalizeDegenerateSlideshowToPicture` converts ThemeA–D or another album to Picture **only when it contains ≤1 image**; multi-image ThemeC “Sunrise” is preserved.

**Picture:** recent tiles 100×100 (spacing 3, rounded via ImageBrush); clicking a non-first tile moves it to the front immediately (`RepositionThemeTransition`) and applies via `TryApplyPicture` on STA in parallel (no ProgressRing); hero refreshes after apply / cache. Overview uses the hosted WinUI picker (`ExecutableFilePickerDialogService.PickImageAsync`, jpg/png/… filters); fit uses `WallpaperStyle` / `TileWallpaper`, live through watcher.

**Slideshow:** source ComboBox (“Windows backgrounds” / Web\Wallpaper subfolders) + Browse button → hosted Folder Picker (`ExecutableFilePickerDialogService.PickFolderAsync`, starts at current album or `%SystemRoot%\Web\Wallpaper`); album row → hosted checkbox-tile dialog (`SlideshowAlbumPickerDialogService`, inclusion from `GetSlideshow` FILESYS, not `ItemNPath`); interval, shuffle, battery, and fit settings.

**Solid color / Spotlight:** body hidden and disclosure collapsed (`AllowBodyExpand=False`), ComboBox remains active. Solid apply uses no palette (`GetBackgroundColor` / `Colors\Background` → `SetBackgroundColor` + `BackgroundType=1`); Spotlight uses `EnabledState=1` + `BackgroundType=3` + asset when available.

The “Slideshow (n images)” label counts images from `IDesktopWallpaper.GetSlideshow`, otherwise `ItemNPath` / `ImagesRootPath` — **not** `BackgroundHistoryPath` (which stores only up to five recent items). “Windows backgrounds” identity uses `ImagesRootPIDL` / search folder; `GlassLastSlideshowKind=WindowsDesktopBackgrounds`.

---

## Data sources

`UserThemeCatalog.GetThemesForGrid()` returns:

1. Named `*.theme` files from `%LOCALAPPDATA%\Microsoft\Windows\Themes\` (**excluding** `Custom.theme`), sorted by `LastWriteTime` descending.
2. Top-level system themes from `%SystemRoot%\Resources\Themes\`.

`Custom.theme` is not in the grid; it is accessed through “Use personalized theme.”

For each file:

- `[VisualStyles] Path=` → `.msstyles`;
- `[VisualStyles] ColorStyle=` / `Size=` (defaults `NormalColor` / `NormalSize`);
- `[Theme] DisplayName=` → display name (`ThemeIndirectStringResolver` for `@…dll,-id`);
- UTF-16 LE (`ThemeFileLineReader`);
- `[VisualStyles] AppMode` / `SystemMode` → `IsDarkMode` for tile preview (**not** GlassSettings chrome);
- `[Control Panel\Desktop] Wallpaper=` and `[Slideshow]` → preview;
- Accent from `[Control Panel\Desktop] ColorizationColor`;
- Optional `[Glass.OpenGlass]` — DWM settings for OpenGlass.

Active theme: `GetCurrentThemeName` (uxtheme), falling back to `HKCU\...\Themes\CurrentTheme`.

---

## Applying a theme (tile click / Custom.theme)

1. **`IThemeManager2.AddAndSelectTheme`** — pack: wallpaper, sounds, icons, cursors, accent; `ThemePackFlagSilent`; `IgnoreScreensaver`.
2. If **Apply theme fonts** is checked (`EnableSystemFont=1`), call **`SetSystemVisualStyle`** (uxtheme ordinal **#65**, **flag = 65**).
3. **DWM policy** (`OpenGlassDwmPolicy::ApplyDwmPolicyOnVisualStyleChange`) — only when `ShouldApplyDwmCompositionPolicy` is true and the GlassCompat host is **not** Running.
4. If OG is exposed and the `.theme` contains `[Glass.OpenGlass]`, write DWM keys + `NotifyDwmColorizationNow`.

**Fallback** (if COM is unavailable): `#65` + `SPI_SETDESKWALLPAPER` + narrow sound/icon writes.

Orchestrator: `VisualStyleThemeManager.ApplyThemeAsync` (STA). On success, if the host is alive: wait `HostPolicySettleDelayMs` → `ThemeDwmBaselineSync.SettleAndReloadBaselineAsync` (DWM defaults + snapshot) → unlock grid → success mirror → wallpaper normalization (`TryNormalizeDegenerateSlideshowToPicture`). Notice uses the **Action** slot (`SettingsNoticeCoordinator`).

---

## Saving a theme (Save button)

Shown **instead of** “Use personalized theme” when:
1. OG is exposed and live DWM settings (GlassType / Override / GlassOpacity) **differ** from the `v2|…` fingerprint after applying a theme (`LastAppliedThemeDwmFingerprint`); or
2. `Custom.theme` is active (as after changing accent/personalization in Windows Settings), even without OG dirty state.

`ColorizationAfterglowOverride` is checked only for presence (the theme changes its value with the accent). On first open / format migration, the baseline is seeded from live state; with no DWM edits, the Custom button stays hidden. During apply, `ThemeChanged` does not update Save (to avoid a false show). After Save, the baseline updates; `CurrentTheme` is usually a named `.theme`, so condition 2 clears.

Flow:

1. `IThemeManager2.UpdateCustomTheme`;
2. append `[Glass.OpenGlass]` to `Custom.theme`;
3. `CloneAndSetCurrentTheme` (name from dialog) → named `.theme`;
4. append the section if it is missing from the copy;
5. refresh the grid.

Without OG, the Save button is not shown based on DWM differences.

---

## Colors page

`ThemesColorsPage` applies changes live (no page-pipeline Save):

| Disclosure | Type | Behavior |
|---|---|---|
| Choose mode | `SettingsSystemGateExpander` + `AllowBodyExpand` | Always visually available; expands only for Custom; body is `SettingsParameterPanel` |
| Transparency effects | `SettingsFlatGateRow` | No expansion; gate `EnableTransparency` |
| Accent color | Picker disclosure | `SettingsColorPickerPanel` + Default from source `.theme`; `FooterContent`: up to 10 `ColorHistory0..9` tiles + two ColorPrevalence toggles; body expanded in both Auto and Manual (picker enabled only in Manual) |

**Accent:** `UseLivePreview=True` — during drag, update only picker UI (no `ColorLivePreview` / system change); commit on release / Default through `WindowsPersonalizationService.ApplyAccentColorAsync` (STA: registry + ImmersiveColorSet + UpdateCustomTheme). During apply, picker/Default/ComboBox are disabled; prevalence toggles remain available.

**Recent colors:** `HKCU\...\Themes\History\Colors\ColorHistory0..4` (**COLORREF**) — up to five ~48×48 tiles (like Windows Settings). Select / picker / Default baseline uses `AccentPalette[3]` (`ReadUserAccentColor`), not `DWM\AccentColor` or `ColorizationColor` from `.theme` (often a different chrome shade); clicking calls `ApplyAccentColorAsync`. After theme apply, Default baseline updates from live user accent; `PushRecentAccentColor` shifts history.

**ColorPrevalence (like Windows Settings):**

| Toggle | Key |
|---|---|
| Start and taskbar | `HKCU\...\Themes\Personalize\ColorPrevalence` |
| Title bars and window borders | `HKCU\...\Windows\DWM\ColorPrevalence` |

Start/taskbar is disabled (`IsEnabled=false`) when `SystemUsesLightTheme=1`. Applying an accent does **not** write `DWM\ColorPrevalence`.

**External sync (`DesktopEnvironmentWatcher` → `ReloadFromSystem`):**
- Personalize RegNotify: `AppsUseLightTheme` + `SystemUsesLightTheme` + `EnableTransparency` + `ColorPrevalence` → ThemeChanged fingerprint;
- Desktop RegNotify: `AutoColorization` + DWM AccentColor/Colorization*/ColorPrevalence → AccentChanged.

**Default accent:** `ColorizationColor` from the original `.theme` (`LastAppliedThemeFilePath` after applying from Visual Styles, or `CurrentTheme` if it is not `Custom.theme`). Do not fall back to current registry accent; if no source theme exists, disable the button.

The Visual Styles “Accent color” card subtitle is the nearest accent name (`AccentColorNameHelper`), capitalized.

Formats (single RGB): stock `.theme` and DWM `ColorizationColor` / `Afterglow` use **0xAARRGGBB**; DWM/Explorer `AccentColor*` use **COLORREF 0xAABBGGRR**. `UpdateCustomTheme` writes them back in these formats.

---

## Hero preview

- Wallpaper: `CurrentWallpaperResolver`; refreshed through Desktop RegNotify + `DesktopEnvironmentWatcher`.
- **Wallpaper crossfade:** [GlassSettings-wallpaper-preview-crossfade.md](GlassSettings-wallpaper-preview-crossfade.md).
- Scale / chrome overlay are unchanged.

---

## Light/Dark synchronization for the GlassSettings window

`WindowThemeBootstrap.ResolveElementTheme()` reads **only** `HKCU\...\Themes\Personalize\AppsUseLightTheme` (parity with regular apps when `AppTheme = System`).

`MainWindow` + `DesktopEnvironmentWatcher`: `ThemeChanged` / `AccentChanged` → `SyncWindowThemeFromDesktop` when `ShouldFollowDesktopTheme()`.

**Ordering with the GlassCompat host (race prevention):** the host writes DWM policy on `WM_THEMECHANGED`; GS is the reader and uses `ThemeDwmBaselineSync`.

---

## Visual Styles UI

1. **Hero** + quick actions: system fonts, **Color**, text smoothing, “Theme fonts” toggle; **Save** *or* “Use personalized theme” (`Custom.theme`).
2. **Current theme** disclosure + grid (named user themes → system themes). Right-click → Delete: only stock aero/aerolite (`IsDefaultVisualStylePath` + file under `Resources\Themes`) is disabled. Custom `.theme` files in that directory and `Custom.theme` can be deleted. If no other `.theme` references the `.msstyles` and it is not aero/Program Files, delete the `.theme` and library folder (resources); otherwise delete only `.theme`. For the active theme's full library / same `.msstyles`, show hosted “switch theme first” confirmation and do not delete. `ThemeDeleteService.TryCreatePlan` / `Execute`.
3. Footer: “Browse themes” → MenuFlyout (`7themes.su`, `vsthemes.org`).
4. **Digital signature** — toggle installs/removes the per-machine MSI under `%ProgramData%\Packages\GlassPlatform\Current` (System32/SysWOW64 files; IFEO/COM through package custom action). Before disabling on a custom theme, apply the stock style, then run `msiexec /x`. Official MSI v4 and ThemeTool (`SecureUxTheme.dll`) are blockers. Link: “SecureUxTheme online” (`https://github.com/namazso/SecureUxTheme`).

---

## GlassSettings registry

`HKCU\Software\StanislavKa\GlassPlatform\GlassSettings`:

| Value | Type | Purpose |
|---|---|---|
| `EnableSystemFont` | DWORD 0/1 | “Theme fonts” toggle; when applying, sets flag **65** for `#65` |

API: `GlassSettingsRegistry.ReadEnableSystemFont` / `WriteEnableSystemFont`.

---

## `[Glass.OpenGlass]` section

Keys (DWORD hex), depending on Vista/Win7 mode: `GlassType`, `ColorizationColor`, `ColorizationColorInactive` / `GlassOpacity` / `GlassOpacityInactive`, `ColorizationAfterglow` + balances, `ColorizationBlurBalance`.

---

## Limitation

Importing arbitrary `.theme` / `.deskthemepack` files is not implemented.

---

## Localization strings

Prefixes: `Themes_*`, `Themes_Colors_*`, `Themes_ColorName_*`, `Breadcrumb_ThemesColors`.
