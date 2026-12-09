# Controller lifecycle: next step — Windows validation

Status: the user built and successfully verified online startup without product
operations. Protected controller handoff, inherited catalog, one product inspection,
and the UI were confirmed through logs and user observation. Offline startup (with
bounded failed network attempts) and the ARP Modify entry without MSI were also
accepted. Entry from updated GlassSettings was confirmed through ticket
authorization. Repeat updates of Settings x64/x86 and Platform x64/x86 completed
with uninstall/install code 0, module gate clear without Retry, and source
publication completed. The happy-path MSI was accepted; the full Authenticode/ACL
fault matrix and reboot/crash recovery have not been completed. Investigation of
general shutdown and Explorer crashes is tracked separately; this does not confirm
a fix and is not part of the current installer pass. Compatibility with the old
Settings entrypoint is not being added. Do not use a working machine for fault
injection or intentional cache corruption.

## 1. Build first; do not install

From the solution root, use a VS 2022 Developer Command Prompt with the usual
project dependencies (v143/Windows SDK/.NET 9/WiX/NuGet):

Build Release prerequisites for both architectures as described in the
[README](../README.md). The Resources MSI is **Release|x64 only**
(`msi/OpenGlassResources-x64.wixproj`); do not select it in solution Release|x86.
Then build the current GlassUnins → GlassSetup (C++ Release|Win32 / solution target
x86). Full contents and publication steps are in [release-checklist.md](release-checklist.md).
Do not unconditionally build the entire x86 solution for Resources.

Keep the x64 → x86 order. The final Setup is
`Build\GlassSetup\Release\GlassSetup.exe`. Follow the current README; do not build
Unins separately before the required Native helpers. An EXE left from an earlier
revision is not evidence of a successful build. On a C++/C#/link/WiX error, stop
and provide the first error with context and the complete build log.

LNK1168 is not a reason for an agent to terminate processes or stop the platform.
Only the user performs actions on a running system.

## 2. First short validation

1. Use a signed package with the verified publisher certificate, including on a
   clean VM **without** a trusted root. The controller requires a compatible PE
   architecture, an exact signer match with the running Setup, and either
   WinVerifyTrust success or `CERT_E_UNTRUSTEDROOT` (0x800B0109) only. Every other
   error blocks startup. Importing the root is not required to publish the
   controller. For any other trust error, provide the log; do not disable the check
   or bypass it by renaming files or editing Active.
2. Run Setup from the normal distribution layout. After Checking, the new process
   must run from `%ProgramData%\Packages\GlassPlatform\Installer\<SHA256>`. There
   must be no infinite relaunch, two active wizards, or automatic MSI launch.
3. Confirm that no separate native Checking screen flashes before WebView. After
   relaunch, product inspection should appear, not another Setup update check. The
   two logs in the chain should show one `version.json` request and one full
   MSI-source inspection (in the final controller only).
4. Select a language in a clean profile. With WebView2 working, moving from language
   selection to the wizard and replacing the window during cache handoff must not
   show interim Win32 text. During cache handoff, the previous window remains
   visible until WebView2 is ready in the new process. Native status is allowed
   only if WebView2 is absent or fails. The language is retained through the same
   chain after the cache handoff; a new EULA still requires separate explicit
   consent. Test RU and EN, and a normal new launch without saved consent.
5. In a separate VM, close the child window during local preparation, before the
   second startup ACK: both windows should close without error; Active is rolled
   back, MSI does not start, and the cancelled candidate is not marked bad. A later
   launch must be able to use it. Test both a slow worker and rollback failure (the
   latter must display an error). Older versions of either EXE do not support the
   early cancellation signal; both new EXEs are required for the full test.
6. Continue to product selection and cancel. Installed products/styles/profiles
   must not change solely because the controller was updated.
7. Repeat with the network disconnected: a trusted installed controller must allow
   servicing without requiring a download. MSI availability is separate; do not
   report a missing original source as controller failure.
8. Test servicing launches from Settings and registered ARP commands. The new
   Active must be used without first updating every product.

For diagnostics provide: build result, Windows/OS architecture, exact action,
expected and actual behavior, and Setup/Unins logs. Include a screenshot for a UI
error. Manual registry edits or deleting `%WINDIR%\Installer` are not needed.

## 3. Extended matrix — separate VM snapshot

