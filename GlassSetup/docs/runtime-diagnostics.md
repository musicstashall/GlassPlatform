# Runtime behavior and diagnostics

This document collects the runtime safeguards and troubleshooting information that
was previously embedded in the GlassSetup README. Product planning and external
installer behavior are described in the [product-state](product-state-contract.md)
and [OpenGlass install](openglass-official-install.md) guides.

## OpenGlass DWM crash guard

Since November 2026, Setup and GlassSettings arm the built-in `OpenGlassDwmGuard`
before starting OpenGlass. The guard captures the baseline `dwm.exe` identity
(PID and creation time) synchronously before the start command, then polls process
snapshots every 200 ms for the first eight seconds and every 500 ms afterward, for
up to 120 seconds. If no crash occurs, it exits early after 30 seconds. During
system shutdown it exits quietly. A DWM crash is process disappearance or a change
in process identity.

- A second `dwm.exe` crash in a rolling 30-second window triggers quarantine:
  OpenGlass is stopped and autostart is disabled by setting the service and legacy
  task to Manual. An explicitly user-disabled service/task is preserved. If the
  legacy task's mode cannot be read, it is disabled with
  `schtasks /Change /DISABLE`, as before.
- An “instant” crash (≤5 seconds after startup), the riskiest 26H2 case, enters
  Danger mode. The next crash, even outside the normal window, triggers the same
  quarantine. A single instant crash is only Suspect and does not stop OpenGlass.
- The absolute failsafe quarantines after the third crash in one watch cycle,
  regardless of the rolling window; this catches a slower sequence such as
  0→35→70 seconds.
- The persistent marker is under
  `HKCU\Software\StanislavKa\GlassPlatform\OpenGlassGuard` and contains
  `ArmedAt`, `ArmedBy`, `OsBuild`, `OgVersion`, `CrashTimes` (REG_BINARY),
  `Quarantine`, `Reason`, `QuarantinedAt`, and `LastResult`. Quarantine is cleared
  automatically only for a strictly newer OpenGlass version (`IsVersionStrictlyGreater`
  against `OgVersion`), or manually in GlassSettings.
- Cross-process single-instance behavior uses the named mutex
  `Local\GlassPlatform.OpenGlassDwmGuard.Watch`; the Setup or GlassSettings process
  that started OpenGlass owns the watcher. No background process is created. State
  changes signal the auto-reset event
  `Local\GlassPlatform.OpenGlassDwmGuard.StateChanged`; GlassSettings polls the
  marker every 500 ms.
- The marker is written to the HKCU hive of the process owner. If Setup runs under
  a different administrator account through UAC credentials, quarantine is stored
  in that account's hive and may not be visible to the signed-in user's
  GlassSettings. The `Local\...` mutex is session-scoped; test cross-account cases
  separately.
- The guard does not remove services, tasks, or files; change DWM policy or visual
  styles; send telemetry; or prevent manual OpenGlass startup/update. It is a
  safeguard, not a guarantee that a crash or session termination will be prevented.
- Setup watches for a limited period (≤33 seconds during finalization). If
  quarantine occurs in that interval, a notice is shown on the Done page. After
  the wizard closes, or for later crashes, state remains available in the marker
  and in GlassSettings (yellow notices on Home and System).
- A second DWM crash may end the session before the guard reacts. False positives
  are suppressed only by checking `SM_SHUTTINGDOWN`. The guard has source/logic
  tests only; Windows build and VM acceptance remain necessary.

## OpenGlass state and shutdown

Setup snapshots OpenGlass state shortly after its first window appears and makes a
separate later snapshot for rollback. The `OpenGlassHost` service is checked via
`QueryServiceStatusEx`; legacy tasks `OpenGlass Host` and `OpenGlass Legacy Host`
are checked for running Task Scheduler instances, including subfolders. A disabled
but running service/task counts as running. A DWM window, files on disk, or an
enabled task alone do not prove OpenGlass is running.

If no managed service/task exists, Setup separately checks `OpenGlassHost.exe`.
An unknown manually launched host is not stopped automatically if it cannot be
safely restored. If a running host appears after the snapshot, Setup stops and asks
the user to start over. Multiple matching running tasks/instances can make rollback
ambiguous; in that case Setup refuses before stopping them. Task-instance
visibility depends on the caller's security context.

If a stop command has already been sent, cancellation waits for it to complete so
a late stop cannot shut down a restored host. Setup restores only state it actually
changed. A previously stopped service/task is not started merely because of
cancellation. After selected OpenGlass install/update, Setup starts it when the
startup snapshot is valid and paths pass; this has no Windows-build/23H2 gate. An
active quarantine marker for the installed version suppresses the automatic start.
Setup arms the DWM guard before launch. This does not automatically enable a disabled
legacy task. For detailed vendor installer/uninstaller and trust rules, see
[OpenGlass official install](openglass-official-install.md).

## Module release during servicing

Setup uses the shared `Shared::GlassStop` coordinator. It checks the mutex for each
platform architecture, requests normal task shutdown only for a running platform,
waits for the mutex to disappear, and separately scans for remaining module
holders. The selected GlassSettings MSI is installed before module monitoring; the
monitor uses the installed Native DLL of the matching architecture, not a DLL
embedded in Setup or Unins.

