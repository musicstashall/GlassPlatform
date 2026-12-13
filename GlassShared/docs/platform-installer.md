# Glass platform installer: layout and registry

**Related code:** [`GlassSettings/Core/Platform/GlassModulePath.cs`](../../GlassSettings/Core/Platform/GlassModulePath.cs), [`GlassSettings/Core/Platform/PlatformInstallRegistry.cs`](../../GlassSettings/Core/Platform/PlatformInstallRegistry.cs), [`GlassShared/src/GlassModulePath.cpp`](../src/GlassModulePath.cpp)

This document describes the layout and registry keys used by the built MSIs
(`Glass-x64`, `Glass-x86`, `GlassSettings-*`, `OpenGlass-x64`) and the current
module lookup in GlassSettings.

## Disk layout on x64 Windows

The x86 and x64 packages use independent flat directories: binaries of each
architecture are side by side, with **no** `Sys32`/`Sys64` subdirectories.

| Package | Default directory | Contents |
|---|---|---|
| x64 MSI | `%ProgramFiles%\GlassPlatform` | `GlassCompat.dll` and x64 peer DLLs, `DeveloperCodeSigning.cer`/`.txt`; UI under `GlassSettings\`; desktop menu under `GlassShellSparse\` (`GlassShellExt.dll`, `GlassShellHost.exe`, `GlassShellSparse.msix`, manifests) |
| x86 MSI | `%ProgramFiles(x86)%\GlassPlatform` | Same for x86 |

The user can choose a different install path. The actual path is written to
`InstallPath`.

```
Program Files\GlassPlatform          ← x64
Program Files (x86)\GlassPlatform    ← x86
```

On x86 Windows, only the x86 package exists (`%ProgramFiles%\GlassPlatform`).

## Registry: `InstallPath` and Wow6432Node

Key: `Software\GlassPlatform`. The current values are `InstallPathX64` and
`InstallPathX86` (REG_SZ) under **HKLM**, in the view matching the package
architecture (`KEY_WOW64_64KEY` for x64, `KEY_WOW64_32KEY` for x86). This is not
the settings key `Software\StanislavKa\GlassPlatform`.

### Read order (`ReadPlatformInstallPath`, `PlatformInstallRegistry`)

| Priority | Key and value | Log label |
|---|---|---|
| 1 | `HKLM\Software\GlassPlatform\InstallPathX64` / `…\InstallPathX86` (matching architecture view) | `HKLM(64) InstallPathX64` / `HKLM(32) InstallPathX86` |
| 2 | `HKLM\Software\GlassPlatform\InstallPath` — legacy scheme | `HKLM(64) InstallPath` / `HKLM(32) InstallPath` |
| 3 | `HKCU\Software\GlassPlatform\InstallPathX64` / `…\InstallPathX86` | `HKCU InstallPathX64` / `HKCU InstallPathX86` |
| 4 | x86 on x64 Windows only: `HKCU\Software\Wow6432Node\GlassPlatform\InstallPath` | `HKCU Wow6432Node InstallPath` |
| 5 | `HKCU\Software\GlassPlatform\InstallPath` | `HKCU InstallPath` |

Rules:

- The machine key is always checked **before** the user key. The actual key/value
  are logged (`Startup installation roots: …`); no value is silently “fixed”.
- A platform architecture counts as installed when the path is nonempty and
  `<path>\GlassCompat.dll` exists.
- Trailing slashes are normalized.
- An x86 process on x64 Windows reads the 32-bit view (`KEY_WOW64_32KEY`); do not
  manually add `Wow6432Node` to the API path.

### OpenGlass

Check `HKLM\Software\StanislavKa\GlassPlatform\OpenGlassInstallPath`, then the
same path in HKCU, then `HKCU\Software\StanislavKa\OpenGlass\InstallPath`. The
selected source is logged.

Debug and Release module lookup is the same: GlassCompat, LogViewer, and injection
look for peer DLLs **next to their own module** (their own install root), without
using the registry.

## MSI registry writes

There are two platform packages (x86 and x64). Each installs files only for its
own architecture and writes only to its own registry view.

- **x64 package:** Registry component in the 64-bit view (`Win64="yes"`), writing
  `InstallPathX64` and the legacy `InstallPath` for compatibility.
- **x86 package on x64 Windows:** 32-bit MSI with `InstallPathX86` /
  `InstallPath` in the same table; Windows redirects the write to the 32-bit view.
  Do **not** manually duplicate `Wow6432Node` in the Registry table.
- **Uninstall:** each MSI removes only its own values/view and files.
- Verify after installation in `regedit` → `HKLM\Software\GlassPlatform`
  (`InstallPathX64`/`InstallPathX86` in the matching architecture view).

## Scheduled tasks

GlassSettings creates a task when the user enables the toggle on the System page.
The toggle only creates/removes the task; the launch mode (Auto / Manual / Disabled)
is set in the split-button menu on that page. `/TR` is:

- x64: `"%SystemRoot%\System32\rundll32.exe" "<x64 InstallPath>\GlassCompat.dll",Main /start`
- x86: `"%SystemRoot%\SysWOW64\rundll32.exe" "<x86 InstallPath>\GlassCompat.dll",Main /start`

Names: `GlassPlatform.Win32 Autorun Task (x64)` / `(x86)`.

## Platform MSI and GlassSettings MSI

The same `GlassPlatform` directory contains **two** hidden Windows Installer
products:

| MSI | ProductCode | UpgradeCode | ARP |
|---|---|---|---|
| GlassSettings-x64 | `…5074` | `…5040` | `ARPSYSTEMCOMPONENT=1` (hidden) |
| GlassSettings-x86 | `…5075` | `…5050` | Hidden |
| Glass-x64 / x86 | `…5071` / `…5072` | As in wixproj | Visible in Installed Apps |
| OpenGlass-x64 | `…5073` | — | Visible |

GlassSettings MSI installs only the `GlassSettings\` tree (including
`GlassSettings.Native.dll`). Platform MSI installs peer DLLs, `unins000.exe` /
`unins000.dat`, and tasks.

`unins000.dat` (platform x64/x86):

```ini
PRODUCT_CODE={…5071}
SETTINGS_PRODUCT_CODE={…5074}
```

(x86: `5072` / `5075`; OpenGlass has only `PRODUCT_CODE`.)

`GlassUnins` (`/MT`, Common Controls v6) copies itself to
`%WINDIR%\Temp\GlassUnins-<guid>` and runs as
`/fromtemp "<installDir>"`. It stops the platform through `Shared::GlassStop`
(`Reason::Uninstaller`), then uses `/watchGlassModules` and
`MsiConfigureProductExW` with ABSENT for Platform, followed by
`SETTINGS_PRODUCT_CODE`. The running copy and directory are removed when finished;
stale copies are cleaned up on the next launch (`Stale private copies`).

Final WiX output is `Build\GlassSetup\$(Configuration)\$(ProjectName).msi`, next
to Setup, without a separate post-build publishing copy. Intermediate obj/tracking
and project-private BaseOutputPath are under `Cache\$(ProjectName)`; Clean must not
own the shared output directory.

## GlassSettings

- x64 and x86 use separate shortcuts. On x64 Windows, GS x64 is the primary UI.
- On the System page in GS x64, if x86 is **not** installed, the “Glass x86
  Platform” section is disabled and its toggle is OFF. If installed, GS x64 manages
  x86 modules and can create its task.
- For development without the installer, run **the matching architecture of GS**
  from `Build\x64\{Config}\` / `Build\Win32\{Config}\`. Cross-architecture
  development from GS x64 is unsupported (no Wow6432Node registration).

## GlassShellExt

Registered with the x64 package. It manages **tasks only** (start/stop through Task
Scheduler); it does not resolve `GlassCompat.dll` paths. The shell menu does not
run or enable a Disabled task; the item is blocked. Only the installer explicitly
enables a disabled task. `GlassSettings.exe` searches from its own directory to
`<root>\GlassShellSparse\` one level up from `<root>\GlassSettings\` for the
“Settings” item. On Windows 11 without a trusted developer certificate, the
classic menu item is registered (under “Show more options”). See
[GlassShellExt/README.md](../../GlassShellExt/README.md) for details.
