# GlassSetup — Win32 / C++17

GlassSetup provides the Windows installer and uninstaller for GlassPlatform.
`GlassSetup.exe` and `GlassUnins.exe` are separate x86 (Win32) programs; they share
[`WizardUi`](src/WizardUi/WizardUi.props) and
[`res/slideshow.html`](res/slideshow.html). The shared module hosts WebView2 and
provides common window UI; each executable owns its workflow and native fallback.

> **Testing safety:** Setup and GlassUnins run with administrator privileges. They
do not verify the authenticity of the GlassPlatform payload against trusted
signatures/hash references or prove that installation directories are protected by
ACLs. Use trusted files and verified registered paths. Test real installation and
removal only in an isolated Windows VM with a checkpoint, never on a working
installation.

This README is an entry point, not the full implementation manual. Detailed
procedures live in the linked documents:

| Topic | Guide |
|---|---|
| Build prerequisites, architecture order, output layout | [Build guide](docs/build-guide.md) |
| Language selection, package preparation, Debug demos, install paths | [Setup workflow](docs/setup-workflow.md) |
| DWM crash guard, runtime diagnostics, logs, validation | [Runtime and diagnostics](docs/runtime-diagnostics.md) |
| Product actions and dependencies | [Product-state contract](docs/product-state-contract.md) · [Procedure map](docs/procedure-map.md) |
| Controller handoff, source cache, and Windows acceptance | [Servicing policy](docs/installer-servicing-policy.md) · [Cache/profile contract](docs/cache-profile-maintenance-contract.md) · [Windows acceptance](docs/controller-windows-acceptance.md) |
| OpenGlass and SecureUxTheme | [OpenGlass install](docs/openglass-official-install.md) · [MSI versions](docs/msi-product-versions.md) |
| Symbols and release process | [Platform symbols](docs/platform-symbols.md) · [Release checklist](docs/release-checklist.md) · [Release publication](docs/release-publish.md) |
| Settings shortcut after partial removal | [Shortcut maintenance](docs/settings-shortcut-maintenance.md) |
| UI mockups and preview server | [Mockup catalog](docs/mockups/README.md) |

## Quick build outline

Use Visual Studio 2022 with the C++ v143 toolset, Windows SDK, .NET SDK, WiX, and
restored NuGet packages. Build the full solution in **Release | x64**, then
**Release | x86**. Do not treat an EXE left by an earlier build as evidence of
success. For the exact project order, special x64-only Resources MSI handling,
signing, and Windows release gates, follow the [build guide](docs/build-guide.md)
and [release checklist](docs/release-checklist.md).

A basic Debug Setup build is **Debug | x86**. Debug simulates product operations;
it does not execute real MSI transactions. Use an isolated Windows VM for Release
installation, servicing, removal, and rollback tests.

## Current validation boundary

Portable tests and mock APIs do not prove Windows Installer, ACL, signature,
service/task, reboot, or rollback behavior. Required Windows tests and current
acceptance status are tracked in the [controller Windows acceptance matrix](docs/controller-windows-acceptance.md)
and [release checklist](docs/release-checklist.md). Do not present an untested
scenario as verified.

<a id="сторож-падений-dwm-openglassdwmguard"></a>
The [OpenGlass DWM crash guard](docs/runtime-diagnostics.md#openglass-dwm-crash-guard)
section contains the runtime details previously linked from this README.
