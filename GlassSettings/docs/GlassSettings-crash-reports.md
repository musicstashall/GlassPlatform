# GlassSettings — crash reports

## Capture and permissions

The parent setting **Crash reports** gates generation. Its first opt-in initializes missing child values to `true`: WinDbg permission, symbol permission, automatic reports, system information, module lists, extended context, and user-path redaction. An explicit `false` value is preserved. The native host auto-report watcher also defaults a missing auto-report value to enabled only after the parent is enabled. The registry defaults and native watcher must not diverge.

The host and Settings use separate folders: `%LOCALAPPDATA%\GlassPlatform\Crashes` for platform dumps and `%LOCALAPPDATA%\GlassPlatform\Reports` for generated reports. The system WER folder is `%LOCALAPPDATA%\CrashDumps`. The report log enumerates `*.report.txt`; arbitrary save locations are not added to that log.

## WinDbg and progress

`CrashReportWinDbgState` shares detection, installation, progress and cancellation between Overview and System. Both pages subscribe while loaded; navigation does not cancel an installation. The warning appears only when the parent and WinDbg permission are enabled and WinDbg is absent. It is not dismissible on either the normal strip or its mirror, but its installation action is disabled while an installation is in progress. The source remains in layout when mirror activity hides the host.

Overview uses `UpdateNoticeStrip` through `SettingsNoticeCoordinator.RefreshHomeAsync`; System uses `SettingsPageNoticeStack.ActionNotice` through `ShowActionNoticeAsync`. The existing action priorities stay intact: an active System backup result (success is one-shot), then the DWM guard, Windows transition and OpenGlass/Glass/SecureUxTheme updates; WinDbg is the fallback when no higher-priority notice occupies that slot. On Overview it does not replace the separate Yellow session notice. No extra strip is added. See [notice policy](GlassSettings-notices.md#settingsnoticecoordinator).

The installer downloads the official multi-architecture bundle from Microsoft's appinstaller manifest. The safety limit is 2 GiB, including packages larger than 1 GiB; it applies to both advertised and streamed bytes. Retries validate `Content-Range` offsets and totals, reject inconsistent segment lengths, and restart when the server ignores Range or the representation changes. A 416 response confirms completion only when the package length and local file agree. Package requests use identity encoding so HTTP ranges refer to file bytes; the manifest can still be decompressed. The Microsoft Authenticode signature is verified before `PackageManager` installs the file. The download reports the final failure instead of proceeding after exhausted retries.

Analysis runs in an isolated `GlassSettings.exe --analyze-dump` worker when the application path is available. The worker streams `GLASS_REPORT_PROGRESS` lines to the UI; the remaining output is not shown as progress. The stages are Worker (3%), Metadata (12%), Symbols (25%), WinDbg (45%), Native (65%), Managed (78%), Formatting (90%), and Complete (100%). The hosted dialog shows the active stage, a bounded history, elapsed time, and localized detail keys; it retains a 240-second worker timeout and a 120-second cdb timeout.

The WinDbg permission controls whether installed cdb is used; analysis does not silently install it. When cdb is unavailable or provides no physical stack, the native DbgHelp fallback runs. With extended context, it also runs when cdb returns fewer than four physical frames or the process is not x64. CLR diagnostics (`.loadby sos coreclr`/`clr`, `!pe`, `!clrstack`, `kP 128`) are requested only when CLR evidence exists and extended context is enabled. The managed sidecar is read separately. Unavailable SOS/DAC output is reported, not interpreted as proof of a managed root cause.

## Evidence and saved files

The text report distinguishes physical frames, inline frames, raw candidates, fallback reasons, capture provenance, and ownership confidence. Module-symbol evidence distinguishes `matched` (exact PDB GUID/Age), `mismatch`, `missing`, `named-only` (debugger text without a verified local match), and `not-requested`. A module in the stack or loaded in the process is not proof of fault ownership. The absence of the Glass stream is distinct from an invalid stream or an unreadable stream directory.

The module-list and extended-context options also suppress module-symbol details and breadcrumbs in the JSON companion, respectively. A saved report has an optional sibling JSON companion: `name.report.txt` becomes `name.report.json`; an arbitrary `name.txt` becomes `name.report.json`; another extension is replaced by `.report.json`. The companion has schema version `1`, the report filename, a SHA-256 of the UTF-8 report text, and a summary with nested diagnostics. The optional file is created after saving (including headless auto-report); failure to write it does not invalidate the text report. Report text is written atomically in the same directory. Companion reads are bounded to 1 MiB, and a companion naming a different report is not used or deleted for this report. Deleting a report deletes its companion, and deleting all reports also removes orphaned `*.report.json` files in the report folder. The raw dump SHA-256 is computed for files up to 1 GiB; larger inputs are explicitly marked skipped.

The hosted Save dialog uses an editable filename and its own last-used directory; open/folder pickers retain their separate history. It validates Windows filenames, shows an overwrite confirmation for an unrelated existing target, and does not prompt when overwriting the same active report. The parent dialog is restored after the child picker or overwrite confirmation. The dialog and the report-log Send action use the raw `.dmp` as the preferred feedback attachment when it still exists; otherwise they fall back to the saved text report. The saved report path is passed separately to the GitHub handoff. Current v1 feedback transport still accepts only one raw `.dmp` (32 bytes–32 MiB, `MDMP`); it does not transmit `.txt` or `.json` attachments. The GitHub template asks for the text report and, when available, the raw dump and JSON companion; it does not copy report contents to the clipboard.

## Native snapshot and breadcrumbs

`GlassShared/include/GlassCrashUserStream.h` keeps the snapshot ABI at 256 bytes. The capture tier and actual dump flags use offsets 92 and 180; breadcrumb sequence and flags use 184 and 188; eight packed `{event, uptimeSeconds}` entries start at 192. The old reserved fields are interpreted as zero by existing snapshots. The process-local ring uses atomic updates and no allocation. The timestamp is `GetTickCount64()/1000` truncated to 24 bits (about 194 days). The truncated flag means that more than eight events have been recorded.

The recorded tier is 1 for thread info + unloaded modules + `MiniDumpWithoutOptionalData`, 2 for the same without that restriction, and 3 for `MiniDumpNormal`. Tier 3 retries once without the user stream if DbgHelp rejects it. The default is not full memory. Header/stream-based inference from third-party dumps is explicitly marked unverified. `dump-attempt` is copied before `MiniDumpWriteDump`; `dump-written` is recorded only after success and is therefore not in the dump just written. Breadcrumbs may record a failed or throttled attempt, but they are not proof of the original crash trigger.

## Verification

From the repository root:

```bash
python3 contributing/tests/test_crash_report_contract.py
python3 contributing/tests/test_crash_guard_native_contract.py
python3 contributing/tests/test_resolve_crash_report.py
python3 contributing/tests/test_windbg_installer_contract.py
python3 contributing/check_documentation.py
```

The WinDbg download state can also be exercised directly with the .NET 9 SDK; it does not need Windows or a network connection:

```bash
dotnet run --project contributing/tests/windbg-download-harness/WinDbgBundleDownloadHarness.csproj
```

The contracts exercise the ABI, cdb script/markers, stack evidence, symbol archive handling, hosted save/feedback wiring and WinDbg download boundaries. They do not replace building GlassSettings and GlassCompat on Windows or testing real dumps, WinDbg, the hosted picker and notification delivery there.
