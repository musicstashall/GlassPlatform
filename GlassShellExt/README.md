# GlassShellExt

**Related code:** `GlassShellExt/`, `GlassSettings/Native/ShellExtensionOps.cpp`

**GlassShellExt** (`GlassShellExt\`) provides a context menu on the empty desktop
background. Explorer loads `GlassShellExt.dll` through COM when the menu is opened.

Layout: `GlassShellExt.dll`, `GlassShellHost.exe`, `GlassShellSparse.msix`,
`AppxManifest*.xml`, and `Assets\` are in the platform's **`GlassShellSparse\`**
subdirectory, both in build output
(`Build\<arch>\<cfg>\GlassShellSparse\`, the OutDir of both projects) and after
installation (`<root>\GlassShellSparse\`). This is also the sparse package's
ExternalLocation. Paths must come from
`GlassShared\include\GlassShellMenuConstants.h`
(`kSparsePackageSubdir`, `kShellExtRelativePath`, `kShellHostRelativePath`).
`GlassSettings.exe` is located relative to the DLL at
`<parent of DLL directory>\GlassSettings\` (`DesktopShellActions.cpp`).

## Registration by OS

| OS | Method | Menu | HKCU `ContextMenuHandlers` |
|---|---|---|---|
| **Windows 11** (build ≥ 22000), developer certificate trusted | Sparse package `GlassProject.GlassShellMenu_83517z3ecdax2` (`RegisterSparsePackageQuiet`, `AppxManifest.xml`, ExternalLocation `<root>\GlassShellSparse\`) | `IExplorerCommand` (compact menu) | **Must not exist** (after sparse registration succeeds, `RemoveClassicAfterSparseSuccess` removes classic registration via `regsvr32 /u /s`) |
| **Windows 11**, certificate **not trusted** (sparse registration fails with `0x800B0109`) | Classic fallback: `regsvr32 /s GlassShellExt.dll` → `DllRegisterServer` (`RegisterClassicViaRegsvr32`), `GlassSettings_GetShellMenuModeV1() == 1` | `IContextMenu` under “Show more options” (Shift+F10) | **Standard scheme** — written only by `DllRegisterServer` |
| **Windows 10** (build < 22000) | `regsvr32 /s GlassShellExt.dll` → `DllRegisterServer` | `IContextMenu` (`DesktopBackground`) | **Standard scheme** — shell binding to CLSID `{A91C9F80-7E4B-4D8A-9C16-F304E8B2D601}` |

**Required rule.** The classic Win32 menu is created and removed **only by the
DLL itself** — `DllRegisterServer`/`DllUnregisterServer` in `GlassShellExt.dll`,
called through `regsvr32 /s` and `regsvr32 /u /s` (`ShellExtensionOps.cpp`:
`RegisterClassicViaRegsvr32`/`UnregisterClassicViaRegsvr32`; on Windows 10,
`RunRegsvr32`). Neither GlassSettings.Native, Setup, nor GlassUnins may manually
write `HKCU\Software\Classes\...\DesktopBackground\shellex\ContextMenuHandlers\...`,
`CLSID\...\InprocServer32`, or similar keys. Suggestions to “add a menu item by
writing a `shellex` entry” are rejected without further discussion. Sparse
(compact) and classic registrations are mutually exclusive: after successful
sparse registration, classic registration is removed; with fallback, sparse
registration is absent. Verification: `GlassSetup\tests\verify_resources.py`.

On Windows 11, `DllRegisterServer` writes the same classic keys as on Windows 10
(compact-menu declarations exist only in the sparse package manifest:
`com:ComServer`, `FileExplorerContextMenus`; the DLL does not write
`ExplorerCommandHandler` under HKCU, which would duplicate entries). Windows 10
has no compact XAML menu and does not use sparse registration.

Orchestration: `GlassSettings/Native/ShellExtensionOps.cpp` (the `build >= 22000`
branch): try sparse, then on failure (except external-location conflict
`0x47504346`) use classic fallback through `regsvr32`. UI state comes from
`GlassSettings_GetShellMenuModeV1` (0 none / 1 classic / 2 compact) and
`GlassSettings_GetShellSignerTrustV1`
(`ShellSparsePackage::QuerySparseSignerTrust`: read-only check whether the MSIX
signer is in CurrentUser/LocalMachine Trusted People). The installer helper
returns `0x47504C00|reason` when using fallback.

## Developer certificate (Trusted People)

The only place that installs the developer certificate into a store is
`ShellSparsePackage::TrustSparseSigner` (`LocalMachine\TrustedPeople`,
`CertAddCertificateContextToStore`; the Subject must match `kSparsePublisher`).
The certificate is taken from the signature of the installed
`GlassShellSparse.msix`; no certificate is created or exported. This is called
**only after the user explicitly chooses it**:

- **Setup** (Windows 11 x64, when the signer of the user's own `GlassSetup.exe` is
  not yet trusted): a separate “Developer certificate” page explains what it is,
  why it is needed, the Subject/fingerprint/expiry/store, and offers two choices
  (install is selected by default). After files are installed, Setup runs
  `rundll32 GlassSettings.Native.dll,GlassSettings_ShellSignerTrustSetupV1W /installroot "<root>"`.
  On error, code `0x47535400|result` produces a note on the final page without
  rollback, then menu registration proceeds. If the user declines, the classic
  menu is used and a note links to `DeveloperCodeSigning.cer`/`.txt`. EULA
  section 5 describes the certificate and the right to decline.
- **GlassSettings** (System page, notification when `Untrusted`): the link
  “Install developer certificate and enable compact menu” calls
  `GlassSettings_TrustShellSignerV1` in-process (the process is elevated), then
  re-registers the item (sparse, with classic registration removed). When
  `Trusted` + classic, the link “Switch to compact menu” is shown.
- **GlassUnins never removes the certificate**. Removal is manual only
  (`certlm.msc` → Trusted People); this is documented in the EULA and
  `DeveloperCodeSigning.txt`.

## Compact menu (Windows 11)

One root verb (toggle CLSID `{6D4E18F4-...}`) with `ECF_HASSUBCOMMANDS`; nested
“start/stop” and “settings” items are provided through `EnumSubCommands`
(config class `{8B219A33-...}`). Icons are in `GlassShellExt\Resources\`
(`app.ico`, `pt.ico`, `st.ico`); `GetIcon` returns
`"<path_to_GlassShellExt.dll>,-<id>"`. Strings are in
`GlassShellExt\resource.rc` (en/ru/de/fr/zh).

## Sparse package

`Application@Executable` is `GlassShellHost.exe` (package host, external location);
COM/menu implementation is `GlassShellExt.dll`. Deploy/detect/unregister are
handled by `GlassSettings::ShellSparsePackage` (WinRT `AddPackageByUriAsync` with
MSIX + `ExternalLocationUri`, fallback `RegisterPackageByUriAsync` using the loose
manifest / `RemovePackageAsync`).

Identity: `Identity@Publisher` = `CN=Stanislav K.` = the Subject of the developer
certificate (`Shared\certs\DeveloperCodeSigning.cer`, pinned in
`Shared/GlassSign.targets`), as required by MSIX. Family:
`GlassProject.GlassShellMenu_83517z3ecdax2` (13 characters = Crockford base32 of
the first 8 bytes of SHA-256 over Publisher in UTF-16LE; verified by
`GlassSetup\tests\sparse_identity_mock.py`, and on Windows with
`Get-AppxPackage GlassProject.GlassShellMenu`). Build: `Package\BuildSparsePackage.ps1`
(PostBuild) builds `GlassShellSparse.msix` using only `makeappx.exe`. Signing uses
shared `GlassSignPaths` (`GlassShellExtSignPaths` in `.vcxproj`), so without the
author's key the MSIX remains unsigned (contributor builds use classic fallback
on Windows 11). The build does not use `New-SelfSignedCertificate` or
`TrustedPeople`. Changing the certificate requires changing Publisher and the
package family; existing registrations are not migrated.

## Starting and stopping the platform

“Enable/Stop platform” menu items control **scheduled tasks only**
(`GlassPlatformTask::StartPlatform` / `SignalPlatformStop`). GlassShellExt does
**not** resolve `GlassCompat.dll` paths or launch `rundll32` directly. If no task
exists, the item is disabled. Tasks can be created only from GlassSettings (after
the corresponding architecture is installed).

Starting does not enable a disabled task: `StartPlatform` is called without
`enableIfDisabled`, so the item is disabled in “Disabled” mode
(`IsPlatformToggleMenuEnabled`: Idle + `AutorunUiState::Disabled`). Start is
available only from `Ready` (including “Manual”, where triggers are removed but
the task is enabled). Stopping a running task is available in any mode. The
OpenGlass item is visible only when the platform is running (x64 on x64 Windows)
and disabled in `Disabled` / `NoTask` states; start is available only in `Ready`,
stop only in `Running`.

## Launching GlassSettings from the menu

Both paths (`IExplorerCommand` / `IContextMenu`) call `LaunchGlassSettings` in
`DesktopShellActions.cpp`. Before launching, `TryActivateExistingGlassSettings`
checks for a top-level `GlassSettings.exe` HWND (EnumWindows: visible / iconic /
hidden fallback, without owner/tool window) or mutex
`GlassSettings.Instance.Mutex.x64` / `.x86` (as in `SingleInstance.cs`). If found,
it avoids starting another process (and the extra UAC prompt caused by
`requireAdministrator`): `AllowSetForegroundWindow` +
`PostMessage(WM_GLASS_SETTINGS_ACTIVATE)` → in-process MainWindow performs
`OverlappedPresenter.Restore` / `AppWindow.Show` / `Activate`. GS allows this
message through `ChangeWindowMessageFilterEx` (UIPI: medium-integrity Explorer →
elevated GS would otherwise make `PostMessage` return FALSE). External Win32
`ShowWindow` is often a no-op for WinUI AppWindow, so it is only a fallback.

To start a new instance, the code uses `explorer.exe` as a trampoline: direct
`ShellExecute` on `GlassSettings.exe` from the sparse package inherits the
`GlassShellMenu` identity and breaks WinUI; `explorer.exe "…\GlassSettings.exe"`
starts it unpackaged (as when launched from LogViewer). Diagnostics:
`%LOCALAPPDATA%\GlassPlatform\Logs\GlassShellExt-launch.log` (the only
user-local platform directory is `GlassPlatform`; `GlassProject` is not created
under AppData).
