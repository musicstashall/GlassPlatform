# Build

**Cursor skill:** `.cursor/skills/build/SKILL.md`

## Build the solution

**System:** MSBuild, Visual Studio solution (`.sln`)

```bat
:: Debug
msbuild GlassProject.sln /p:Configuration=Debug /p:Platform=x64

:: Release
msbuild GlassProject.sln /p:Configuration=Release /p:Platform=x64

:: One project
msbuild GlassCore\GlassCore.vcxproj /p:Configuration=Debug /p:Platform=x64
```

## GlassSetup

The setup wizard is the **`GlassSetup`** project in the solution (**x86 only**;
output `Build\GlassSetup\Debug\` / `Release\`):

```bat
msbuild GlassProject.sln /t:GlassSetup /p:Configuration=Debug /p:Platform=x86
```

See [GlassSetup/README.md](../GlassSetup/README.md) and the
[GlassSetup build guide](../GlassSetup/docs/build-guide.md).

## Publish GlassSettings

GlassSettings is published separately from the solution after building the
platform and GlassSettings:

```bat
:: x64
msbuild GlassSettings\GlassSettings.csproj /p:Configuration=Debug /p:Platform=x64 /t:Publish /p:PublishProfile=win-x64 /p:GlassSettingsSkipPublishForMsi=true

:: x86
msbuild GlassSettings\GlassSettings.csproj /p:Configuration=Debug /p:Platform=x86 /t:Publish /p:PublishProfile=win-x86 /p:GlassSettingsSkipPublishForMsi=true
```

For Release, `GlassSettingsSkipPublishForMsi` is required: `Build` inside `Publish`
already invokes `GlassSettingsPublishForMsi`, and the second pass removes native
WASDK DLLs from the publish directory.

**Publish output:**

- `Build\x64\Debug\GlassSettings\` — single-file EXE + WASDK native DLLs
- `Build\x86\Debug\GlassSettings\` — same for x86

**Publish profiles:** `GlassSettings\Properties\PublishProfiles\win-x64.pubxml`,
`win-x86.pubxml`.

## Do not remove WinUI assets from GlassSettings output

`Microsoft.UI.Xaml\Assets\NoiseAsset_256x256_PNG.png` under
`GlassSettingsUnpackaged` (and in publish output) is the `AcrylicBrush` noise
texture. Without it, the composition brush cannot be created, and all Acrylic
surfaces disappear at once: dialog backgrounds, the `WindowBusyOverlay` curtain,
tooltips, and ComboBox dropdowns (key `AcrylicInAppFillColorDefaultBrush`). The
2026-09-08 regression was caused by `RemoveWinUIAssets` deleting the entire
folder; that target was removed. `MaterialTextureLoader` (noise from
`Windows.UI.Xaml.Controls.dll`) feeds only the material preview and does not fix
the brushes. Verify after build:

```powershell
Test-Path Build\x64\Debug\GlassSettingsUnpackaged\Microsoft.UI.Xaml\Assets\NoiseAsset_256x256_PNG.png
```

## Platform and tests — user only

**Only the user starts, stops, and tests GlassPlatform** (LogViewer START/STOP,
`Rundll32 … Main /start` or `/stop`, `stop.vbs`, debugging in VS, restarting
Explorer, etc.).

**The assistant must not:**

- start or stop the platform by any means;
- invoke `Rundll32`, `stop.vbs`, scripts, or APIs “on behalf of the user” to start/stop;
- terminate processes (`taskkill`, “free a DLL”, or similar) to unblock a build.

For the user's reference (not for the assistant to execute): the host is
`C:\Windows\System32\Rundll32.exe`, with arguments such as
`"<path>\Build\x64\Debug\GlassCompat.dll",Main /start` and `Main /stop`.
It can also be stopped through LogViewer or `stop.vbs` in the build directory.

## MSBuild errors

**Ordinary compiler errors** (C2065, C2039, C1083, etc.) should be fixed in a loop
until the build is clean, without user intervention.

**LNK1168** (cannot write DLL — the file is locked/loaded):

1. Do **not** stop the platform or touch processes yourself.
2. Tell the user which file is locked and that the build failed. Do not rerun MSBuild.
3. Present a question with exactly these two options (verbatim):
   - `Модули освободил, можно повторить сборку` (“Modules released; retry the build”)
     — after this answer, rerun the same MSBuild command once;
   - `Сборку выполнил сам` (“I built it myself”) — do not run anything; wait for the
     user to build manually and report the result.
4. **Wait for the user's response** and act only according to the selected option.

Do not retry builds in a loop on LNK1168 without a user response.
