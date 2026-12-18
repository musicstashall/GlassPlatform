# 11 · GlassShellExt, LogViewer, and GlassSettings

The solution includes three user-facing tools alongside the injection core: Windows 11 Explorer menu integration, real-time diagnostics, and safe settings management.

**`GlassShellExt` and Sparse MSIX.** Implements `IExplorerCommand` for the Windows 11 context menu. It can be registered with `regsvr32` (`DllRegisterServer` / `DllUnregisterServer`) or through the compact `GlassShellSparse` MSIX menu, which forwards to `explorer.exe`. Manually writing `shellex\\ContextMenuHandlers`, `CLSID\\…\\InprocServer32`, and `ExplorerCommandHandler` keys is prohibited.

**`LogViewer` (Named Pipe).** Receives structured diagnostic messages from `GlassHost`, `GlassCompat`, and `UICompat` over `\\.\\pipe\\GlassPlatform.Log`, with filtering by PID and subsystem. Platform logs are stored in `%LOCALAPPDATA%\\GlassPlatform\\Logs`; dumps are in `Crashes`.

**`GlassSettings` (WinUI 3).** The .NET 9 / WinUI 3 client edits all settings (including parallel `Root` / `Popup` sections), sends immediate `WM_GLASS_SYNC_CONFIG`, supports `NoBackdrop=1`, imports `.glassbackup v2` (49 OpenGlass keys), and migrates OpenGlass profiles. On Windows 10, the app's own windows (`MainWindow` in Acrylic ET4 / Blur ET3 modes with the WinUI 3 system-noise layer `NoiseAsset_256x256_PNG.png`, and `TextVisualTuningWindow` fixed at Acrylic ET4) use native exports from `GlassSettings.Native.dll` (`WindowBackdropNative.cpp`) and the shared state-tint animation mechanism in `GlassShared` (`Root\\StateTintAnimation`, `Root\\StateTintAnimationDuration`).

**Crash reports.** On Processes, the Crash reports journal lists saved `*.report.txt` files from `%LOCALAPPDATA%\GlassPlatform\Reports`; platform dumps default to `%LOCALAPPDATA%\GlassPlatform\Crashes` (overridable with `Crashes\DumpFolder`), and system WER dumps use `%LOCALAPPDATA%\CrashDumps`. New reports do not create a sibling JSON file. The Send action prefers the raw `.dmp` when it still exists and otherwise falls back to the saved text report. The current feedback endpoint accepts only raw `.dmp` files; the GitHub issue template asks for the saved text report and, when available, the raw dump.

Crash analysis adds an optional `[CRASH_CLASSIFICATION]` section that distinguishes loaded Glass modules from evidence on the exception path. The viewer reports no Glass involvement only when the module inventory and recovered stack provide sufficient, non-conflicting evidence. For newly analyzed dumps that meet this standard, report viewing, saving, and sending are not offered. Incomplete or conflicting evidence remains inconclusive. A verified exception address in a Glass module indicates involvement, but does not prove the underlying cause.

| Module | Artifact | Role |
|---|---|---|
| `GlassShellExt` | COM DLL + `GlassShellSparse.msix` | Explorer context menu |
| `LogViewer` | C# / named-pipe UI | Real-time logs |
| `GlassSettings` | `GlassSettings.exe` + `GlassSettings.Native.dll` | Settings, backups, reflection-canvas generation |

## Services and tasks: startup modes (Automatic / Manual / Disabled)

The `OpenGlassHost` service, legacy OpenGlass tasks (`OpenGlass Host`, `OpenGlass Legacy Host`), and platform tasks (`GlassPlatform.Win32 Autorun Task (x64)` / `(x86)`) use one model. Startup mode is independent of whether the item is currently running: starting it never silently enables a disabled service or task.

| Mode | Service | Task | Stopped state | Running state |
|---|---|---|---|---|
| Automatic | `SERVICE_AUTO_START` | Task and triggers enabled | Ready; start | Running; stop |
| Manual | `SERVICE_DEMAND_START` | Task enabled, all triggers disabled | Manual; start | Running; stop |
| Disabled | `SERVICE_DISABLED` | `ITaskSettings::Enabled = false` | Disabled; start blocked | Running; stop |

- **Systems page:** the split button reflects the mode. Its main action is blocked only when startup is impossible (task missing or Disabled); stopping a running item is always available. The menu offers only valid mode changes (Automatic → Manual / Disable; Manual → Automatic / Disable; Disabled → Automatic / Manual). Disable first stops the item, then disables it. Removal remains an installer-toggle operation; there is no Remove menu item.
- **Home page:** toggles start only from Ready in Automatic/Manual mode; stop is available while running in any mode.
- **Desktop menu:** disabled when the task is missing or Disabled and stopped; starting never enables a disabled task.
- **Explicit enablement** is limited to the installer (`StartPlatform(arch, enableIfDisabled)`) and the Automatic / Manual menu actions.
- **DWM crash watchdog:** quarantine changes the service and legacy task to Manual (disabling autostart but retaining manual launch; an explicit Disabled state is preserved). The notification's “Enable autostart and launch” action clears quarantine, switches to Automatic, and launches OpenGlass.

More details: [`GlassSettings/docs/GlassSettings-development.md`](https://github.com/musicstashall/GlassPlatform/blob/master/GlassSettings/docs/GlassSettings-development.md), [`GlassSettings/docs/GlassSettings-host-glass.md`](https://github.com/musicstashall/GlassPlatform/blob/master/GlassSettings/docs/GlassSettings-host-glass.md), and [`AGENTS.md`](https://github.com/musicstashall/GlassPlatform/blob/master/AGENTS.md).

Source: [docs.html · section 11](https://glass-platform.ru/docs.html) · ← [10](10-unload) · → [12](12-build-signing)
