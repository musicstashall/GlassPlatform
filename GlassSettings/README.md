# GlassSettings

**Related code:** `GlassSettings/` (WinUI, C#), `GlassSettings/Native/` (C++ helper, unlocker, presence).

The platform settings application. Detail pages use a serialized UI + registry + notice pipeline — read [docs/GlassSettings-page-pipeline.md](docs/GlassSettings-page-pipeline.md) **before** changing pages.

## Settings version

The main application version and both Settings MSI versions come from the shared product-set source: `GlassProductVersion` in the root `Directory.Build.props` and the current session's product-set number. Settings has no separate version. FileVersion keeps its own project counter, with the same first three fields, `2.0.0`. The native helper is versioned separately and does not determine the application version.

The EXE ProductVersion is the product-set version. Before packaging, a read-only check compares it with the package ProductVersion; a stale EXE or an unexpected version override fails the build. The EXE and Native helper are not launched for this check. Single-file publish is supported; a managed DLL is not required for validation.

Both Settings payloads are built in the product-set session: **Release|x64: GlassShared → GlassSettings (its target builds Native) → GlassSettings-x64**; then **Release|x86: GlassShared → GlassSettings → GlassSettings-x86**. A previously built Release x86 GlassUnins is required; if missing, first build **Release|x86: GlassShared → GlassUnins**. After rebuilding products, the release directory is recreated from the completed MSIs. See the [version contract](../GlassSetup/docs/msi-product-versions.md).

## Documentation

| Topic | Document |
|---|---|
| Stock theme before removing SecureUxTheme | [docs/stock-theme-maintenance.md](docs/stock-theme-maintenance.md) |
| WinUI overview | [docs/GlassSettings-WinUI.md](docs/GlassSettings-WinUI.md) |
| Page operation pipeline | [docs/GlassSettings-page-pipeline.md](docs/GlassSettings-page-pipeline.md) |
| Notices / defer / external sync | [docs/GlassSettings-notices.md](docs/GlassSettings-notices.md) |
| “Composition” page (reference) | [docs/DwmColorizationPage.md](docs/DwmColorizationPage.md) |
| Host-glass / live reload | [docs/GlassSettings-host-glass.md](docs/GlassSettings-host-glass.md) |
| Live OFF for Root backdrop (NONE) | [docs/RootBackdropDisableSequence.md](docs/RootBackdropDisableSequence.md) |
| PlatformPresenceService | [docs/PlatformPresenceService-architecture.md](docs/PlatformPresenceService-architecture.md) |
| UI development | [docs/GlassSettings-development.md](docs/GlassSettings-development.md) |
| Hosted dialogs and curtain | [docs/GlassSettings-hosted-dialog.md](docs/GlassSettings-hosted-dialog.md) |
| Sliders (deferred commit) | [docs/GlassSettings-slider-commit.md](docs/GlassSettings-slider-commit.md) |
| NumberBox (commit on Enter) | [docs/GlassSettings-numberbox-commit.md](docs/GlassSettings-numberbox-commit.md) |
| Localization | [docs/GlassSettings-localization.md](docs/GlassSettings-localization.md) |
| Related support section | [docs/GlassSettings-support-section.md](docs/GlassSettings-support-section.md) |
| Crash reports and capture diagnostics | [docs/GlassSettings-crash-reports.md](docs/GlassSettings-crash-reports.md) |
| Detail cards | [docs/GlassSettings-detail-cards.md](docs/GlassSettings-detail-cards.md) |
| Customization / baseline | [docs/GlassSettings-customization-tracking.md](docs/GlassSettings-customization-tracking.md) |
| Tooltips (acrylic) | [docs/GlassSettings-tooltips.md](docs/GlassSettings-tooltips.md) |
| Reflections: PNG tiling, SVG, settings, ProgramData, and permissions | [docs/ReflectionTextures.md](docs/ReflectionTextures.md) |
| Atlas previews | [docs/GlassSettings-atlas-preview.md](docs/GlassSettings-atlas-preview.md) |
| Wallpaper crossfade in preview | [docs/GlassSettings-wallpaper-preview-crossfade.md](docs/GlassSettings-wallpaper-preview-crossfade.md) |
| Stylization preview | [docs/GlassSettings-stylization-layered-preview.md](docs/GlassSettings-stylization-layered-preview.md) |
| Settings search | [docs/GlassSettings-search.md](docs/GlassSettings-search.md) |
| Adaptive layout | [docs/GlassSettings-adaptive-layout.md](docs/GlassSettings-adaptive-layout.md) |
| Visual styles | [docs/GlassSettings-visual-styles.md](docs/GlassSettings-visual-styles.md) |
| Window launch and backdrop on Windows 10/11 | [docs/GlassSettings-window-backdrop.md](docs/GlassSettings-window-backdrop.md) |
| Ink wizard (TextVisualTuning) | [docs/TextVisualTuningWizard.md](docs/TextVisualTuningWizard.md) |

## OpenGlass reflections

The collection is divided into tiled PNGs, vector SVG artwork, and unprocessed legacy images. For tiles/SVGs, the dialog lets users adjust scale, color/brightness/hue, and opacity in a shared picker, softness from 0–20 px, and noise; noise or all processing can be disabled. Each pattern has one source instead of Dark/Lite pairs; themed presets are selected in the dialog. Preview mirrors monitor layout and uses the shared live wallpaper cache with crossfade. Applying creates one final PNG per display profile under `%PROGRAMDATA%\OpenGlass\Presets\Textured\<SID>\<displayProfileKey>.png`; the canonical Windows SID scopes files, while profile recipes remain in HKCU and the geometry-based profile key is unchanged.

GlassSettings protects each SID output directory with a per-user DACL; it does not elevate or change the shared root's ACL. The root still needs suitable create/traverse permissions, and must not grant untrusted users broad sibling-delete/modify rights. Old flat canvases are only copied after an exact per-user HKCU record and file hash check; otherwise a valid recipe is rendered again. Details and the validation checklist: [Reflections](docs/ReflectionTextures.md).

## Process list and platform stop

- **Data source:** injection map and process scan (`Services/InjectRuntimeMonitor.cs`), with no separate cache of rejected entries; when the map closes, the list is cleared.
- **The app's own tools are hidden:** `GlassSettings.exe` and `LogViewer.exe` are filtered in every list-building path (`IsOwnToolProcess`). The platform host (`rundll32` + `GlassCompat`) remains visible because it is what is being monitored, but it is not counted as a leftover.
- **Unload is shown progressively:** a row does not disappear immediately; module indicators fade one at a time (`kFadeTicks`). Fading rows are not counted as leftovers.
- **“Rejected”** means processes for which the GlassCompat load gate denied loading (`ModuleCompat` bit in the map slot).
- **Stop** uses the shared coordinator: `NativeHostInterop.RequestPlatformStop` → `Shared::GlassStop` (`Reason::User`), after which the UI shows any leftovers. See [GlassShared/docs/stop-unification.md](../GlassShared/docs/stop-unification.md).

See also: [GlassCore/docs/glasscore-text.md](../GlassCore/docs/glasscore-text.md) (text rendering / ink).

## SecureUxTheme: Settings role

The toggle controls IFEO/COM registration, not the MSI. Disabling restores the stock COM InProcServer32 entries and removes SecureUxTheme4.dll load tokens; files, MSI, and its uninstall registration remain. Before disabling an active mechanism, the stock visual style is checked. A reboot is required for already-loaded hooks to be removed after registration changes. The MSI installs GlassSetup and is removed by Windows Installer/uninstaller.

After normal removal of the vendor MSI, permanent ThemeUiProxy and COM redirections may remain. Inactive files are not a conflict and do not mean the product is installed. Remaining COM registration can be disabled without the patcher; enabling requires the complete installed set of native/WOW modules. Foreign COM values and active incompatible legacy hooks are not overwritten. Details and unfinished servicing work: [GlassSetup README](../GlassSetup/README.md).

## Settings archive (System → Settings Backups)

“Change” in System Maintenance launches the verified cached Setup through a maintenance ticket. “Create backup” creates a unique `GlassSettingsBackup-*.glassbackup` in the Documents root. It is a ZIP containing `manifest.json` (formatVersion=2, parts list, SHA256) and `registry.json`, an array of Section/Hive/View/Key/Name/Type/Data records. Data is Base64-encoded original bytes; Type is the numeric Win32 REG_* type. For an OpenGlass value, Type/Data=null means the value was absent and restore deletes it.

The backup covers only the current user's HKCU, both registry views on 64-bit systems. Other profiles and HKLM are not read. Install paths, `Crashes`, and `Installer` are excluded. Included parts:

- Glass appearance — `Software\StanislavKa\GlassPlatform` root and subkeys, except lists, `GlassSettings`, `Crashes`, and `Installer`;
- process lists — only `AttachList` and `BlockList`;
- OpenGlass — the 49 names in `kDwmOpenGlassRules`, not the five stock Windows colors or the entire DWM key;
- application settings — the `GlassSettings` subkey.

Restore writes selected parts back to HKCU and broadcasts live reload. The file is not encrypted. Existing files are never overwritten. Double-clicking `.glassbackup` opens GlassSettings on System → Restore.

Implementation: `Services/SettingsRegistryBackupService.cs`, SystemPage UI.
Source contract: `GlassSetup/tests/settings_backup_contract.py`. This is not a substitute for C# compilation or Windows VM tests of file and registry APIs.
