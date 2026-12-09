# Setup workflow

This guide covers the user-visible Setup flow and its operating boundaries. Product
state and dependencies are defined in the [product-state contract](product-state-contract.md)
and [procedure map](procedure-map.md).

## Language selection

Before background initialization, GlassSetup asks the user to choose Russian or
English in the same window. If WebView2 is available, selection uses a local HTML
page; otherwise it uses a native list. WebView2 is not installed just to show the
language picker. GlassUnins does not use this picker.

Selecting Next stores `SetupLanguage` (`ru` or `en`) for the current account under
`HKCU\Software\StanislavKa\GlassPlatform\Installer`. If the write fails, Setup
does not continue. The selected language is then used for resources, EULA, and the
wizard WebView. If there is no saved value or the current EULA has not been
accepted, the picker is shown again with the saved language preselected. Consent
identity includes ProductVersion and SHA-256 of both EULA translations and the GPL
application; a changed agreement can require a new explicit selection/acceptance
even when the product version has not changed. Choosing a language is not consent
to the license.

A hard WebView2 startup failure (failure callback, not timeout) is retried at most
twice within a 20-second budget from the start of language selection. The first
retry resets the `InstallerWebView2` profile; the second uses a separate
`InstallerWebView2.fresh` profile. Each attempt/HRESULT is logged in
`GlassSetup.log`. A timeout is not retried: the 10-second limit guards against a
hung WebView2 and immediately shows the native page. Native preparation status is
also used when WebView2 is absent or fails. When handing off to a cached controller,
the previous window remains visible until WebView2 is ready in the new process.

Common native RU/EN strings live in `res/strings/Common.rcinc`, included by both
executables. Setup-only and Unins-only strings are in their respective resource
includes. Shared labels are passed from the host to WebView; do not duplicate them
in JavaScript. HTML-only copy and preview fixture data remain in their HTML files.
When adding a string shared by both wizards, add it to both language tables and
synchronize `res/resource.h` and `res/resource.h.txt`.

## Package preparation and Apply

Choosing Install/Update/Repair changes the plan only; it does not start downloads.
In Release, selected package preparation starts in parallel after the first Next.
While download/validation runs, the wizard stays on the product page and uses the
existing progress bar above the footer. Cards show a left-to-right green fill;
plan rows show download percentage. A selected remote package is shown with a
green dashed outline before preparation; a verified local package is solid green;
Ready uses a full fill and solid outline.

After a network download, the wizard remains on the product page and waits for the
user to choose Apply again. If packages are already ready or were found locally,
Setup continues through the normal flow without another click (including the
certificate page when applicable). Verified local packages are not downloaded
again. Back/cancel cancels the package worker. An error leaves the page open for
Retry or plan changes; MSI does not start and there is no automatic navigation.
The source/trust model and Windows requirements are covered by the
[servicing policy](installer-servicing-policy.md) and
[Windows acceptance matrix](controller-windows-acceptance.md).

The final error page allows selecting and copying details with `Ctrl+C` or the
Copy context-menu command, including in the native fallback. The browser context
menu is disabled.

## Self-update and version roles

Setup self-update uses the numeric **FileVersion of `GlassSetup.exe`**, not the
bundle ProductVersion. Catalog fields `setup` and `setupPackage.version` contain
that FileVersion. Regenerate the catalog with
`GlassSetup/scripts/New-ReleaseCatalog.ps1 -IncludeSetup`; it records the EXE's
SHA-256 and size. MSI ProductVersions remain independent. See the
[MSI version contract](msi-product-versions.md).

Settings x64/x86 cards display the application's FileVersion separately from MSI
ProductVersion. The release catalog's `payloadVersion` is read from the Settings
MSI File table; do not substitute the platform version when that metadata is
missing. The full publication procedure is in [release-publish.md](release-publish.md).

## Removal and user data

For full removal of all installed products, Setup shows a separate page with
user-data cleanup unchecked by default. Without consent, user data is retained.
Partial/mixed plans do not trigger global cleanup. Access is checked before
changes; owned data is removed only after product removal succeeds and a second
check confirms the products are absent. An inaccessible profile or locked file is
not reported as fully cleaned. GlassUnins has its own cleanup review.

Cleanup covers accessible verified profiles' `%LOCALAPPDATA%\GlassPlatform`,
owned HKCU/HKLM/OpenGlass DWM settings, and saved Glass themes. It does not remove
profiles, other users' data, certificates, or the Windows Installer cache. See the
[cache and profile contract](cache-profile-maintenance-contract.md) for the safe
walker, stale ARP Modify handling, and limits.

In the product list, Keep is the default for an installed product; deselection is
not removal. Remove must be chosen explicitly and can be cancelled before execution.
A plan may combine Remove for some Glass products with Install/Update/Repair for
others. The planner rechecks fixed product families, machine context, roots, and
snapshots immediately before changes. Clean removal does not require a release
catalog or create new user process lists. External vendor installers and MSI do
not form one atomic transaction; partial results must be reported accurately.

## Per-user defaults and installation commit point

Before registering autostart tasks—and before the point of no return—Setup writes
platform process lists to the HKCU hive of the account running Setup:

- `HKCU\\Software\\StanislavKa\\GlassPlatform\\AttachList`: REG_DWORD per
  executable (`0` = blocked, `1` = popups only, `2` = full attach).
