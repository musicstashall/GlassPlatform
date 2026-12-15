---
name: glass-crashdump-cloud
description: Cloud/Linux crash-report (.report.txt) and minidump (.dmp) analysis using the pure Python 3 MSF 7.00 PDB resolver, GitHub Release GlassSymbols archives, and Python 3 test suite.
---

# Crashdump analysis for cloud agents (Linux / pure Python 3)

Applies to cloud agents running in Linux or headless environments where Windows
debuggers (`cdb.exe`, `DbgHelp.dll`, PowerShell `Resolve-CrashReport.ps1`) are
unavailable. For local Windows analysis with `cdb.exe` and `Resolve-CrashReport.ps1`,
use [glass-crashdump-local](../glass-crashdump-local/SKILL.md).

## Temporary notes and verification matrices

For multi-stage investigations or resolver updates, keep a brief action/results
log, technical rationale, and verification matrix in `.agent-temp/<task>/`.
`.agent-temp/` is ignored by Git and must never be included in a commit, push,
PR, or merge. Keep permanent tests and tools outside the temporary directory.

## Documentation language prerequisite

Before creating or editing documentation, read the shared
[documentation standard](../../documentation.md). Chat replies are Russian;
documentation and skill prose are English. Before committing, review new prose
and run `python3 contributing/check_documentation.py`; before merging, repeat it
with `--base <merge-base-sha>` for the full PR.

## WHEN to use — mandatory

Use this skill first (before guessing from source code or logs) whenever:

