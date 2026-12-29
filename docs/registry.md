# Glass Platform registry

Platform settings are stored under **`HKCU\Software\StanislavKa\GlassPlatform`**.
The same path under HKLM is used only as a fallback read for `InstallPath` and
text-glow binaries. The old `Software\StanislavKa\BlackWindowManager` key is no
longer read or written; its values are not migrated automatically.

Missing values use defaults. In this case, GlassSettings usually deletes a
parameter rather than writing its factory value. Colors below are `DWORD` values
in **AARRGGBB** format.

See the [README](../README.md) for a brief product description.

## DWM settings (OpenGlass)

DWM settings are not listed here. OpenGlass has more of them than the Glass pages;
refer to the upstream [Configuration and registry reference](https://github.com/ALTaleX531/OpenGlass/wiki/Configuration-and-registry-reference)
for each value's description.

GlassSettings writes some of these values under
`HKCU\Software\Microsoft\Windows\DWM` from the Color, Glass, and Theme pages.
For the complete set, types, and meaning, use the upstream reference above, not the
tables in this document.

## Popup: shared settings and subsections

There are two modes. Separate mode is enabled when appearance settings exist in at
least one of `Menu`, `DropDown`, or `ToolTip`.

**Shared settings.** Effect, gradient, border, corners, and animation are stored at
the root of `HKCU\Software\StanislavKa\GlassPlatform`. Animation is under
`Animation`. One set applies to menus, dropdowns, and tooltips. The `Menu`,
`DropDown`, and `ToolTip` subkeys are not populated in this mode.

**Separate settings.** The same groups are stored under `Menu`, `DropDown`, and
`ToolTip`. Animation is under `{section}\Animation`.

A group in a subsection overrides the group with the same name at the root. If a
group is absent in the subsection but present at the root, the root value is used.
The UI labels this “Using shared setting”.

| Group | A section-specific set exists if it contains at least one of |
|---|---|
| Effect | `EffectType` |
| Gradient | `DarkMode_GradientColor`, `LightMode_GradientColor` |
| Border | `DarkMode_BorderColor`, `LightMode_BorderColor`, `NoBorderColor` |
| Corners | `CornerType`, `EnableDropShadow` |
| Animation | Any parameter under `{section}\Animation` |

Menu item states, menu icon shadow/background, and tooltip color/margins exist only
in separate mode: `Menu`, `Menu\Hot`, `Menu\DisabledHot`, `Menu\Focusing`,
`Menu\Separator`, and `ToolTip`.

## Root: one set and window state

`SeparateActiveInactive` under `Root`: `0` ignores window state; `1` uses it. If
missing, state-specific mode is used when appearance settings already exist under
`Root\Active` or `Root\Inactive`.

**State-independent.** Effect, gradient, border, and `GlassDrawThemeConstantAlpha`
are stored under `Root` and apply to both active and inactive windows.

**State-specific.** Effect, gradient, and border are stored under `Root\Active` and
`Root\Inactive`. If a state has no value, its corresponding parameter from `Root`
is used. In this mode, `GlassDrawThemeConstantAlpha` is written under
`Root\Active` and `Root\Inactive`.

`NoBackdrop` and `CornerType` are always stored under `Root`. Corners are not
written to `Root\Active` or `Root\Inactive`.

The same effect, gradient, border, corner, and animation settings from the tables
below are also used by the taskbar: `Tray`, `Tray\Xaml`, and
`Tray\Xaml\Popup`, `Preview`, `Menu`, and `Tooltip`. XAML neighboring windows do
not have their own color; they use `Tray\Xaml`. Section animation is under
`{section}\Animation`.

## Appearance

| Parameter | Description |
|---|---|
| `EffectType` | Background type. `0` off, `1` transparent (SWCA), `2` solid, `3` blur, `4` classic Acrylic, `5` modern Acrylic, `6` Acrylic (DWM), `7` Mica, `8` Mica Alt. Windows 10 UI offers `0`–`4`; Root default is `4`. Windows 11 UI offers `0`–`8`; Root default is `6`. Popup default is `4` on Windows 10 and `5` on Windows 11. Explicitly stored `5`–`8` values on the Windows 10 SWCA path render as legacy Acrylic, not system DWM materials. A missing key does not mean “off”. On Windows 11, option `3` “Blur (SWCA)” is visible but disabled in the UI; an already stored value is still applied by the engine as before. |
| `DarkMode_GradientColor` | Background color in dark theme. Not used for `EffectType` 6–8. |
| `LightMode_GradientColor` | Same for light theme. |
| `DarkMode_BorderColor` | Border color in dark theme. On Windows 11, alpha may be ignored with rounded corners. |
| `LightMode_BorderColor` | Same for light theme. |
| `NoBorderColor` | `1` — do not set a custom border color. |
| `CornerType` | Corner shape: `0` system, `1` square, `2` large rounded, `3` small rounded. The taskbar XAML panel has a longer scale; see note 1. On `Root`, it is written directly under `Root` and only on Windows 11. On Windows 10, corner controls remain visible but disabled (Root: the entire “Corner type” section; Popup: only “Shape”; taskbar flyout: the entire section). |
| `EnableDropShadow` | `1` enables shadow. |

Colors are written under the state subkey — `Root\Active\*` and
`Root\Inactive\*` (or directly under `Root` when `SeparateActiveInactive=0`); reads
fall back from state to `Root`. Light and dark themes are independent:
GlassSettings edits the **current** theme's color (`LightMode_GradientColor` or
`DarkMode_GradientColor`), and a missing key for the other theme uses its default
(`LightMode_GradientColor` → `0x9EDDDDDD`, `DarkMode_GradientColor` →
`0x412B2B2B`). The default is the same for active and inactive states, so if no
dark-theme colors are set, active and inactive windows look alike and
`StateTintAnimation` does not start because there is no change to animate.

