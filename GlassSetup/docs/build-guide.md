# Building GlassSetup

This guide summarizes the local build layout. It does not replace the
[release checklist](release-checklist.md) or Windows acceptance.

## Prerequisites

- Visual Studio 2022 with the C++ v143 toolset and Windows SDK;
- .NET SDK, WiX Toolset SDK, HeatWave Community Edition for WiX project support
  in the Visual Studio UI, and restored NuGet packages;
- the `GlassProject.sln` solution and its checked-in `global.json` / `nuget.config`.

Do not migrate the SDK-style WiX projects as WiX v3 projects and do not add a
`PackageReference` for `WixToolset.Sdk` itself. Command-line MSBuild does not
require the HeatWave Visual Studio extension.

## Release build order

Build the complete solution in this order:

1. **Release | x64**
2. **Release | x86**

The x64 pass produces x64 components, `GlassSettings.Native.dll`, the uninstaller,
and x64 MSI packages. The x86 pass produces the x86 MSI packages and
`Build\GlassSetup\Release\GlassSetup.exe`. The Setup and GlassUnins C++ projects
are Win32; the solution maps the x86 configuration to that platform. Setup embeds
the current `Build\GlassUnins\Release\GlassUnins.exe`, not MSI packages or the
Native DLL. Build helpers before GlassUnins and build GlassUnins before Setup.

For a focused Setup Release rebuild after required dependencies already exist:

```bat
msbuild GlassProject.sln /t:"GlassShared;GlassUnins;GlassSetup" /p:Configuration=Release /p:Platform=x86 /m:1
```

Do not use this focused command as a substitute for the full x64 → x86 build when
required outputs are missing. An x86 Setup build without the x64 pass may lack
required resources. `Release | Any CPU` is not a full installer build. Do not
change project architecture mappings to bypass the two-pass sequence.

## MSI and payload layout

The MSI files and symbol archives are external to `GlassSetup.exe`. Final WiX
outputs are written straight to `Build\GlassSetup\Release\`:

- `Glass-x64.msi`, `Glass-x86.msi`;
- `GlassSettings-x64.msi`, `GlassSettings-x86.msi`;
- `GlassSymbols-x64.zip`, `GlassSymbols-x86.zip` (RSDS-verified native PDBs).

There is no first-party OpenGlass MSI, OpenGlass Resources MSI, or GlassSymbols
MSI. OpenGlass uses its official upstream EXE; SecureUxTheme uses its official
upstream MSI. OpenGlass visual resources (`Resources/`) are delivered online by
`GlassSettings` on demand, and `GlassSetup` automatically retires legacy
`OpenGlassResources-x64.msi` (`{6D6046DB-6B28-4F2C-8A7D-EB6CF13CBBD9}`) and
`GlassSymbols-x64/x86.msi` installations during any committed plan.

WiX intermediate state is isolated under `Cache\<project>`. Payload staging is
under `Build\SetupPayload\...`; neither staging nor harvest changes the final MSI
output path. Setup does not embed MSI or Native payloads in RC resources. The
GlassUnins executable is embedded. Do not manually repair bundle manifests or
build counters after a failed build.

The MSIs are not a single product-version unit. Setup FileVersion, MSI
ProductVersions, and GlassSettings application FileVersions have distinct roles;
see the [version contract](msi-product-versions.md).

## Signing and compact shell integration

Release signing is configured through `Shared/GlassSign.targets`, imported by
`Directory.Build.targets`. It signs PE project outputs after Build, the published
`GlassSettings.exe` after Publish, every MSI after Build, and `GlassSetup.exe`
after the built GlassUnins executable is embedded. A contributor build without the
author key can produce an unsigned bundle with the configured warning; when the
author key is present, signing failures fail the build. Modes include
`GlassSign=Local|Require|Skip`; Debug uses Skip. Offline signing can use
`GlassSignNoTimestamp=true`. The signing thumbprint is configured by
`GlassSignThumbprint`.

After creating or changing a signing key, rebuild both Release phases (x64, then
x86); an incremental build does not re-sign unchanged outputs. Before publication,
run `Shared/scripts/Test-GlassSignatures.ps1`. See [signing documentation](../../docs/signing.md)
for the user-facing trust contract. Authenticode signing of PE/MSI is separate
from signing the sparse shell MSIX.

The compact Windows 11 shell menu uses files under `GlassShellSparse\` and the same
developer signing certificate as other PE outputs. Importing that signer into
TrustedPeople requires a separate explicit user choice. The controller's
self-signed trust exception does not imply shell-certificate trust. The detailed
registration policy and fallback behavior are maintained in
[GlassShellExt documentation](../../GlassShellExt/README.md).

## Debug build

For a standalone Debug Setup build from a Developer Command Prompt:

```bat
msbuild GlassProject.sln /t:GlassSetup /p:Configuration=Debug /p:Platform=x86
```

Output: `Build\GlassSetup\Debug\GlassSetup.exe`; intermediates:
`Cache\GlassSetup\Win32\Debug\`. Debug is a simulation and does not validate a
Release MSI transaction. See [Setup workflow](setup-workflow.md) for the native
preview switches.

## Build verification

Compare timestamps/versions and contents across `Build\x64\Release`,
`Build\x86\Release`, the MSI outputs, Setup, and generated bundle manifests. The
presence of an MSI or a successful Native protocol check alone does not prove that
the complete payload is fresh. Preserve matching PDBs when saving binaries for a
crash investigation. On the first build error, retain the complete Visual Studio
Build output and stop; do not use an old EXE as a success signal.
