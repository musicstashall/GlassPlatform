<p align="center">
  <img src="GlassSetup/res/welcome_banner.png" alt="Glass Platform: glass panels, sliders, and taskbar" width="100%">
</p>

# Glass Platform

Glass Platform is experimental visual theming for Windows 10 and 11. It hooks GUI processes and changes how window frames, backgrounds, buttons, scroll bars, popups, and text are painted—applying transparency, glass effects, shared colors, and soft lighting to windows and shell surfaces. Windows, menus, and shortcuts themselves remain unchanged. License: [GNU GPL v3](LICENSE).

**Documentation:** [GitHub Wiki](https://github.com/musicstashall/GlassPlatform/wiki) · [Technical documentation](https://glass-platform.ru/docs.html) · [Registry reference](https://glass-platform.ru/registry.html)

**Changelog:** [Wiki changelog](https://github.com/musicstashall/GlassPlatform/wiki/Changelog), with a page for each release and an [Unreleased page](https://github.com/musicstashall/GlassPlatform/wiki/Changelog-Unreleased).

## What it changes

- **Windows and dialogs** — frames and backgrounds coordinated with the desktop. On Windows 10 in SWCA mode, the backdrop is clipped to the visible window bounds (`DWMWA_EXTENDED_FRAME_BOUNDS`) for `Transparent`, `Solid`, `Blur`, and `AcrylicBlur`, including resizable and fixed-size windows, live resizing, and effect changes without manually resizing the window. This addresses the known system issue where the backdrop can extend beyond the frame ([details](GlassShared/docs/win10-swca-backdrop.md)).
- **Standard controls** — buttons, lists, combo boxes, toolbars, and other common controls share a glass style.
- **Taskbar** — the taskbar and its elements are painted in separate zones.
- **Start menu, search, and flyouts** — use a palette coordinated with the rest of the shell.
- **Notification center and calendar** — receive the same treatment.
- **Context menus** — Win32 menus and some taskbar menus.
- **Desktop** — a platform control entry in the desktop context menu.
- **File Explorer** — folder windows share the shell palette.

Configure, enable, and stop the platform in **GlassSettings**; the same actions are available from the desktop context menu. Services and tasks have three startup modes—**Automatic**, **Manual**, and **Disabled**—in the split-button menu on the Systems page. Disabled blocks startup, while a running service or task can still be stopped. See the [registry reference](docs/registry.md).

## Important compatibility warning

**Windows 11 26H2 (build 26300):** an Explorer crash loop can begin after OpenGlass is installed and launched; stopping Glass Platform does not stop it. The OpenGlass [compatibility table](https://github.com/ALTaleX531/OpenGlass/wiki/Compatibility-and-DWM-architectures) marks 26H2 as Stable, but release [v3.0.2.3749](https://github.com/ALTaleX531/OpenGlass/releases/tag/v3.0.2.3749) warns of severe issues on build 26300.9818 and recommends using a GitHub Actions build instead of that installer. Until the fix is included in a release, use OpenGlass on 26H2 only if you accept the risk.

Since November 2026, the installer and GlassSettings arm a DWM crash watchdog. If `dwm.exe` crashes twice within 30 seconds after OpenGlass starts, the watchdog immediately stops OpenGlass and disables its autostart by switching its service and task to **Manual**. You can restore **Automatic** in GlassSettings; the **Enable autostart and launch** button in the notification launches OpenGlass immediately. Quarantine is cleared when a newer OpenGlass version is installed, or manually. The watchdog reduces risk but cannot eliminate it: a second crash may still end the session. Do not install or launch OpenGlass on machines where shell failures are unacceptable.

The platform is **experimental**. It injects into GUI processes, adds CPU and GPU load, and carries no stability guarantee. After stopping it, brief visual artifacts may remain in Explorer or other processes until they repaint. Do not use it on a machine where a shell failure or restart is unacceptable. See [LICENSE](LICENSE) for risks and warranty disclaimers.

## Getting started

- Windows 10 or 11. The primary build and runtime target is x64; x86 is built separately.
- The host requires administrator privileges to start.
- **GlassSettings** is the central place to configure, enable, and stop the platform. The executable is `GlassSettings.exe`.
- **Desktop context menu** provides the same actions: enable, stop, and open GlassSettings. The entry is registered by GlassSettings and is disabled if the task is Disabled or missing.

There is currently no ready-made release; build the platform from source. Installer details are in [GlassSetup/README.md](GlassSetup/README.md). A known Explorer crash during update remains an open defect. The [SecureUxTheme](https://github.com/namazso/SecureUxTheme) switch in GlassSettings only enables or disables IFEO/COM registration. Product removal and leftover ThemeUiProxy files are documented there; migration of GlassUnins to the original ProductCode is still in progress.

## Build

Visual Studio 2022 is required. Place the [gtl](https://github.com/greg7mdp/gtl) library headers in a `gtl` directory at the solution root, next to `GlassProject.sln`. The build reads `phmap.hpp` from `gtl\\phmap.hpp`. This directory is not included in the repository. The `tools` directory is also local and is not published on GitHub.

```bat
msbuild GlassProject.sln /p:Configuration=Debug /p:Platform=x64
```

Output: `Build\\x64\\Debug\\`. If the build reports that a DLL is in use, stop the platform in GlassSettings first.

Installer build, Release x64 → x86 order, rollback, and logs are described in [GlassSetup/README.md](GlassSetup/README.md).

## Code signing

Official Release builds are signed with **`CN=Stanislav K.`**. This is currently a temporary self-signed certificate. SmartScreen and UAC show “Unknown publisher”; the signature verifies authorship and file integrity. For a self-signed certificate, `Status` may be `UnknownError` because the root is untrusted; a matching fingerprint still means the signature is intact.

| | |
|---|---|
| Subject | `CN=Stanislav K.` |
| SHA-1 thumbprint | `A801E5F5F430D6D19164C856F79B8EFD23F83EB8` |
| SHA-256 fingerprint | `1295F4BD2E1E7D710B380ECE573E8C3C021AE1E21C0E77174E5307E68A7DC93D` |
| Public certificate | `Shared/certs/DeveloperCodeSigning.cer` |
| Validity | 2026-11-01 .. 2031-11-01 |
| Builds signed | Builds dated 2026-11-01 and later |

- A fingerprint matching the table means the file is authentic and the signature is intact.
- `HashMismatch` means the file changed after signing.
- `NotSigned` means the file is not from a signed author build.

Do not run files in the latter two cases. Do not install the `.cer` into Trusted Root Certification Authorities. See [docs/signing.md](docs/signing.md) for signed-file coverage, verification commands, and build modes.

## Components

| Module | Role |
|---|---|
| GlassCompat.dll | Host: WinEvent, injection, and shutdown |
| GlassCore.dll | Drawing hooks, themes, and paint dispatcher |
| WndCompat.dll | Subclasses and application windows |
| ExplorerCompat.dll | File Explorer |
| TaskbarCompat.dll | Taskbar |
| UICompat.dll | CoreWindow / Start, search, and notification center |
| GlassSettings.exe | Settings and platform control |
| LogViewer.exe | Development log viewer (Debug only) |
| GlassShellSparse\\GlassShellExt.dll | Desktop context menu (with `GlassShellHost.exe` and the sparse package in `GlassShellSparse\\`) |
| GlassSetup.exe | Platform installer |

## Documentation

The repository provides versioned text and diagrams; the website provides the same material with interactivity and search.

- Technical documentation, 13 sections (13-module architecture, IPC and kernel objects, `ExecuteShutdown` unloading, XAML Islands): [Wiki](https://github.com/musicstashall/GlassPlatform/wiki) with Mermaid diagrams; interactive diagrams, filters, and simulators are on [docs.html](https://glass-platform.ru/docs.html).
- Registry reference: [docs/registry.md](docs/registry.md) on GitHub, with searchable settings on [registry.html](https://glass-platform.ru/registry.html).
- Installation and configuration: [help.html](https://glass-platform.ru/help.html).
- Architecture: [ARCHITECTURE.md](ARCHITECTURE.md).
- Module builds and contributor rules: [AGENTS.md](AGENTS.md), plus the READMEs in `GlassCore/`, `GlassCompat/`, `GlassSettings/`, and other project directories.
- Installer: [GlassSetup/README.md](GlassSetup/README.md).
- Signing: [docs/signing.md](docs/signing.md).

## Related projects

The visual style is partly inspired by [TranslucentFlyouts](https://github.com/ALTaleX531/TranslucentFlyouts). The installer optionally installs two third-party products: [OpenGlass](https://github.com/ALTaleX531/OpenGlass) in the Glass directory and [SecureUxTheme](https://github.com/namazso/SecureUxTheme) for Windows system themes. Glass Platform continues BlackWindowManager. The two are not compatible: `Software\\StanislavKa\\BlackWindowManager` is neither read nor written, and its values are not migrated automatically.