Live reload after changing a color applies it to each open window according to
that window's own state: changing the “Inactive” tab color immediately updates
inactive windows without activation, while active windows retain their own color,
and vice versa.

## Animation (`Animation`)

| Parameter | Description |
|---|---|
| `EnableFluentAnimation` | `1` enables Fluent animation for the section. Not exposed by the page sliders. |
| `PopInStyle` | Entrance style: `0` slide down, `1` wave, `2` slide right, `3` scale. Default `0`. |
| `FadeOutTime` | Fade-out duration, ms. Default 350. |
| `PopInTime` | Entrance duration, ms. Default 250. |
| `FadeInTime` | Fade-in duration, ms. Default 87. |
| `StartRatio` | Initial scale or offset, 0–100%. Default 50. |
| `ImmediateInterrupting` | `1` immediately interrupts the previous animation. Default `0`. |

## Menus (`Menu`)

| Parameter | Description |
|---|---|
| `EnableCustomRendering` | `1` enables custom menu-item drawing. Disabling clears item-state appearance settings. |
| `NoSystemDropShadow` | `1` disables system shadow. Default `0`. |
| `EnableImmersiveStyle` | `1` enables modern menu style. Default `1`. |
| `NoModernAppBackgroundColor` | `1` disables UWP icon backgrounds. Default `1`. |
| `ColorTreatAsTransparent` | Icon background color to remove, from corners toward the center. Presence of the value enables removal. |
| `ColorTreatAsTransparentThreshold` | How close a color must be to count as the same. Default 50. |

Menu item states are `Menu\Hot` (hover), `Menu\DisabledHot` (hover over disabled
item), `Menu\Focusing` (keyboard focus frame), and `Menu\Separator`. Value names
are shared.

| Parameter | Description |
|---|---|
| `Disabled` | `1` does not draw this state. Default `0`. |
| `CornerRadius` | Rounding of the background or frame. Default 8. |
| `EnableThemeColorization` | `1` uses the Windows accent color instead of the color picker. |
| `DarkMode_Color` | Color in dark theme. |
| `LightMode_Color` | Color in light theme. |
| `Width` | Stroke thickness for `Focusing` and `Separator`. 1000 ≈ 1 px. Default 1000. |
| `DarkMode_ThemeColorizationType` | Theme-color type string. Default `ImmersiveStartHoverBackground`; this default is not written to the registry. |
| `LightMode_ThemeColorizationType` | Same for light theme. |

