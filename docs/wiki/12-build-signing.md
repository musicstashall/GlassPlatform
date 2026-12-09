# 12 · Build, five installer MSI packages, and code signing

`GlassSetup` packages the system as five modular MSI installers under one Bootstrapper, verifies the code-signing certificate (`CN=Stanislav K.`), and avoids conflicts when replacing in-memory x86/x64 binaries.

| Installer component | Contents | Deployment notes |
|---|---|---|
| `01 · GlassCore.msi` | `GlassCompat`, `GlassCore`, `WndCompat`, Win11 IXDE DLLs (x64 + x86) | Required; signals active injections through `GlassStop` before replacement |
| `02 · GlassHost64.msi` | 64-bit `Rundll32` host + autorun task | Main hook channel for 64-bit processes |
| `03 · GlassHost32.msi` | 32-bit host for WOW64 applications | Supports 32-bit Win32 programs |
| `04 · GlassSettings.msi` | .NET 8 / WinUI 3 app + `LogViewer` | Start menu shortcut and `.glassbackup` association |
| `05 · GlassShellExt.msi` | Explorer COM extension + `GlassShellSparse` | Optional; MSIX Sparse Identity for Windows 11 menus |

## Signing

All binaries are signed with the Code Signing certificate `CN=Stanislav K.` (currently self-signed; migration to SignPath in CI is planned).

| | |
|---|---|
| Subject | `CN=Stanislav K.` |
| SHA-1 thumbprint | `A801E5F5F430D6D19164C856F79B8EFD23F83EB8` |
| SHA-256 fingerprint | `1295F4BD2E1E7D710B380ECE573E8C3C021AE1E21C0E77174E5307E68A7DC93D` |
| Public certificate | `Shared/certs/DeveloperCodeSigning.cer` |
| Validity | 2026-11-01 .. 2031-11-01 |

For a self-signed certificate, SmartScreen and UAC show “Unknown publisher”. The signature verifies authorship and file integrity, not publisher reputation.

## Further details

| Document | Location | Link |
|---|---|---|
| Full signing coverage, fingerprints, signing points in the build | **GitHub only** (no corresponding website page) | [`docs/signing.md`](https://github.com/musicstashall/GlassPlatform/blob/master/docs/signing.md) |
| Build from the solution root (x64 Debug → `Build\\x64\\Debug\\`) | GitHub | [`contributing/build.md`](https://github.com/musicstashall/GlassPlatform/blob/master/contributing/build.md) |
| Publishing the bundle and individual MSIs | GitHub | [`GlassSetup/docs/release-publish.md`](https://github.com/musicstashall/GlassPlatform/blob/master/GlassSetup/docs/release-publish.md) |

Source: [docs.html · section 12](https://glass-platform.ru/docs.html) · ← [11](11-tools) · → [13](13-openglass-textures)