- `HKCU\\Software\\StanislavKa\\GlassPlatform\\BlockList`: REG_DWORD `1`
  per executable, plus an explanatory default value.

The shared source is `GlassShared\\include\\DefaultProcessLists.h`. A list is
created only if its key is absent or empty; existing lists are not changed during
updates. On Windows 11, `AttachList` also includes the four CoreWindow hosts
`SearchHost.exe`, `ShellExperienceHost.exe`, `ShellHost.exe`, and
`StartMenuExperienceHost.exe`. On Windows 10 they are not added to `AttachList`;
those present on the system are added to `BlockList`. A write failure is a Done-page
warning, not an installation rollback. If installation rolls back, lists created
by that run are removed. Under UAC with alternate administrator credentials, the
values are written to that administrator's hive, not the signed-in user's.

The final stage has an explicit commit point. Before it, failure to write defaults,
register autostart tasks/OpenGlassHost service, or validate task actions/paths still
causes rollback; nothing has started. The first platform startup commits the
installation, after which Setup does not roll back. Each selected platform is
started even if it was stopped before Setup; Setup explicitly enables a disabled
autostart task through `StartPlatform(arch, enableIfDisabled)`. GlassSettings and
the shell menu do not start a disabled task. Failures after commit (startup timeout,
changed task/path, OpenGlass not starting, previously running host not restored,
or shell registration refusal/conflict) are logged as `Finish note: …` and shown
on the Done page as “completed with warnings”; they do not change the installation
result or require rerunning the wizard. A backup, when created, remains under
`Windows\\Temp\\GlassRollback-*`; retain it and the log. Rollback cannot recover
unsaved documents, task execution history, other processes' changes, or guarantee
recovery after a power loss.

## Installation paths and Windows 10 behavior

There is no folder picker. When no product path is registered, Windows system
Program Files paths are used: `Program Files\GlassPlatform` for x64 and
`Program Files (x86)\GlassPlatform` for x86 on 64-bit Windows, and system Program
Files on 32-bit Windows. A valid registered path is used, including a nonstandard
location. GlassSettings resides under the selected platform root. OpenGlass uses
its registered `OpenGlassInstallPath`, or `OpenGlass` under the x64 root if absent.

Platform path resolution checks `HKLM\\Software\\GlassPlatform\\InstallPathX64`
or `InstallPathX86` in the matching registry view, then machine `InstallPath` in
that view, then the architecture-specific HKCU value. For x86 on x64, the legacy
`HKCU\\Software\\Wow6432Node\\GlassPlatform\\InstallPath` is checked last; for
the native architecture, the last key is
`HKCU\\Software\\GlassPlatform\\InstallPath`. OpenGlass checks
`HKLM\\Software\\StanislavKa\\GlassPlatform\\OpenGlassInstallPath`, then the
same HKCU path, then `HKCU\\Software\\StanislavKa\\OpenGlass\\InstallPath`.
The selected source/path is logged. Task command arguments and an old uninstaller's
location are not treated as the install root. Setup/GlassUnins pass the selected
root explicitly to the Native shell helper; it does not search elsewhere if files
are absent. An invalid, empty, or inaccessible registered path is not silently
replaced with a system default. Conflicting registrations are not automatically
reconciled. Verify registered paths before real installation; Setup does not
repair them automatically.

`Glass-x64.msi` and `Glass-x86.msi` contain shared Windows 10/11 packages. On
Windows 10, `ExplorerCompat.dll`, `TaskbarCompat.dll`, and `UICompat.dll` are not
selected; on Windows 11 they are installed. The condition uses the OS build from
the system registry, not manifest-limited `VersionNT`; if the build number is
unavailable, these components are not installed. User process lists are created
by GlassSetup/GlassSettings, not by standalone MSI invocation.

After successful completion of selected operations, Setup records the OS build for
platform architectures it installed/reinstalled under
`HKLM\Software\StanislavKa\GlassPlatform\Installer`. GlassSettings can then
notify users upgrading from Windows 10 to Windows 11 and offer to open cached
Setup in servicing mode. A partial success may leave the old recorded build; no
migration is inferred for older installations without a record. If system
processes remain in BlockList after migration, the user is prompted to review the
lists manually; values are not changed automatically. Test OS migration only in a
Windows VM with real signed Release MSIs; portable mocks do not perform an OS
upgrade.

## Debug previews

Debug | x86 supports two presentation-only switches. Neither is a Release dry-run
or executes real product operations.

```bat
Build\GlassSetup\Debug\GlassSetup.exe --demo-native
```

`--demo-native` forces WebView off and cycles through synthetic native pages every
four seconds, starting with language selection regardless of saved language or
EULA state. The temporary language choice is not stored. The demo does not run
startup/product inspection, network update, runtime installation, InstallEngine,
platform shutdown, or certificate installation. Plan/certificate controls are
disabled. The sequence repeats and does not enter the normal wizard. Close with
window X or Done on the result page. Release does not support this option.

`--demo-tour` shows language selection and then the existing HTML tour in WebView2;
selection is not stored. Native language selection is used if WebView2 is absent or
fails. On completion the tour returns to the normal wizard. The ordinary Debug
simulation and the demo tour are separate modes. See the
[mockup catalog](mockups/README.md) for read-only UI previews.
