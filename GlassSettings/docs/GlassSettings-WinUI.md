# GlassSettings (WinUI 3)

Glass settings window built with **WinUI 3** + **C# .NET 9** (unpackaged x64).

## Projects

| Path | Purpose |
|---|---|
| `GlassSettings/` | WinUI + Core (registry, snapshot, placement, live reload) in one `.csproj` |
| `GlassSettings/Native/` | `GlassSettings.Native.dll`: GlassCore (text preview, live reload), IFileOpenDialog, shell extension |

**Host GlassCore** (loads the engine in the settings process, without WndCompat): [GlassSettings-host-glass.md](GlassSettings-host-glass.md).

## Build

**Use MSBuild only** from the solution root (as for the other projects):

```bat
msbuild GlassProject.sln /p:Configuration=Debug /p:Platform=x64
```

Artifacts: `Build\x64\Debug\GlassSettings.exe`, `Build\x64\Debug\GlassSettings.Native.dll`; cache: `Cache\GlassSettings\x64\Debug\`.

Do not use `dotnet build` for validation — it uses different intermediate/output paths, and Visual Studio rebuilds the solution.

Run as administrator (`requireAdministrator`).

## MVP

Overview, System, **Glass Settings** (hub + Root/Popup/Taskbar), DWM, Processes, **Visual Styles**; placement `...\GlassSettings\MainWindowPlacement`; `GlassAlphaColorPicker`; host-glass for the Win32 picker.

UI development: [GlassSettings-development.md](GlassSettings-development.md). **Wallpaper crossfade in preview:** [GlassSettings-wallpaper-preview-crossfade.md](GlassSettings-wallpaper-preview-crossfade.md). **Page operation pipeline (detail transactions):** [GlassSettings-page-pipeline.md](GlassSettings-page-pipeline.md). **Notices and mirror:** [GlassSettings-notices.md](GlassSettings-notices.md). **Hosted dialogs and curtain:** [GlassSettings-hosted-dialog.md](GlassSettings-hosted-dialog.md). **Host-glass / live reload:** [GlassSettings-host-glass.md](GlassSettings-host-glass.md). **Registry baseline / gate:** [GlassSettings-customization-tracking.md](GlassSettings-customization-tracking.md). **Visual styles:** [GlassSettings-visual-styles.md](GlassSettings-visual-styles.md). **Localization:** [GlassSettings-localization.md](GlassSettings-localization.md). Card types: [GlassSettings-detail-cards.md](GlassSettings-detail-cards.md).

For UI development details, see [GlassSettings-development.md](GlassSettings-development.md).
