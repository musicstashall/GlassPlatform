# Product versions: MSI versions are separate from the Setup controller version

## Setup's own version

Setup self-update uses the numeric EXE **FileVersion** from `VS_FIXEDFILEINFO`.
The catalog's `setup` and `setupPackage.version` fields refer specifically to this
version, not the bundle ProductVersion or `products[].version`. After download, the
EXE FileVersion is checked against the catalog; selection of the immutable
controller and the no-downgrade rule use the same FileVersion. Signature,
expected publisher, hash, and startup ACK protocol are checked independently of
version.

`New-ReleaseCatalog.ps1 -IncludeSetup` reads FileMajorPart/FileMinorPart/
FileBuildPart/FilePrivatePart from the finished EXE. When publishing a changed
Setup, its FileVersion must increase. Recreate an old `version.json` that has
ProductVersion in the Setup fields; do not replace the version without recalculating
the SHA-256/size. The `glass` → Setup fallback has been removed: the platform
version is not the controller version.

Previously released EXEs continue to use their old comparison code; switching may
require directly launching the new EXE from the release.

Setup ProductVersion remains in use for existing bundle/preflight display and EULA
identity; this change does not alter their semantics. MSI versions are independent.

## GlassSettings version

The application and both Settings MSIs use the shared bundle source:
`GlassProductVersion` and the session number. There is no separate
`GlassSettingsVersion`. EXE ProductVersion is `GlassBundleVersion`. FileVersion
retains the per-project build counter prefixed by `GlassProductVersion`. Native is
not the source of the application version.

`ProductVersions.props` leaves Settings versions empty, so the MSI uses the same
formula as the platform: base triplet plus bundle number. Explicitly overriding
`GlassSettings64MsiVersion` or `GlassSettings32MsiVersion` is allowed only when
its numeric value matches the ProductVersion of the EXE being packaged.
`Assert-SettingsVersion.ps1` compares that EXE with the MSI ProductVersion before
harvest. A mismatch, missing EXE, or stale EXE stops packaging. The DLL is
optional: single-file publish is supported. Neither the application nor Native is
run. This check does not replace runtime trust/receipt/identity validation.

The release catalog reads each MSI's ProductVersion. Recompiling within the same
bundle session does not change that version. A new bundle number changes it along
with the platform version.

The installer compares installed/candidate Settings MSIs to choose an operation.
Settings cards display the application's own FileVersion: Installed comes from the
registered EXE for each architecture; target/attached comes from the File.Version
of `GlassSettings.exe` in the corresponding verified MSI; server comes from the
catalog's `payloadVersion`. x64 and x86 FileVersions may differ even when the MSI
version is shared. Unknown is shown as a dash, not as the MSI, platform, or Native
version. `New-ReleaseCatalog.ps1` extracts `payloadVersion` from the MSI File
table. Recreate the catalog after this change; the MSI does not need to be rebuilt
just to display the value. There is no separate `GlassSettingsVersion`.

## Source of truth

- **Installed:** `MsiGetProductInfoW(ProductCode, INSTALLPROPERTY_VERSIONSTRING)`
  for the specific product/architecture. Not `GlassCore.dll`, `OpenGlass.dll`, the
  Setup EXE version, or the shared `GLASSBUNDLEVERSION`.
- **Available local package:** the MSI `Property` table's `ProductVersion`, read
  through `MsiOpenDatabaseW(..., MSIDBOPEN_READONLY)`. Discovery checks ProductCode,
  UpgradeCode, architecture, absence of reparse points/hard links, and trust (MSI
  Authenticode with the Setup-pinned publisher or a release hash). The file is held
  against writes/deletion during inspection.
- **Release offer:** the version of an individual asset in the catalog generated
  by `New-ReleaseCatalog.ps1` from the MSIs themselves. This is offer metadata,
  **not** proof that not-yet-downloaded bytes were verified. Before execution, the
  downloaded file's identity/architecture/version and hash are checked. A release
  tag version does not replace MSI ProductVersion.
- Unknown versions display `—`. Do not substitute a shared version/zero or treat a
  read error as proof that a product is older. For original SUT, the installed
  version comes from its single vendor MSI registration. For available SUT, the
  primary value is the actual ProductVersion of the verified neighboring MSI. The
  GitHub release tag is shown separately; without a local MSI, a numeric tag is
  presented explicitly as a “release” offer, not as a verified MSI ProductVersion.
  A nonnumeric tag is not converted into a numeric product version.

