# GlassSettings — crash reports

## Capture and permissions

The parent setting **Crash reports** gates generation. Its first opt-in initializes missing child values to `true`: WinDbg permission, symbol permission, automatic reports, system information, module lists, extended context, and user-path redaction. An explicit `false` value is preserved. The native host auto-report watcher also defaults a missing auto-report value to enabled only after the parent is enabled. The registry defaults and native watcher must not diverge.

The host and Settings use separate folders: `%LOCALAPPDATA%\GlassPlatform\Crashes` for platform dumps and `%LOCALAPPDATA%\GlassPlatform\Reports` for generated reports. The system WER folder is `%LOCALAPPDATA%\CrashDumps`. The report log enumerates `*.report.txt`; arbitrary save locations are not added to that log. On Processes, **Show in folder** opens Explorer with the selected report highlighted, just like the minidump lists; it does nothing if the file no longer exists.

## WinDbg and progress

`CrashReportWinDbgState` shares detection, installation, progress and cancellation between Overview and System. Both pages subscribe while loaded; navigation does not cancel an installation. The warning appears only when the parent and WinDbg permission are enabled and WinDbg is absent. It is not dismissible on either the normal strip or its mirror, but its installation action is disabled while an installation is in progress. The source remains in layout when mirror activity hides the host.

