# Manual installer release checklist

Current contents after installer-stage PR #8. This is a list of actions, not a
report that they passed. Record Windows results separately with commit/build,
Windows and product versions, and Setup/MSI/Inno logs. Do not publish old MSIs with
a new catalog.

## 1. Build and contents

- [ ] Record commit, bundle version, and version of each MSI/Setup. Resolve ambiguity
      from old artifacts: an EXE from a previous build does not indicate success.
- [ ] Build required Release Native/platform/Settings x64 and x86, shell DLL/host/MSIX.
      Use dependencies and commands from the [README](../README.md). Stop at the
      first error.
- [ ] After building the helpers for both architectures, build GlassUnins and then
      GlassSetup (C++ projects Release|Win32, solution-target mapping x86). Package
      the current Unins.
- [ ] In `Build/GlassSetup/Release`: `GlassSetup.exe`, `Glass-x64.msi`,
      `Glass-x86.msi`, `GlassSettings-x64.msi`, `GlassSettings-x86.msi`,
      `GlassSymbols-x64.zip`, `GlassSymbols-x86.zip`.
      There is no custom OpenGlass MSI, `OpenGlassResources-x64.msi`, or
      `GlassSymbols-x64/x86.msi` anymore; visual resources live in `Resources/`
      with `Resources/catalog.json`. Verified full PDBs for the 6 platform modules
      plus `GlassSettings.Native.dll` are packaged into `GlassSymbols-{x64,x86}.zip`,
      indexed in `version.json` under `symbols.{x64,x86}`, and fetched on demand into
      `%SystemDrive%\Symbols` during crash-dump analysis (with offline developer
      resolution available via `contributing/tools/Resolve-CrashReport.ps1` on
      Windows and `contributing/tools/resolve_crash_report.py` cross-platform).
- [ ] OG is the separate official `OpenGlassSetup.Signed.exe` from the upstream
      release; SUT is a separate official upstream MSI. Do not re-sign or include
      them in the first-party product catalog. VC++/WebView2 prerequisites use
      separate sources.

## 2. Signing and portable regression checks

- [ ] Sign current first-party PEs, Unins, Setup, shell MSIX, and all first-party
      MSIs (`Glass-x64/x86`, `GlassSettings-x64/x86`).
      Run `Shared/scripts/Test-GlassSignatures.ps1`.
- [ ] Check the certificate thumbprint against [docs/signing.md](../../docs/signing.md),
      signature integrity, and expiration. A matching CN alone is not proof.
- [ ] Self-signed first-party controller/MSI: exact signer match with the running
      Setup plus WinVerifyTrust success, or **only** `CERT_E_UNTRUSTEDROOT`
      (0x800B0109). Missing signature, bad digest, different signer, chaining,
      expiry, or revocation failures are forbidden. Do not import the root or disable
      trust gates for this check.
- [ ] Do not conflate Glass policy with upstream policy: downloaded OG EXE requires
      a fully trusted signature from the expected publisher. The limited unsigned
      exception applies only to a protected, registered installed Inno uninstaller;
      it does not apply to downloads or damaged signed files.
- [ ] Run `python3 GlassSetup/tests/run_mocks.py` — all portable mocks; report and
      logs must be produced, with nonzero exit on failure/timeout. Then run
      `python3 GlassSetup/tests/verify_resources.py` and `git diff --check`. Run
      browser/DOM tests separately in a suitable environment. These do not replace
      MSVC/WiX/Windows acceptance.

## 3. Catalog and publication

Upload order, partial updates, and release notes are described in
[release-publish.md](release-publish.md). Upload `version.json` last.

- [ ] Generate the catalog **from the final signed files of one build**:

```powershell
.\GlassSetup\scripts\New-ReleaseCatalog.ps1 -ReleaseTag <release-tag> -IncludeSetup -IncludeSymbols `
  -Products platform64,platform32,settings64,settings32
```

- [ ] Check the product entries, Setup version, exact filenames, SHA-256,
      sizes, and allowlisted URLs. Do not combine `version.json` from a new build with
      MSIs from an earlier one.
- [ ] Upload the first-party MSIs and Setup, then `version.json` last. For partial
      publication use `-BaseManifest` and retain the other entries. Do not upload an
      MSI again if its SHA-256 already matches the release.
- [ ] Download the published files and recheck bytes/hash/version against the
      catalog. Check adjacent/cache/release resolution without substituting a local
      version for the remote one.

## 4. Windows gate before declaring ready

- [ ] Clean VM **without a trusted self-signed root**: initial controller
      publication, equal server/local versions, online and offline launch; no loop,
      duplicate windows, or automatic MSI launch.
- [ ] Controller update, Modify from Installed Apps and Settings, preservation of
      moved-window position, x64/x86 servicing, and refusal of foreign/corrupt
      controllers.
- [ ] On builds 26200 and 26300, offered OG 3.0.2.3749 gets its reviewed risk
      card/icon/warning; a 3.0.2.3749 → 3.0.2.4276 update does not inherit that risk.
      Also verify a verified local 3.0.2.4276 offer stays safe-looking when upstream
      version discovery is unavailable. Other builds/versions and removal get no
      false release-specific risk. Accept all must not select OG; manual
      selection remains available.
- [ ] On Windows below build 22631, selected OpenGlass install/update starts when
      the startup snapshot and paths are valid; verify the DWM guard is armed before
      the start. The compatibility notice must not claim OpenGlass will remain
      stopped. Active quarantine may still suppress startup; a newer version clears
      it according to policy.
- [ ] Legacy `OpenGlassResources-x64.msi` (`{6D6046DB-6B28-4F2C-8A7D-EB6CF13CBBD9}`):
      verify Setup automatically retires any pre-existing installation, ARP entry,
      cached MSI, and `ProgramFiles\GlassPlatform\OpenGlass` directory during a
      committed plan without affecting user-cached online resources under
      `%LOCALAPPDATA%\GlassPlatform\Cache\Resources`. An OG folder alone is not an
      installation.
- [ ] Removal Keep/Clean, both architectures: shell-unregister barrier **before
      the first MSI**; reproduce the final 45-second hang. A no-wait notification is
      not proof of a fix.
- [ ] OG: explicit stop immediately before Inno, confirm stopped state and closed
      handles. Separately test 1072 and timeout/access denied; do not launch Inno on
      failure. Default flags `/DELETEPRESETS /NODELETECONFIG`; consent to OG cleanup
      removes `/NODELETECONFIG`, independently of Platform cleanup. No forced
      reboot/kill.
- [ ] After MSI removal, check absence of all-context MSI and ARP in both views,
      immediate refresh of **already-open** Installed Apps, and no active stale
      Modify/Uninstall commands. Do not treat a broadcast as proof that Settings
      refreshed.
- [ ] Mixed-plan error/cancellation: accurately report partial state and retain
      the recovery path; do not claim successful rollback after a sharing violation.
      Do not delete a failed snapshot.
- [ ] Extended fault/reboot/ACL matrix:
      [controller-windows-acceptance.md](controller-windows-acceptance.md), VM only.

Trust for the compact shell MSIX requires separate explicit consent to
TrustedPeople. The controller's self-signed exception does not imply it and does
not modify the root store.
