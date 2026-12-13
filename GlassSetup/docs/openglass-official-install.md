# OpenGlass and OpenGlass Resources in GlassSetup

OpenGlass is an external product: Setup uses the official upstream installer and
standard Inno uninstaller, not a custom `OpenGlass-x64.msi`. OpenGlass Resources is
a separate first-party graphics MSI for x64 only. Its selection and dependency on
OpenGlass are checked separately. `GlassUnins` uses the same approach to removing
OpenGlass.

## Sources and trust

`GlassOpenGlassPackage` prepares the official EXE from an allowed local source or
an upstream release. Preparation takes place in a protected workspace with checks
for the file, publisher, signature, and consistent metadata; the user's original
file is neither launched directly as elevated nor modified. The prepared copy is
checked again. The upstream SecureUxTheme MSI and OpenGlass EXE are not re-signed
and do not become first-party MSIs.

Installed OpenGlass is detected from the upstream Inno registration and verified
paths. Before launching the standard uninstaller, the registration, directories,
and files are checked. For a genuinely unsigned standard uninstaller, the special
`TRUST_E_NOSIGNATURE` exception is allowed only after checking the protected
registration/paths and confirming the PE has no embedded signature table. An
invalid or untrusted signature is not treated as an absent signature. This
exception does not apply to the downloaded installer and does not prove the
provenance of an unsigned file.

## Install and removal

The installer runs the verified upstream EXE with silent parameters and an allowed
selected or installed directory, waits for the result, and checks the resulting
state. Removal uses the standard uninstaller after preflight and safe shutdown.
Resources remains a separate package: it is not evidence that OpenGlass is
installed, and an operation on Resources does not imply consent to an operation on
OpenGlass.

A plan may include OpenGlass, Resources, SecureUxTheme, and first-party MSIs. A
vendor transaction is not part of a single atomic rollback with MSI: after a late
failure, an earlier completed action may remain, and the result reports partial
success. The order and validity of each combination are rechecked before system
changes. Cancellation cannot guarantee recovery of unsaved data in unrelated
processes.

After a selected install/update, Setup starts OpenGlass when its startup snapshot is
valid and its install paths pass validation. This policy has no Windows build/23H2
gate, and the start does not depend on whether OpenGlass was running before Setup.
If a quarantine marker still applies to the installed version, automatic startup is
skipped and a notice is shown. Before startup, `OpenGlassDwmGuard` is armed: after
repeated DWM crashes it attempts to stop OpenGlass and set the service and legacy
task to Manual (autostart disabled, manual start retained; an explicitly Disabled
state is not overwritten); the user can clear quarantine in Settings. A newer
OpenGlass version can clear the old quarantine. This is a safeguard against
recurrence, not a guarantee that a crash or session termination will be prevented.
For limitations, see the
[README](../README.md#сторож-падений-dwm-openglassdwmguard).

## Validation

Portable tests `openglass_*_mock.py`, `setup_execution_plan_mock.py`, and
`openglass_dwm_guard_policy_mock.py` check individual rules and API seams, but do
not run real Inno/MSI operations or Windows trust checks. Build, signatures,
updates, cancellation, mixed failures, and recovery require testing in an isolated
Windows VM: [matrix](controller-windows-acceptance.md),
[release checklist](release-checklist.md).