Overview uses `UpdateNoticeStrip` through `SettingsNoticeCoordinator.RefreshHomeAsync`; System uses `SettingsPageNoticeStack.ActionNotice` through `ShowActionNoticeAsync`. The existing action priorities stay intact: an active System backup result (success is one-shot), then the DWM guard, Windows transition and OpenGlass/Glass/SecureUxTheme updates; WinDbg is the fallback when no higher-priority notice occupies that slot. On Overview it does not replace the separate Yellow session notice. No extra strip is added. See [notice policy](GlassSettings-notices.md#settingsnoticecoordinator).

The installer downloads the official multi-architecture bundle from Microsoft's appinstaller manifest. The safety limit is 2 GiB, including packages larger than 1 GiB; it applies to both advertised and streamed bytes. Retries validate `Content-Range` offsets and totals, reject inconsistent segment lengths, and restart when the server ignores Range or the representation changes. A 416 response confirms completion only when the package length and local file agree and the available ETag or Last-Modified validator has not changed. Package requests use identity encoding so HTTP ranges refer to file bytes; the manifest can still be decompressed. The Microsoft Authenticode signature is verified before `PackageManager` installs the file. The download reports the final failure instead of proceeding after exhausted retries.

Analysis runs in an isolated `GlassSettings.exe --analyze-dump` worker when the application path is available. The worker streams `GLASS_REPORT_PROGRESS` lines to the UI; the remaining output is not shown as progress. The stages are Worker (3%), Metadata (12%), Symbols (25%), WinDbg (45%), Native (65%), Managed (78%), Formatting (90%), and Complete (100%). The hosted dialog uses a vertical checklist: the active stage is highlighted, completed stages receive an animated green check, and explicitly skipped stages have a dash, a localized label and a reason tooltip. It shows one current-operation line (falling back to the stage name), elapsed time and localized detail keys; there is no activity history. The final check remains visible briefly before the report editor opens. The check animation respects the Windows animation setting. It reports Glass archive/cache/catalog verification and extraction, HTTP transfer bytes and percentage when the server supplies a size, WinDbg symbol-server activity (`!sym noisy`, filtered from the saved excerpt), and native DbgHelp module/symbol operations (V2 callback; V1 remains a fallback for older native binaries). Transfer data appears inline with the current operation, with only a small indicator; an unknown size is shown explicitly and the full transfer explanation is available in a tooltip. The overall bar is determinate. An unknown-size transfer is indeterminate when Windows animations are enabled and uses a fixed accent marker otherwise; the text still shows that the size is unknown. Both WinUI bars keep a nonzero `MinHeight`: the default template binds its inner grid height to that property, so zero hides the track and fill even when `Height` is set. Stage percentages are not presented as network progress. The worker and cdb timeouts remain 240 and 120 seconds, respectively.

The WinDbg permission controls whether installed cdb is used; analysis does not silently install it. The checklist marks WinDbg skipped when permission is disabled or cdb is absent. When cdb is unavailable or provides no physical stack, the native DbgHelp fallback runs; when cdb already supplies a usable stack, native DbgHelp is marked skipped. With extended context, it also runs when cdb returns fewer than four physical frames or the process is not x64. CLR diagnostics (`.loadby sos coreclr`/`clr`, `!pe`, `!clrstack`, `kP 128`) are requested only when CLR evidence exists and extended context is enabled. The managed sidecar is read separately; the managed checklist step is marked skipped when extended context is disabled. Unavailable SOS/DAC output is reported, not interpreted as proof of a managed root cause.

An [interactive HTML design preview](previews/crash-report-dialog/index.html) compares the approved vertical list (A) with the unselected compact grid (B). The production WinUI dialog follows A; the preview remains a simulated review tool. See its [instructions](previews/crash-report-dialog/README.md).

## Evidence and saved files

The text report distinguishes physical frames, inline frames, raw candidates, fallback reasons, capture provenance, and ownership confidence. The summary includes WinDbg/native frame counts when available, raw-candidate count, and module-symbol status counts; these remain in the text report without a JSON companion. Module-symbol evidence distinguishes `matched` (exact PDB GUID/Age), `mismatch`, `missing`, `named-only` (debugger text without a verified local match), and `not-requested`. A module in the stack or loaded in the process is not proof of fault ownership. The absence of the Glass stream is distinct from an invalid stream or an unreadable stream directory.

The report is the saved `.report.txt`. The application no longer creates a sibling JSON file, including in headless auto-report mode; the temporary worker metadata is separate and is deleted after it is read. Existing v1 companion files are recognized only when they name the matching report and contain schema version 1, a summary with engine/process fields and a 64-digit hash. When a report is parsed or saved, a recognized old companion is removed after reading; a malformed, oversized or unrelated JSON file is never removed. Deleting a report removes only its verified companion; deleting all reports removes only verified orphaned companions and preserves unrelated JSON. Legacy reads are bounded to 1 MiB. The report text is written atomically in the same directory and includes the diagnostics; the `DumpFile:` header also preserves raw-dump association for renamed reports without JSON. The module-list and extended-context options suppress module-symbol details and breadcrumbs in the report, respectively. The raw dump SHA-256 is computed for files up to 1 GiB; larger inputs are explicitly marked skipped.

The hosted Save dialog uses an editable filename and its own last-used directory; open/folder pickers retain their separate history. It validates Windows filenames, shows an overwrite confirmation for an unrelated existing target, and does not prompt when overwriting the same active report. The picker follows the standard 900×560 maximum with a 56 px save footer and 20 px validation row, and recomputes its available body height when validation appears or disappears. The parent dialog is restored after the child picker or overwrite confirmation. The dialog and the report-log Send action use the raw `.dmp` as the preferred feedback attachment when it still exists; otherwise they fall back to the saved text report. The saved report path is passed separately to the GitHub handoff. Current v1 feedback transport still accepts only one raw `.dmp` (32 bytes–32 MiB, `MDMP`); it does not transmit `.txt` or `.json` attachments. The GitHub template asks for the text report and, when available, the raw dump; it does not request JSON or copy report contents to the clipboard.

## Attribution in v1 reports

The optional `[CRASH_CLASSIFICATION]` section separates loaded modules (`GlassPresence`) from evidence on the exception path (`GlassParticipation`). The catalog, worker metadata, dialog and GitHub handoff use the same result. Existing reports without the section retain their original summary. `LikelyOwner` is a compatibility projection, not an independent verdict. The report, evidence schema, rules and origin resolver have independent versions.

| Rule | Evidence and limits |
| --- | --- |
| `IP`, `THROW` | The instruction resolves to a Glass image, or an MSVC metadata image matches the first substantive component in the verified path. Neither proves the original cause of a rethrow. |
| `REVIEW` | Conflicting identity or a historical address match requires investigation. An unloaded image alone is not evidence of use after free. |
| `STACK` | Glass and another non-runtime component appear together. The path does not establish causation. |
| `SYSTEM`, `HOST`, `HOOK` | The recovered origin has a system path, matches the executable or matches a known hook heuristic. Names and paths do not authenticate images. |
| `EXTERNAL`, `LIMITED` | No Glass participation observed with adequate coverage, or insufficient information, respectively. |

The reader checks the saved x86/x64 instruction pointer. Stack evidence requires the exception thread and matching context. A capture-handler stack, missing frames, ambiguous aliases, incomplete inventory or an unconfirmed unwind end cannot establish a negative result. Raw candidates and debugger buckets never establish participation. The runtime strategy recognizes fail-fast subcodes and access operations; uncorroborated runtime paths remain unresolved. Exception disposition and process termination remain unknown without independent confirmation.

## Native snapshot and breadcrumbs

`GlassShared/include/GlassCrashUserStream.h` keeps the snapshot ABI at 256 bytes. The capture tier and actual dump flags use offsets 92 and 180; breadcrumb sequence and flags use 184 and 188; eight packed `{event, uptimeSeconds}` entries start at 192. The old reserved fields are interpreted as zero by existing snapshots. The process-local ring uses atomic updates and no allocation. The timestamp is `GetTickCount64()/1000` truncated to 24 bits (about 194 days). The truncated flag means that more than eight events have been recorded.

The recorded tier is 1 for thread info + unloaded modules + `MiniDumpWithoutOptionalData`, 2 for the same without that restriction, and 3 for `MiniDumpNormal`. Tier 3 retries once without the user stream if DbgHelp rejects it. The default is not full memory. Header/stream-based inference from third-party dumps is explicitly marked unverified. `dump-attempt` is copied before `MiniDumpWriteDump`; `dump-written` is recorded only after success and is therefore not in the dump just written. Breadcrumbs may record a failed or throttled attempt, but they are not proof of the original crash trigger.

## Verification

From the repository root:

```bash
dotnet run --project contributing/tests/crash-attribution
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

The portable symbol-progress harness exercises the checklist state machine, worker protocol, debugger output parsing and transfer events without Windows or network access:

```bash
dotnet run --project contributing/tests/crash-symbol-progress-harness/CrashSymbolProgressHarness.csproj
```

The contracts exercise the ABI, cdb script/markers, stack evidence, symbol archive handling, the hosted checklist/transfer layout, save/feedback wiring and WinDbg download boundaries. They do not replace building GlassSettings and GlassCompat on Windows or testing real dumps, WinDbg, the hosted picker and notification delivery there.