## Tooltips (`ToolTip`)

In addition to shared appearance settings:

| Parameter | Description |
|---|---|
| `DarkMode_Color` | Tooltip color in dark theme. Factory default is `0xFFFFFFFF` until the key is written. |
| `LightMode_Color` | Tooltip color in light theme. Factory default is `0xFF1A1A1A`. |
| `MarginsType` | `0` adds margins; `1` replaces them. |
| `Margins_cxLeftWidth` | Left margin. Default 6. |
| `Margins_cxRightWidth` | Right margin. Default 6. |
| `Margins_cyTopHeight` | Top margin. Default 6. |
| `Margins_cyBottomHeight` | Bottom margin. Default 6. |

## Windows (`Root`)

| Parameter | Description |
|---|---|
| `NoBackdrop` | `1` disables backdrop (the “Solid glass” toggle is off). Missing key means backdrop is allowed. |
| `StateTintAnimation` | `1` animates active↔inactive transitions; missing or `0` disables animation (default). Respects the Windows system setting (`SPI_GETCLIENTAREAANIMATION`). Works with `EffectType` 4 and 5 on Windows 11 and `EffectType` 2, 3, and 4 on Windows 10. For Windows 10 `ET 4`, every frame rebuilds Acrylic using a single inward height step `h - 1 ↔ h`, preserving `0x200` and suppressing `WM_WINDOWPOSCHANGED`/`WM_SIZE`; see `GlassShared/docs/win10-swca-backdrop.md` § 4 / § 4.1. Also controls smooth transitions for GlassSettings' own windows on Windows 10 (`MainWindow` ET3/ET4 and `TextVisualTuningWindow` ET4). ET is configured separately for `Root\Active` and `Root\Inactive`, so animation may transition between different effects; frames use the accent of the target state. |
| `StateTintAnimationDuration` | Animation duration in milliseconds (for desktop windows and GlassSettings windows on Windows 10). GlassSettings presets: 100, 200, 300, 400; engine accepts 50–1000; default 200. |
| `SeparateActiveInactive` | `0` uses one set for active and inactive windows; `1` separates them (`Root\Active` and `Root\Inactive`). If missing, separate mode is used when appearance settings already exist under either state key. |
| `CornerType` | Window corners on Windows 11. Uses the Appearance table's scale. |
| `GlassDrawThemeConstantAlpha` | Under `Root\Active` and `Root\Inactive`: DrawTheme opacity, 0–255. Missing key means 255. |

`RootBackdropMode` is not stored in the registry. Runtime policy selects `0` (Off)
when `NoBackdrop=1`, `1` (DWM/OpenGlass) when the DWM/OpenGlass pipeline is active,
or `2` (SWCA) in other allowed cases. In Windows 10 Explorer with OpenGlass
active, Glass preserves its NC frame while applying its configured DWM root
backdrop; on Stop it removes only Glass-marked DWM blur, without resetting OpenGlass
margins/NC attributes.

Icon background removal settings are under `Root\Control\Ribbon`, `ListView`,
`TreeView`, `Toolbar`, `Button`, and `Static`. Each section has the two values used
for menu icons: `ColorTreatAsTransparent` and
`ColorTreatAsTransparentThreshold` (default color `0xFFFFFFFF`, threshold 50).

## Taskbar (`Tray`)

General taskbar appearance settings are under `Tray`. The XAML path is under
`Tray\Xaml` and `Tray\Xaml\Popup`, `Preview`, `Menu`, and `Tooltip`.

| Parameter | Location | Description |
|---|---|---|
| `BorderDrawMode` | `Tray` | `0` uses DWM border; nonzero uses XAML border. |
| `SeparateZones` | `Tray\Xaml` | `1` splits the taskbar into separate groups. |
| `CornerTypeSchema` | `Tray\Xaml` | Internal marker for the corner scale. Current schema is `3`; see note 1. |
| `CachedSystemFillArgb` | `Tray\Xaml` | Snapshot of system fill. Not a setting. |
| `CachedSystemStrokeArgb` | `Tray\Xaml` | Snapshot of system border for “Default”. Not a setting. |

## Text

Stored at the root key, separately for dark and light themes. If a value is absent
or equals its factory default, the key is deleted.