- the user attaches or references a GlassPlatform `.report.txt` file (from
  `%LOCALAPPDATA%\GlassPlatform\Reports\`, Feedback dialog, GitHub issue, or
  Telegram);
- the user attaches a raw `.dmp` minidump in a cloud session without Windows
  tools;
- the task involves a crash, hang, exception, FailFast, CFG violation, codes
  `c0000409` / `c000027b` / `c0000005` / `e0434352`, or a crashed `explorer.exe`,
  `GlassSettings.exe`, `GlassShellHost.exe`, or hooked process;
- the task modifies offline crash-report resolution (`contributing/tools/resolve_crash_report.py`)
  or crash-report text contracts.

## Environment boundary (report honestly)

Cloud sandboxes run Linux without Windows `cdb.exe`, `DbgHelp.dll`, or
`Resolve-CrashReport.ps1`. Never claim that `cdb.exe` or Windows symbol engines
ran in a cloud sandbox.

- **Primary input**: a GlassPlatform `.report.txt` generated on Windows (either
  by the GlassCompat host auto-reporter or GlassSettings). It already contains
  unwound stacks, `[GLASS_STATE]`, and RSDS module tables; the Python 3 resolver
  symbolizes all `Module+0xRVA` frames offline against exact RSDS-matched PDBs.
- **Secondary input**: a raw `.dmp` file. `resolve_crash_report.py --dump` can
  parse `MDMP` headers, `SystemInfo`, `ExceptionStream`, `ModuleListStream`
  (RSDS), `GlassCrashSnapshotV1` (`0x474C0001`), faulting IP, and raw stack
  return-address candidates in pure Python 3, **without** Windows PE unwind-table
  (`RUNTIME_FUNCTION`) walking. If full optimized stack unwinding or CLR
  `!pe` / `!clrstack` inspection is required, ask for a `.report.txt` generated
  by GlassSettings or hand off to a local Windows agent using
  [glass-crashdump-local](../glass-crashdump-local/SKILL.md).

## Step 0 — Inventory artifacts and keep the repository clean

1. Locate the uploaded `.report.txt`, `.dmp`, `.pdb`, or `GlassSymbols-{x64,x86}.zip`
   files.
2. Never place crash reports, minidumps, `.pdb` files, or downloaded symbol ZIPs
   inside tracked directories. Use the OS temp directory or `.agent-temp/` for
   downloaded archives and annotated output.
3. Per `AGENTS.md`, after analyzing user-uploaded log/report files from the
   incoming-attachments directory, preserve necessary findings and delete the
   temporary incoming log files rather than accumulating copies in the workspace.

## Step 1 — Inspect the `.report.txt` before resolving symbols

Read the report sections in order:

- `[SUMMARY]` — `Engine`, `SymbolMode`, `Process` (exe + bitness), `Exception`,
  `AccessViolation`, `FaultingModule`, `GlassInFaultingStack`,
  `GlassLoadedInProcess`, `GlassUnloadedRecently`, `CaptureSite`, `LikelyOwner`.
- `[FAULTING_THREAD_STACK]` and `[RAW_STACK_CALL_CANDIDATES]` — check whether
  GlassPlatform frames are already symbolized (when the user had symbol downloads
  enabled in GlassSettings → System) or still appear as `Module.dll+0xRVA` /
  `Module+0xRVA`.
- `[GLASS_RELATED_THREADS]` — secondary threads containing Glass modules.
- `[GLASS_STATE]` — decoded `GlassCrashSnapshotV1` (`0x474C0001`): `CaptureSite`
  (`VEH` / `UEF` / `WER`), `Events` (`StopEvent`, `HostShutdown`, `UnloadRequest`,
  `Explorer`), `InjectMapSlot` (`kind`, `path`, `state`, `shutdownPhase`,
  `unloadResult`, `diagFlags`, `diagLifecycle`), `SubclassStats`, and
  `ExplorerCrashSeriesCount`.
- `[MANAGED_EXCEPTION]` — managed .NET exception details (for `GlassSettings.exe`).
- `[GLASS_MODULES]`, `[STACK_AND_HOOK_MODULES]`, `[UNLOADED_MODULES]`, and
  `[LOADED_MODULES]` — exact module versions, base addresses, paths, and CodeView
  RSDS identities (`pdb=<Name>.pdb id=<GUID_UPPER><AGE_HEX>`).

## Step 2 — Obtain RSDS-matching PDBs (never guess)

GlassPlatform GitHub Releases publish on-demand symbol archives containing the
exact 7 packaged native modules per architecture (`GlassCompat`, `GlassCore`,
`WndCompat`, `ExplorerCompat`, `TaskbarCompat`, `UICompat`,
`GlassSettings.Native`):

- `GlassSymbols-x64.zip`
- `GlassSymbols-x86.zip`

Every PDB is verified by its MSF 7.00 Stream 1 RSDS identity (`GUID + Age`)
before any RVA is resolved. Supply symbols to `resolve_crash_report.py` via any
combination of:

- `--symbols <path>` (repeatable): a `.pdb` file, a `.zip` archive
  (`GlassSymbols-x64.zip` / `GlassSymbols-x86.zip`), or a directory scanned
  recursively for `.pdb` and `.zip` files;
- `--symbol-store <dir>` (repeatable): a SymSrv layout directory
  (`<dir>/<Name>.pdb/<RsdsId>/<Name>.pdb`);
- `--github-release <tag|latest|auto>`: fetches `GlassSymbols-{x64,x86}.zip`
  from `musicstashall/GlassPlatform` GitHub Releases (override repository with
  `--github-repo`, architecture with `--arch x64|x86|both`, and cache location
  with `--cache-dir`).

## Step 3 — Run the pure Python 3 resolver

### Standard `.report.txt` resolution with a local ZIP or PDB directory

```bash
python3 contributing/tools/resolve_crash_report.py path/to/crash.report.txt \
  --symbols path/to/GlassSymbols-x64.zip \
  --strict
```

### Auto-fetch symbols from GitHub Releases and emit JSON

```bash
python3 contributing/tools/resolve_crash_report.py path/to/crash.report.txt \
  --github-release auto \
  --json \
  --strict
```

### Save an annotated report for detailed inspection

```bash
python3 contributing/tools/resolve_crash_report.py path/to/crash.report.txt \
  --github-release v2.0.0.42 \
  --out .agent-temp/crash/resolved.report.txt \
  --strict
```

### Inspect a single `.pdb` file's RSDS identity and MSF metadata

```bash
python3 contributing/tools/resolve_crash_report.py --inspect-pdb path/to/GlassCompat.pdb
```

### Fallback: inspect a raw `.dmp` directly in pure Python 3

```bash
python3 contributing/tools/resolve_crash_report.py --dump path/to/crash.dmp \
  --symbols path/to/GlassSymbols-x64.zip \
  --strict
```

Notes on CLI behavior (matching `contributing/tools/Resolve-CrashReport.ps1`):

- Annotated lines append `  ==>  <Module>!<Function>+0x<Disp> [<File>:<Line>]`
  (with `[inline] ... -> ...` chains when `S_INLINESITE` metadata is present).
- `--json` emits `{ReportPath, Matches, ResolvedLookup, MissingGlassPdb}`.
- `--strict` exits with code **3** when any referenced Glass module (`Glass*`,
  `WndCompat*`, `ExplorerCompat*`, `TaskbarCompat*`, `UICompat*`, `OpenGlass*`)
  lacks an exact RSDS-matched PDB. Missing Microsoft/system PDBs (`ntdll.dll`,
  `user32.dll`, etc.) do **not** trigger exit code 3.

## Step 4 — Verify RSDS status and decode exception signals

Check every row of `=== PDB RSDS MATCH SUMMARY ===` (or `Matches` in JSON):

- `MATCHED` — exact MSF 7.00 Stream 1 RSDS match confirmed. Trust resolved
  `S_GPROC32*` / `S_LPROC32*` names, C13 source file and line numbers, inline
  chains, and undecorated `S_PUB32` fallback symbols. Verify suspiciously large
  displacements before concluding they identify the exact statement.
- `RSDS_MISMATCH` — a PDB with the same filename exists, but its GUID or Age
  differs from the crashed binary. **Stop and report the exact expected vs found
  RSDS IDs**; never attribute source lines using a mismatched build.
- `NOT_FOUND` — no matching PDB was supplied for that module. If it is a Glass
  module, request the matching `GlassSymbols-{x64,x86}.zip` or exact build PDBs
  (private/local Debug builds are not on GitHub Releases).

Exception code map:

- `c0000409` / `FAST_FAIL_GUARD_ICALL_CHECK_FAILURE` — CFG violation (invalid
  indirect call, e.g. hook target without `/guard:cf` or corrupted function
  pointer).
- `c000027b` / `clr!ClrFailFastException` — .NET FailFast (inspect
  `[MANAGED_EXCEPTION]` or WinDbg `!pe` excerpt).
- `c0000005` — Access Violation (check `AccessViolation: READ/WRITE/DEP <addr>`
  for null dereference vs near-null offset vs use-after-free).
- `e0434352` — .NET CLR exception (inspect `[MANAGED_EXCEPTION]`).
- `80000003` — Breakpoint / `DebugBreak` / assertion trap.

## Step 5 — Tie findings back to GlassProject source

1. If a Glass module (`GlassCompat`, `GlassCore`, `WndCompat`, `ExplorerCompat`,
   `TaskbarCompat`, `UICompat`, `GlassSettings.Native`, `GlassShellExt`) appears
   in the faulting stack or `FaultingModule`, open the resolved source file and
   line directly in the repository and read that module's `README.md`.
2. Check `[GLASS_STATE]` and `[UNLOADED_MODULES]` for lifecycle races:
   - `StopEvent`, `HostShutdown`, or `UnloadRequest` signaled, or a Glass DLL in
     `[UNLOADED_MODULES]` → read `GlassCompat/docs/GlassCompat-unload.md` before
     proposing any fix (**do not break** `path=1` vs `BlockList`).
   - `ExplorerCrashSeriesCount > 0` → check `GlassCompat/src/HostShellWatchdog.cpp`.
3. Check `[GLASS_MODULES]` paths and versions to spot stale installations or
   mixed module versions.
4. If no Glass module appears in the stack (only loaded or absent), state
   honestly which external/hook module (`[STACK_AND_HOOK_MODULES]`) crashed, and
   do not blame CFG/CLR without matching exception codes and stack evidence.

## Step 6 — Required report format

End every crash analysis with this structured block (keeping parity with
[glass-crashdump-local](../glass-crashdump-local/SKILL.md)):

```text
Dump / Report: <filename, date>
Process: <exe, bitness>
ExceptionCode: <code + decoding>
Culprit: <module!function+offset [file:line]>
Stack (top): <up to 10 key frames>
Symbols: OK / PARTIAL / NO (<RSDS status per Glass module>)
Our code: yes/no (<which Glass module(s)>)
Verdict: <1-2 sentences>
Next: <source file:line to inspect or exact artifact needed>
```

## Step 7 — Testing changes to the Python 3 resolver

Whenever modifying `contributing/tools/resolve_crash_report.py` or crash-report
parsing contracts, run the Python 3 verification suites before committing:

```bash
python3 contributing/tests/test_resolve_crash_report.py
python3 contributing/tests/test_crash_report_contract.py
python3 contributing/check_documentation.py
```

## Prohibitions

- Do not resolve or cite source lines from an `RSDS_MISMATCH` PDB.
- Do not claim `cdb.exe`, `DbgHelp.dll`, or `Resolve-CrashReport.ps1` ran in a
  cloud Linux sandbox.
- Do not invent a stack trace from a dump filename or unresolved raw addresses.
- Do not commit `.dmp`, `.report.txt`, `.pdb`, or `GlassSymbols-*.zip` files to
  Git.
- Do not mix bitnesses (`x64` vs `x86` symbol archives).
