# Platform module symbols

## Implementation status

Separate per-machine MSIs, `GlassSymbols-x64.msi` and `GlassSymbols-x86.msi`,
incremental packaging, PDB matching checks, and GlassSetup integration are
implemented. Symbols in the Available panel are selectable **manually only**: off
by default, optional, and not recommended for a new installation. For symbols
already installed, only an update is recommended when a newer version is available.
A damaged state does not itself recommend adding symbols; manual repair remains
available.

Setup uses separate plan rows, MSI identity/context/UpgradeCode validation, the
catalog, and protected sources. Older catalogs without symbols continue to be
read; downloading symbols requires a new catalog or a verified local MSI. Full
Windows VM validation of install, update, cancellation, and rollback remains a
separate step; portable/DOM tests do not replace it.

Neither OpenGlass nor SecureUxTheme is included or modified. Symbols for these
third-party products are not packaged with the platform.

## Contents

For each architecture, only linker PDBs for these modules are packaged:

- GlassCompat, GlassCore, WndCompat;
- ExplorerCompat, TaskbarCompat, UICompat;
- GlassShellSparse/GlassShellExt and GlassShellSparse/GlassShellHost.

GlassShared is a static library; its compiler PDB is not shipped separately.
GlassSettings, GlassSetup, GlassUnins, LogViewer, and third-party components are
not included. There are no `*.pdb` wildcards or collection of `vc143.pdb` files
from intermediate directories.

Release compilation of these eight projects explicitly uses `/Zi`; linking uses
`/DEBUG:FULL` and places PDBs next to the DLL/EXE. This avoids making the new full
PDB dependent on compiler OBJ/PDB files on the developer's machine. Old symbols
must not be released solely because their version number matches.

## Build and incremental behavior

The MSIs are added to `GlassProject.sln` under the MSI folder. The x64 package is
built only in Release|x64, and x86 only in Release|x86, after the corresponding
Platform MSI (all its dependencies have completed by then). The symbols project
does not invoke compilation/linking of modules through nested MSBuild.

Before packaging, `Stage-PlatformSymbols.ps1`:

1. Requires all eight DLL/EXE files and their PDBs; checks PE architecture.
2. Reads CodeView RSDS from the PE and the MSF 7 info stream from the PDB; matches
   GUID, Age, and PDB name. Missing, truncated, or mismatched files are errors,
   not skipped.
3. Computes SHA-256 for PDBs and binaries; accounts for contents, architecture,
   package version, scripts, packaging configuration, and signing.
4. Compares the fingerprint with the last successful package and checks the final
   MSI, harvest, and staged PDBs remain intact.
5. If everything is unchanged, skips the SDK build/copy chain. This matters: do
   not overwrite an already signed file with an old unsigned intermediate MSI and
   change its signature on every Build.
6. On change, creates a clean staging area, preserves directory structure, checks
   hashes of copied files, and rechecks that binaries remain unchanged. Removes
   stale final/intermediate MSIs so they cannot be mistaken for new outputs if
   subsequent packaging fails.
7. After a successful build and signing step, saves the new fingerprint and MSI
   SHA-256. A build/signing failure does not mark the package current.

`Rebuild` unconditionally resets the result; `Clean` removes only its own state and
staging. A missing/changed final MSI also triggers packaging. Input modification
times alone are not a criterion.

Outputs: `Build/GlassSetup/Release/GlassSymbols-{x64,x86}.msi`.
Intermediate results are in `Cache/GlassSymbols-*`, payload in
`Build/SetupPayload/GlassSymbols-*`. These directories are not committed.

## Package installation and servicing boundaries

The MSIs own only their PDBs, not DLL/EXE files or platform settings. Their
ProductCodes and UpgradeCodes are independent of the Platform MSIs. They can be
removed separately through Windows Installer without removing the platform.

The default path is GlassPlatform under Program Files for the corresponding
architecture; if `InstallPathX64`/`InstallPathX86` exists in the matching HKLM view,
it is read from the platform registration. `INSTALLDIR` passed when launching the
MSI takes precedence over the registered value. PDBs are placed next to their
corresponding binaries, including under `GlassShellSparse`.

A platform update does not install or update symbols without the user's choice. A
recommendation for an installed package is not consent to install it. Dump analysis
requires the exact matching DLL/EXE and PDB pair, not merely the same product
version. Full PDBs contain internal names and build-machine paths.

An operation on symbols alone does not expand platform shutdown/scanning. Its file
snapshot is limited to the eight explicitly listed PDBs, including
GlassShellSparse; it does not copy or restore DLL/EXE files. MSI registration and
the source package are included in the shared rollback.
In “Installed apps”, “Modify” opens trusted Setup, while “Uninstall” invokes
Windows Installer only for the corresponding Symbols MSI—not GlassUnins.
Remaining symbols keep the shared servicing controller after platform removal.

ProductCode: x64 `{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5078}`,
x86 `{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5079}`.
UpgradeCode: x64 `{9B25EDB6-09AE-48C1-AB39-ED8EB9CCB0A1}`,
x86 `{A9267E94-E60C-4537-B658-5A13E37DA8BE}`.

Bundle publication requires both Symbols MSIs, adds `symbols64`/`symbols32` to
the catalog, and checks their version matches the other platform products.
Publishing individual packages supports these two IDs. The script does not
rebuild packages or overwrite existing releases.

## Tests

On any machine with Python 3 (structure/wiring checks, not proof of Windows
behavior):

```text
python GlassSetup/tests/platform_symbols_contract_test.py
```

In Windows PowerShell 5.1 (real C# reader, synthetic PE/PDB, staging, GUID/Age/
architecture, corruption, immutability, changed PDB, Force, new version, removal of
stale staged files, and refusal when a PDB is missing):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\GlassSetup\tests\platform_symbols_tests.ps1
```

This test does not build or install the MSI. Separate Windows acceptance is
required: Release x64 → x86; repeat Build without changing MSI hash; relink one
module; Rebuild; missing/substituted PDB; signing failure; install/update/removal
in a VM with checks of paths, MSI contents, and binary preservation.

Additional Setup acceptance in a Windows VM: with no symbols installed, they are
visible in Available, unchecked, and not recommended; for old symbols, an update
is offered; current/damaged symbols require manual selection only. Test x64/x86
separately, local and downloaded sources, selection alongside the platform, MSI
failure/cancellation, and rollback of PDBs without restarting/overwriting the
retained platform. Uninstall each Symbols MSI independently; compare DLL/EXE hashes
and task state before/after. Remove the platform while keeping symbols, then open
their servicing flow and remove the final package.

Additional portable checks:

```text
python3 GlassSetup/tests/run_product_plan_tests.py
python3 GlassSetup/tests/run_package_catalog_tests.py
python3 GlassSetup/tests/publish_bundle_contract_test.py
python3 GlassSetup/tests/run_mocks.py
node GlassSetup/tests/component_recommendations_dom_test.cjs
node GlassSetup/tests/retry_icon_dom_test.cjs
```

DOM tests require `jsdom`. The full mock suite includes tests for other components;
successful local checks do not replace the MSVC/WiX build and Windows acceptance.