| Parameter | Description |
|---|---|
| `DarkMode_GlobalTextGlow` | Text glow, `REG_BINARY`, 16 bytes. See note 2. |
| `LightMode_GlobalTextGlow` | Same for light theme. |
| `GlassInkAlphaCapsule` | Text-ink profile, `REG_BINARY`, 100 bytes. See note 3. |

System fonts are read and written by the Text page as `REG_BINARY` under
`HKCU\Control Panel\Desktop\WindowMetrics`: `CaptionFont`, `SmCaptionFont`,
`MenuFont`, `StatusFont`, `MessageFont`, and `IconFont`.

## Processes and service keys

| Key | Description |
|---|---|
| `AttachList` | Value name is the EXE name. `DWORD`: `0` do not inject, `1` popups only, `2` full injection. |
| `BlockList` | Value name is the EXE name. `DWORD` `1` means the process is in the user block list. Built-in entries are not written to the registry. |
| `DisabledList` | Not edited by GlassSettings or included in the settings snapshot. |
| `Crashes\DumpFolder` | String: minidump directory. If empty, the same value is checked at the key root, then under `HKCU\Software\Glass\CrashGuard`. Otherwise `%LOCALAPPDATA%\GlassPlatform\Crashes` is used. |
| `GlassSettings\MainWindowPlacement` | GlassSettings window position; not an appearance setting. |

## GlassSettings window (`GlassSettings`)