`Describe` and `Prepare` use the same read-only discovery and candidate selection.
Checking inspects missing products too, but does not create a workspace, copy or
download MSIs, publish cache, or install anything. Catalog metadata may still be
downloaded. `Prepare` rechecks a private working copy after explicit Apply;
Checking results do not authorize execution.

Comparison is numeric, not lexical: `1.10.0 > 1.9.0`; `1.2.3 == 1.2.3.0`.
Major version 0 is supported. Unknown/invalid values are not treated as zero for
comparison. Execute plan still rechecks and prohibits downgrade of each changed
product relative to its verified installed MSI. The global preflight comparison
between the Setup EXE and the highest platform-DLL version has been removed: an
older controller does not mean the selected MSI is older than another product
being kept. Allowed-root and Native-compatibility checks remain.

Installed shows the installed MSI; Available shows the selected available MSI
(which may appear as `current → new` for an update). A damaged installation remains
red even if an update is also available. Apply remains an explicit choice.

## Assigning different MSI versions at build time

Previously, all five of our MSIs received one base triplet and bundle number. If
the actual ProductVersions are identical, displaying identical values in the UI is
correct; do not invent different versions based on product names.

`GlassSetup/msi/ProductVersions.props` is added to the MSI projects and allows a
full numeric ProductVersion to be set separately for each package:

| MSI | Property |
|---|---|
| Glass-x64.msi | `GlassPlatform64MsiVersion` |
| Glass-x86.msi | `GlassPlatform32MsiVersion` |
| GlassSettings-x64.msi | `GlassSettings64MsiVersion` |
| GlassSettings-x86.msi | `GlassSettings32MsiVersion` |
| OpenGlass-x64.msi | `GlassOpenGlassMsiVersion` |

For example, set
`<GlassSettings64MsiVersion>2.1.0</GlassSettings64MsiVersion>` in this props file.
Same-named global MSBuild properties are also allowed. An empty value retains the
previous bundle base/build policy; arbitrary new versions are not assigned to
existing releases automatically. `GLASSBUNDLEVERSION` and PE versions are not
overridden. After changing a version, rebuild the MSI, sign it, and update the
release catalog.

**Windows Installer limitation:** MSI upgrade tables use only the first three
ProductVersion fields and ignore the fourth. Our controller also compares the
fourth field for compatibility with already released bundle-build packages. For an
independent release that must be distinguished by MSI itself, increase one of the
first three fields rather than relying only on the fourth.

## Validation

Portable API seams/production functions and the production DOM check five distinct
versions, legacy/unknown registrations, ambiguous SUT, numeric comparison, no PE
version substitution, local discovery without package downloads or workspace, and
Available vs Installed. These are not an MSVC/WiX build, Windows Installer, or real
WebView2 execution. Windows acceptance should cover a bundle with five distinct
ProductVersions, offline local packages, mixed install with a newer product being
kept, downgrade of a selected MSI, a healthy/damaged product with a newer MSI, and
original SUT.

## SecureUxTheme: local package and GitHub release

`GlassSecureUxPackage::Describe` first looks for the official native MSI using the
offline v4 hash, then reads latest release metadata. If local v4 is absent, a local
candidate with hash/size from verified release metadata is allowed. Identity,
architecture, and numeric ProductVersion (3–4 components) are read from the MSI.
The local file is held against writes/deletion during hash/metadata validation.
Checking performs no MSI downloads, working copies, cache publication, or installs.
GitHub metadata is also requested when a local package is found, to display the
release separately; network unavailability does not discard a verified offline
offer.

Order: `packages/<canonical native name>` next to the EXE, then the canonical name
next to the EXE without `packages`, then the canonical name in the protected
maintenance cache `Current`. For x64 this is `SecureUxTheme_x64.msi`; the shared
alias `SecureUxTheme.msi` is not added. `Prepare` uses the same selection, creates
a protected snapshot, and revalidates it before execution.

The HTML card displays the local MSI and release independently, including when
installation is planned. The native fallback labels the version source `MSI` or
“release” when SUT is unavailable; for installed SUT it shows the registration
version, not the available offer. Windows/DPI visual validation of this fallback
is still needed.

Tests: `secure_ux_offer_mock.py` runs actual Describe/discovery/Prepare with
mocked Windows/hash/MSI APIs; `run_secure_ux_release_tests.py` checks the parser and
release version; production DOM and Chromium check priority and labels. These are
not Windows integration tests or validation of real Authenticode/MSI APIs.