Module release is an explicit, user-confirmed two-stage flow:

1. On the held-modules page, **Retry** starts the force-release stage for the
   confirmed holder list. Setup uses `Shared::GlassModuleRelease` through the
   matching installed Native export where available, with the same linked shared
   policy as fallback. This is not an automatic side effect of waiting or rescanning.
2. If a rescan still finds holders, Setup opens the process page. **Unlock** starts
   the shared graceful-stop stage: send `WM_CLOSE` and wait; a hung eligible process
   may then be terminated, followed by another scan. The process stage is bounded
   to two rounds. If modules remain, the modules page becomes risk-only: the user
   may continue with an explicit warning or cancel. Continuing does not mean the
   scan succeeded or that modules were released; a restart may be required.

Both stages use `Shared::GlassModuleRelease` and the Native export
`GlassSettings_ReleaseHolderStage`, also used by GlassSettings. The platform host
and protected processes are excluded by the shared policy. Explorer is never
force-unloaded or terminated; it receives only a cooperative request and its File
Manager windows may be closed. `GlassSettings.exe` is not force-unloaded; its
windows may be closed in the force stage. Other eligible processes are acted on
only after the corresponding explicit user action. Unsaved data in closed or
terminated applications cannot be recovered. Setup returns to the execution page
when holders are released.

The uninstaller follows the same staged policy. The x86 Setup uses the existing
Native export. For x64, Setup uses the resident
`GlassSettings_UnlockerW /watchGlassModulesSetup`, then
`/scanGlassModulesSetup` for a rescan;
`/forceUnload` is available for the confirmed release stage. Legacy Native
commands without `Setup` remain part of the API. If the scanner/helper is
unavailable, Retry only requests another observation; it does not run either
release stage. Portable mocks/source-contract checks cover the wiring and shared
policy, but do not establish Windows VM acceptance. Validate real servicing only in
an isolated Windows VM.

## Logs and troubleshooting

- `%WINDIR%\Temp\GlassSetupLogs-*`: `GlassSetup.log` and detailed MSI logs.
  Reinstall attempts append to the appropriate log.
- Maintenance-cache operations log `Maintenance cache:` with stage, path,
  operation, hex/decimal code, and reason. Win32/MSI/HRESULT failures are
  distinguished from internal `Policy` refusals. Owner/DACL failures include SID
  and access mask. The first error remains in final warning details even if later
  recovery also fails. A cache warning alone does **not** mean product startup
  failed.
- `%WINDIR%\Temp\GlassUnins-*`: private running copy of `unins000.exe` used while
  removing MSIs. The copy and directory are removed after completion; stale copies
  are handled on the next start and logged as
  `Stale private copies: removed=… busy=…`. Logs are stored separately and retained.
- `%WINDIR%\Temp\GlassUninsLogs-*`: `GlassUnins.log` and uninstall
  `GlassInstallSupport.log`. A restarted uninstaller may produce two directories;
  inspect the newest. If directories remain, save their full paths and the
  `Empty-directory cleanup` / `Marked empty directory` lines. These show cleanup
  attempts and errors; a removal marker may mean deletion was deferred because a
  handle was open.
- These directories are accessible to Administrators and SYSTEM. If they were not
  created, logging is disabled; an unsafe `%TEMP%` is not used as a fallback.
- If MSI succeeds but module checks fail, these are different stages. For diagnosis,
  provide `Watch:` lines with requested/loaded path, exports, and protocol response.
  A protocol error alone does not prove which DLL was loaded or why.
- For a build failure, provide full Visual Studio **View → Output → Build** text,
  configuration, architecture, Windows version, and reproduction step. For runtime
  failures, include logs and a screenshot. For Explorer crashes, save the matching
  Application Error and/or Windows Error Reporting event from Event Viewer →
  Windows Logs → Application, including faulting application/module, exception
  code, and time. Remove personal data and secrets before sharing.
- The x86 WebView2 Loader is statically included under `third_party/`. If WebView2
  initialization fails, both wizards use native fallback pages. Missing Runtime
  behavior is described in [Setup workflow](setup-workflow.md).

## Validation

Run source/portable checks, then validate real installer operations only in an
isolated Windows VM with a checkpoint:

```bat
python GlassSetup\tests\verify_resources.py
python3 GlassSetup/tests/run_mocks.py
```

The mock suite includes product-selection, removal-order, progress, unlock-state,
empty-directory, registered-path, registry-preservation, installed-version, and
OpenGlass guard checks. Python mocks and source gates simulate APIs or inspect
invariants; they do not exercise real C#, Task Scheduler, services, shell
registration, MSI, Authenticode, ACL, reboot, or rollback behavior on Windows.

For Release, test both architectures and the product combinations, cancellations,
rollback, path conflicts, OpenGlass state restoration, and crash-guard quarantine
scenarios in the [Windows acceptance matrix](controller-windows-acceptance.md).
For signing/package contents and publication, use the
[release checklist](release-checklist.md).