| Parameter | Description |
|---|---|
| `EnableSystemFont` | `1` uses the system UI font. |
| `ValidateSettingsOnStartup` | `1` validates settings consistency at startup. |
| `AppTheme` | Window theme: `0` follows system, `1` light, `2` dark. `0` is not stored. |
| `WindowBackdrop` | Window background: `0` system, `1` Acrylic, `2` Mica, `3` Mica Alt, `4` blur (SWCA ET3 + system WinUI 3 noise, Windows 10 only; normalized to `1` on Windows 11, and values `2`/`3` normalized to `1` on Windows 10). `0` is not stored. |
| `WindowBusyOverlayMode` | Busy overlay: `0` Acrylic, `1` dimmed. `0` is not stored. |
| `AppUiLanguage` | BCP-47 string (`ru-RU`, `en-US`). Missing means system language. |
| `UpdateCheckInterval` | Update checks: `0` daily, `1` weekly, `2` monthly, `3` never. |
| `CrashReportEnabled` | `1` enables crash report generation in `GlassSettings` (gate switch on System page; default `0`). |
| `CrashReportAllowWinDbgDownload` | `1` permits using Microsoft WinDbg (`cdb.exe`) for dump analysis when installed (default `0`; `1` when master is enabled and child is unset). |
| `CrashReportAllowSymbolDownload` | `1` permits downloading Microsoft public symbols and SHA-256-verified GlassPlatform PDB archives (`GlassSymbols-{x64,x86}.zip` from GitHub Releases, matched by RSDS `GUID+Age`) into `%SystemDrive%\Symbols` (`C:\Symbols`; default `0`; `1` when master is enabled and child is unset). |
| `CrashReportAutoGenerate` | `1` automatically generates `<dump>.report.txt` inside `%LOCALAPPDATA%\GlassPlatform\Reports` for new crash dumps while `CrashReportEnabled` is `1` (default `0`; `1` when master is enabled and child is unset). |
| `CrashReportIncludeSystemInfo` | `1` includes OS and installed product versions in crash reports (default `1`). |
| `CrashReportIncludeModules` | `1` includes loaded modules and PDB RSDS identifiers in crash reports (default `1`). |
| `CrashReportIncludeExtendedContext` | `1` includes extended platform context (`MINIDUMP_USER_STREAM` `0x474C0001`, CrashGuard breadcrumbs when available, unloaded modules, hook/overlay hints, `.managed.log`, raw stack CALL candidates; default `1`). |
| `CrashReportRedactUserPaths` | `1` redacts `%USERPROFILE%` and `\Users\<name>\` segments in generated crash reports (default `1`). |
| `WindowsNotificationsEnabled` | `1` enables Windows Notification Center toast notifications for auto-generated crash reports and available product updates (default `0`). It does not gate update checks themselves: the check lives in `GlassSettings.Native` (`GlassSettings_RunUpdateCheck`) — the platform host triggers it via `rundll32` (`GlassSettings_CheckUpdatesSilentRundll`) and GlassSettings calls it directly on startup whenever `UpdateCheckInterval` is not `Never`; the host never launches `GlassSettings.exe` for a check. This option only controls whether a toast is shown for a found update. |
| `UpdateCheckState` | Consolidated update-check state as one `REG_BINARY` struct (32 bytes, little-endian): `version` DWORD (=1), `flags` DWORD bitmask of products with a new version found (bit 0 = Glass bundle as a whole, bits 1–4 = platform64/platform32/settings64/settings32, bit 5 = OpenGlass, bit 6 = SecureUxTheme), then three FILETIME stamps of the last successful network check (Glass, OpenGlass, SecureUxTheme; 0 = never checked). Flags are the authoritative existence signal for the pending offers below (the payload keys store only details) and are recomputed from the payload whenever a pending offer is written or cleared and at the end of every Native check run, which also clears a product's flag once its update is installed; stamps are written only on a successful check, so a failed check retries next cycle. Legacy per-product ISO `*UpdateLastCheckUtc` strings are not read (no migrations) and are deleted by startup cleanup; an absent struct means “never checked”. |
| `ExecutableFilePickerLastPath` | Last directory of the EXE open picker. The three picker histories are deliberately separate (open, backup, save) because the hosted picker has no OS MRU to share and each workflow normally starts in a different tree (installed executables, Documents, report output). |
| `BackupFilePickerLastPath` | Last directory of the `.glassbackup` open picker; written even when the dialog is cancelled, so the next open reopens where the user left off. |
| `SaveFilePickerLastPath` | Last directory used by the crash-report Save dialog; independent from open and folder picker history. |
| `LastAppliedThemeFilePath` | Most recently applied `.theme` source file (written on a successful apply; `Custom.theme` snapshots are not recorded). Windows exposes no per-app “last theme source we applied” value — the current system theme may already be the personalized `Custom.theme` — so GlassSettings keeps its own copy and uses it as the first candidate when resolving the accent “Default” baseline on the Colors page. |
| `LastAppliedThemeAccentColor` | Accent from that theme; baseline for “Default” on the Colors page. |
| `LastAppliedThemeDwmFingerprint` | `REG_BINARY` struct (36 bytes, little-endian): `version` DWORD (=2), `presentMask` DWORD, then seven DWORD slots (`GlassType`, `ColorizationColorOverride`, `GlassOpacity`, `ColorizationColorInactive`, `ColorizationColorBalanceOverride`, `ColorizationBlurBalanceOverride`, `ColorizationAfterglowBalanceOverride`); a cleared mask bit means the slot was absent. Bit 7 records the presence of `ColorizationAfterglowOverride` only (its value is rewritten by themes). Captured after applying a theme and compared structurally with the live fingerprint to drive the Colors “Save” dirty gate. A legacy string value is not read (no migrations) and is treated as absent. |
| `GlassUpdatePendingOffers` | `REG_BINARY` blob of pending Glass catalog offers: header `{version=1, count}` (two DWORDs) followed by fixed 56-byte records `{productId, arch (0=x64, 1=x86), wchar version[24]}`; `productId` 0=platform64, 1=platform32, 2=settings64, 3=settings32. Written by `GlassSettings.Native` after merging a fresh catalog check with still-valid previous offers (and by GlassSettings reconcile); decoded to render the pending bundle/product notice and to reconcile offers against installed versions. A legacy `REG_SZ` list (`id\|arch\|version` tokens joined with `;`) is not read (no migrations) and is treated as absent. |
| `RecentChangedSections` | Internal UI recency for the Home “Recommended settings” card: `destination=count=lastUsedUtcUnix` entries joined with `;` (at most 8 stored, top 3 shown, 120-day cutoff). Managed only by `SettingsRecentSectionsService`; not a setting and excluded from settings snapshots. |
| `OpenGlassUpdate*` / `GlassUpdate*` / `SecureUxThemeUpdate*` | Internal per-product update-check payload, split by concern: pending offer (`PendingVersion`, `PendingUrl`, plus OpenGlass `PendingChannel`/`PendingRepair`/`PendingWindowsBuild`) and user reaction state (`NoticeDismissedVersion`, Glass `DismissedOffers` — written when the user closes the in-app notice or presses the toast “Skip” button; a toast is re-shown at every check until then, provided Windows notifications are enabled). Schedule and found-version flags live in the consolidated `UpdateCheckState` struct above. The check itself runs in `GlassSettings.Native`: the x64 host owns the common Glass build (platform64/platform32) and settings64; the x86 host always checks only its own bitness (settings32, plus platform32 on x86-only installs — it never reads the x64 version) and, on 64-bit systems with a dual install, runs only after the x64 host and only if the x64 host found no new bundle. OpenGlass and SecureUxTheme are independent packages outside the Glass bundle: they are checked in the normal schedule only by the main host whose bitness equals the OS bitness. OpenGlass exists only as an x64 product, so on 32-bit Windows it is never checked (and never found). When checks are forbidden (`UpdateCheckInterval=Never`) all flags and pending offers are deleted (stamps are kept). The legacy write-only `*UpdateLastCheckOk`, `UpdateCheckOfflineNoticeDismissed` and `*UpdateNotifiedVersion` values are deleted by `ClearLegacyUpdateCheckState` on the next startup check (also cleaned by the Native checker). |

For unpackaged WinUI 3 toast activation, `GlassSettings` (`WindowsNotificationService`) also registers two per-user keys under `HKCU\Software\Classes\`:

- `AppUserModelId\StanislavKa.GlassPlatform.Settings` (`DisplayName`, `IconBackgroundColor`, `IconUri`)
- `glassplatform-settings` (`(Default)`, `URL Protocol`, `shell\open\command` → `"<GlassSettings.exe>" --uri "%1"`)

## DWM crash guard (`OpenGlassGuard`)

`HKCU\Software\StanislavKa\GlassPlatform\OpenGlassGuard` is a persistent marker
for the `dwm.exe` crash guard after OpenGlass starts (written by Setup and
GlassSettings; see AGENTS.md → “DWM crash guard”). The key is created only when
OpenGlass is installed/started under the guard. Manual editing is not required and
does not clear quarantine outside the wizard.

| Value | Type | Description |
|---|---|---|
| `ArmedAt` | `QWORD` | FILETIME UTC when the guard was armed. |
| `ArmedBy` | `DWORD` | Who armed it: `1` Setup, `2` GlassSettings. |
| `OsBuild` | `DWORD` | OS build at arming time (`RtlGetVersion`); `0` if unavailable. |
| `OgVersion` | `SZ` | OpenGlass version at last arming (for example, `3.0.2.3749`). |
| `CrashTimes` | `BINARY` | Array of UTC FILETIME `dwm.exe` crash timestamps in a rolling 30-second window (up to 8); retained so the second half of a cycle survives session restart. |
| `Quarantine` | `DWORD` | `1` means quarantine is active: automatic OpenGlass startup is blocked. |
| `Reason` | `DWORD` | `1` second crash in a 30-second window; `2` second crash in Danger mode; `3` failsafe (third crash in one watch cycle). |
| `QuarantinedAt` | `QWORD` | FILETIME UTC when quarantine was applied. |
| `LastResult` | `DWORD` | `0` none, `1` clean window (30 seconds without a crash), `2` quarantined, `3` interrupted (Disarm), `4` system shutdown, `5` hard 120-second limit. |

Quarantine is cleared automatically for a strictly newer OpenGlass version
(comparison of `OgVersion` with the installed version) or manually: use “Enable
autostart and launch” on the yellow GlassSettings notice (Home/System) or choose
“Auto” in the OpenGlass row's split-button menu. `CrashTimes` history and
`QuarantinedAt` are retained for diagnostics after clearing. The marker does not
block manual OpenGlass launch. In Disabled mode, launch is unavailable until the
user changes the service/task to Auto or Manual. Quarantine itself does not disable
the service or legacy task; the guard changes them to Manual (autostart off, manual
start allowed; an explicitly Disabled setting is preserved).

## Installation directory

| Key | Description |
|---|---|
| `HKCU\Software\GlassPlatform\InstallPath` and `HKCU\Software\Wow6432Node\GlassPlatform\InstallPath` | Install directory written by Setup. An x86 process reading from a 64-bit process uses the Wow6432Node view. |
| `HKCU` and `HKLM` `\Software\StanislavKa\GlassPlatform\InstallPath` | Fallback path used by GlassSettings to find OpenGlass if the first key does not specify an install directory. |

## Windows keys

GlassSettings changes these together with wallpaper, accent, and theme. They are
Windows keys, not platform keys. Hive: `HKCU`.

| Key | Values |
|---|---|
| `Software\Microsoft\Windows\CurrentVersion\Themes\Personalize` | `AppsUseLightTheme`, `SystemUsesLightTheme` (`1` light theme), `EnableTransparency`, `ColorPrevalence` (`1` accent on title bars and taskbar). |
| `Software\Microsoft\Windows\CurrentVersion\Explorer\Accent` | `AccentColorMenu`, `StartColorMenu` — menu accent. |
| `Software\Microsoft\Windows\CurrentVersion\Themes\History\Colors` | `ColorHistory0` … recent accents. |
| `Software\Microsoft\Windows\DWM` | `AccentColor`, `ColorPrevalence` — Windows accent. Other DWM values are OpenGlass settings; there are more than in the Glass tables. See the [OpenGlass reference](https://github.com/ALTaleX531/OpenGlass/wiki/Configuration-and-registry-reference). |
| `Control Panel\Desktop` | `Wallpaper`; `AutoColorization` (`1` derives accent from wallpaper); `WallpaperStyle` and `TileWallpaper` control scaling; see note 4. |
| `Control Panel\Colors` | `Background` — solid background color, `R G B` string. |
| `Control Panel\Personalization\Desktop Slideshow` | `ImagesRootPath`, `Shuffle` (`1` randomizes), `Interval` (ms: 60000, 600000, 1800000, 3600000, 21600000, 86400000). |
| `Software\Microsoft\Windows\CurrentVersion\Explorer\Wallpapers` | `BackgroundType`: `0` picture, `1` solid color, `2` slideshow, `3` Spotlight. `GlassLastSlideshowFolder` is the album folder. `GlassLastSlideshowKind`: `Folder` or `WindowsDesktopBackgrounds`. `SlideshowSourceDirectoriesSet` is an internal flag. |
| `Software\Microsoft\Windows\CurrentVersion\DesktopSpotlight\Settings` | `EnabledState` — Spotlight enabled. |

## Notes

1. **XAML panel corners.** `CornerType` under `Tray\Xaml` and related sections:
   `0` system, `1` square, `2` large, `3` small, `4` extra-large, `5` maximum.
   `CornerTypeSchema = 3` identifies this scale. If the schema marker is less than
   2, old value `4` (then meaning maximum rounding) is migrated to `5`.
2. **`GlobalTextGlow`.** Four consecutive `DWORD`s: enabled (`0`/`1`), radius in
   thousandths (0–1000, factory default 300), AARRGGBB color, propagation mode
   (`0` popups only, `1` moderately across windows, `2` global).
3. **`GlassInkAlphaCapsule`.** `DWORD` signature `GVT1` (`0x31545647`), mode
   (`0` automatic, `1` one profile, `2` two profiles), reserved `DWORD`, then two
   44-byte profiles. Profile fields, in order: coverage gamma in thousandths,
   `PreserveClearTypeTint`, alpha scale in thousandths, fringe gain in thousandths,
   alpha addition, target blend alpha, background gray level, fringe softening in
   thousandths, pseudo-glow (`0`/`1`), its radius in thousandths, and its intensity.
   The UI writes some legacy fields as neutral values: ClearType preservation `0`,
   both scales `1000`, alpha addition `0`, background gray `0`.
4. **Wallpaper scaling.** (`WallpaperStyle`, `TileWallpaper`) pairs: Fill `10`/`0`,
   Fit `6`/`0`, Stretch `2`/`0`, Tile `0`/`1`, Center `0`/`0`, Span `22`/`0`.