| Scenario | Expected result |
|---|---|
| Older external Setup, newer Active | Does not downgrade Active; launches installed controller |
| Same version, different files | Compatible installed controller wins; v1/v2 migrates to v3 without version downgrade |
| Old parent launches new v3 child | Initial COMMIT barrier is preserved, child confirms startup; no hang waiting for a missing second ACK |
| New controller version, products unchanged | Only Setup/Unins and entrypoints are updated |
| Invalid signature, incompatible PE, substituted digest/record | Refuse before MSI; do not launch the download workspace |
| Pending before Active swap | Previous Active remains; stale intent does not become authoritative |
| Crash after Active, before startup ACK | On next launch, verified Confirmed is restored; bad candidate does not displace it again |
| First publication without Confirmed | Only a verified forward attempt; do not claim an impossible rollback |
| Crash after Confirmed, before Pending deletion | Confirmed Active is retained |
| READY received, startup incomplete/process exited | Bounded timeout; child performs no product operations |
| Cancel after COMMIT, before startup ACK | Early signal uses the two existing events only between compatible versions; correctly roll back and remove Pending without Rejected, otherwise report an error and provide recovery logs |
| Old parent or old child | Language is passed through the saved setting only after verified handoff; an old child may ask again. An old parent does not recognize a new child's early cancellation signal |
| Two launches/another session, retirement during Setup | Lease/locks prevent removal of a running controller |
| Old files are locked | CleanupPending, no kill; retry after closing the old launcher |
| Current contains an MSI for a product outside the new plan | Required exact original is retained as content-addressed Retained |
| MSI has same identity but different distribution bytes | Does not replace the exact original based only on PackageCode/version |
| Legacy MSI without binding | Retain as candidate, NeedsOriginalSource; do not trust automatically |
| Unknown SID/context/LocalPackage | Do not delete source |
| Partial removal | Retain sources for remaining products and the controller |
| MSI 3010/1641 or SUT restart | Reboot pin retains sources/controller until reboot |
| After reboot | Volatile pin disappears; safe GC/retirement may run on a later attempt |
| Last product removed without reboot | Parent attempts retirement; locked parent EXE may remain inert CleanupPending |
| Product MSI fails after controller update | Do not roll back controller result with the product |
| Cleanup fails after product commit | Do not relabel as product failure or roll back MSI |

Fault injection is limited to a snapshot VM. Do not terminate a working platform for
these tests. Do not load/unload users' NTUSER.DAT files or delete accounts.

## 4. Retry removal of an unused controller only

Once no products remain and Setup/Unins windows are closed, the existing trusted
`GlassUnins.exe --remove-controller` performs a separate cleanup attempt. It does
not remove products/profiles and refuses when registrations, unknown state, an
active lease, or a reboot pin are present. Exit 0 means complete; ERROR_BUSY (170)
means cleanup is incomplete or not allowed. Running from the directory being
removed may leave its own EXE locked; retry from the signed distribution Unins
after closing old launchers to remove the remainder. Do not manually delete Active
or the system cache.

Online/offline startup and the Settings/ARP entry were previously accepted on the
happy path (see above). Retesting the new trust/removal changes and full
fault/reboot/crash acceptance remain open; the earlier happy path does not cover
these scenarios.

## 4. Scenarios not covered by the latest mock runs

- Setup 273: shell unregister helper times out after 45 s, followed by a sharing
  violation on `GlassShellExt.dll` during rollback. Retest after pre-MSI barrier/no-
  wait changes; the exact cause of the hang is not yet proven. Do not attribute it
  to stopped tasks/OG.
- Clean PC: first self-signed controller, embedded Unins, and parent verification.
- OG removal: unquoted spaced ImagePath with trailing whitespace, running-image
  matching, refusal of ambiguous EXE prefixes, service 1072 vs timeout/access
  denied. No probes, forced service deletion, ACL changes, kills, or automatic
  reboot.
- Installed Apps: MSI absent in all contexts, keys absent in both registry views,
  already-open window refreshes without active stale Modify/Uninstall commands.
- Contents: five first-party MSIs (Resources x64 only), official OG EXE and
  upstream SUT separately; Resources before OG on a fresh pair and servicing
  without OG.
- Partial mixed result and retained recovery snapshot after incomplete rollback;
  `.glassbackup` restore/error/disk-full separately from installer snapshot.

Portable mocks and source smoke tests do not satisfy any of these Windows gates.
