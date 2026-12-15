---
name: glass-crashdump-local
description: Local Windows crash dump (.dmp) and report (.report.txt) analysis via cdb.exe and Resolve-CrashReport.ps1 — !analyze, stack, RSDS-verified symbols, C:\Symbols, and GlassPlatform Reports/Crashes layout.
---

# Crashdump analysis for local Windows agents (`cdb.exe` + `Resolve-CrashReport.ps1`)

Applies to local Windows agents with access to `PowerShell`, WinDbg `cdb.exe`,
`DbgHelp.dll`, `C:\Symbols`, and local MSBuild outputs. For cloud/Linux agents
without Windows debuggers, use
[glass-crashdump-cloud](../glass-crashdump-cloud/SKILL.md).

## Temporary notes and verification matrices

For multi-stage investigations, keep a brief action/results log, technical
rationale, and verification matrix in `.agent-temp/<task>/`. `.agent-temp/` is
ignored by Git and must never be included in a commit, push, PR, or merge.
One-off `cdb.exe` logs belong only in `.claude/tmp/` (or `.agent-temp/`) and
must be deleted after analysis per repository hygiene rules.

## Documentation language prerequisite

Before creating or editing documentation, read the shared
[documentation standard](../../documentation.md). Chat replies are Russian;
documentation and skill prose are English. Before committing, review new prose
and run `python3 contributing/check_documentation.py`; before merging, repeat it
with `--base <merge-base-sha>` for the full PR.

## WHEN to use — mandatory

On any of these triggers this skill takes precedence over log guesswork:

- user sent a `.dmp`, a `.report.txt`, or a path to a dump/report;
- words: dump, crash, crashed, crashing, exception, FailFast, CFG, hang,
  `c000...`, `e0434352`, WER, `!analyze`;
- crashed `explorer.exe`, `GlassSettings.exe`, `GlassShellHost.exe`, or any
  process with GlassPlatform DLLs loaded;
- a fresh report in `%LOCALAPPDATA%\GlassPlatform\Reports\` or a fresh dump in
  `%LOCALAPPDATA%\GlassPlatform\Crashes\`, `%ProgramData%\GlassPlatform\Crashes\`,
  or `%LOCALAPPDATA%\CrashDumps\` — analyze the report/dump first, then logs.

## Step 0 — Find the report or dump, don't guess

1. If an explicit path was given — use it.
2. Otherwise inspect the freshest artifacts across GlassPlatform and Windows
   directories:

```powershell
# Dedicated GlassPlatform crash reports (never stored inside the dump folder)
Get-ChildItem "$env:LOCALAPPDATA\GlassPlatform\Reports\*.report.txt" -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 5 Name, LastWriteTime, Length

# GlassPlatform minidumps (user + machine-wide)
Get-ChildItem "$env:LOCALAPPDATA\GlassPlatform\Crashes\*.dmp", "$env:ProgramData\GlassPlatform\Crashes\*.dmp" -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 5 FullName, LastWriteTime, Length

# Windows WER / local user-mode dumps
Get-ChildItem "$env:LOCALAPPDATA\CrashDumps\*.dmp" -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 5 Name, LastWriteTime, Length
Get-ChildItem "C:\ProgramData\Microsoft\Windows\WER\ReportArchive\" -Directory -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 5 Name, LastWriteTime
```

3. Note on ignored processes: `%LOCALAPPDATA%\GlassPlatform\Crashes\ignore.txt`
   lists process names hidden from GlassSettings and skipped by report
   generation (applied to both user and `%ProgramData%` dump directories). Raw
   `.dmp` files for ignored processes can still exist on disk if not cleared.
4. If no report or dump exists — say so explicitly and do not invent a stack.
   Next: Event Viewer (Application) and `%LOCALAPPDATA%\GlassPlatform\Logs\`.

## Path A — Offline `.report.txt` resolution (`Resolve-CrashReport.ps1`)

Use this path when you have a `.report.txt` (from
`%LOCALAPPDATA%\GlassPlatform\Reports\` or a user Feedback / GitHub / Telegram
attachment) whose GlassPlatform frames still show `Module.dll+0xRVA`.

`contributing/tools/Resolve-CrashReport.ps1` verifies exact MSF 7.00 Stream 1
RSDS `GUID + Age` against local PDB roots and SymSrv stores, then resolves RVAs
(including inline frames and source `File:Line`) via native Win32 `DbgHelp.dll`.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File contributing/tools/Resolve-CrashReport.ps1 `
    -ReportPath "$env:LOCALAPPDATA\GlassPlatform\Reports\<name>.report.txt" `
    -SymbolRoots @(
        "Build\x64\Release",
        "Build\x86\Release",
        "Build\x64\Debug",
        "Build\x86\Debug"
    ) `
    -SymbolStore "C:\Symbols" `
    -Strict
```

Optional flags:

- `-OutputPath .claude/tmp/resolved.report.txt` — save annotated UTF-8 report
  (`  ==>  Module!Function+0xDisp [File:Line]`);
- `-Json` — emit `{ReportPath, Matches, ResolvedLookup, MissingGlassPdb}`;
- `-Strict` — exit with code **3** when any referenced Glass module lacks an
  exact RSDS-matched PDB.

Where local PDBs live:

1. **`C:\Symbols\<Name>.pdb\<RsdsId>\<Name>.pdb`** — shared machine-wide symbol
   cache. When symbol downloads are enabled in GlassSettings → System,
   GlassSettings automatically downloads the release's `GlassSymbols-{x64,x86}.zip`
   and extracts all 7 packaged native PDBs (`GlassCompat`, `GlassCore`,
   `WndCompat`, `ExplorerCompat`, `TaskbarCompat`, `UICompat`,
   `GlassSettings.Native`) straight into this SymSrv layout alongside Microsoft
   and OpenGlass PDBs.
2. **Local MSBuild outputs** — `Build\x64\Release\`, `Build\x86\Release\`,
   `Build\x64\Debug\`, `Build\x86\Debug\`.
3. **Packaged release archives** — `Build\GlassSetup\Release\GlassSymbols-x64.zip`
   / `GlassSymbols-x86.zip` or downloaded GitHub Release assets. Extract to a
   temporary directory and pass it in `-SymbolRoots` (or run
   `python3 contributing/tools/resolve_crash_report.py`, which reads `.zip`
   archives directly without extraction).

If `Resolve-CrashReport.ps1` reports `RSDS_MISMATCH` or `NOT_FOUND` for a Glass
module, stop and report the exact expected vs found RSDS IDs — never guess
source lines from a different build.

## Path B — Full minidump analysis via `cdb.exe`

Use this path whenever a `.dmp` file is present locally (especially for full
register/memory inspection, hangs, CLR FailFast, or verifying raw stack frames).

### Step 1 — Find `cdb.exe` dynamically (never hardcode the WinDbg version)

WinDbg is installed from Microsoft Store as package `Microsoft.WinDbg`.
`cdb.exe` lives inside the package and is not in `PATH`. Direct `Get-ChildItem`
on `C:\Program Files\WindowsApps` returns empty due to directory listing ACLs.
Always discover it dynamically:

```powershell
$pkg = Get-AppxPackage -Name Microsoft.WinDbg | Select-Object -First 1
if (-not $pkg) { throw "package Microsoft.WinDbg is not installed" }
$cdb = Join-Path $pkg.InstallLocation 'amd64\cdb.exe'
if (-not (Test-Path -LiteralPath $cdb)) { throw "cdb.exe not found in $($pkg.InstallLocation)" }
$cdb
```

The version segment inside `InstallLocation` changes whenever WinDbg updates;
hardcoding it is prohibited. Run `amd64\cdb.exe` for both x64 and x86 dumps.
Never launch `windbg.exe` / `WinDbgX.exe` (GUI) — only CLI `cdb.exe`.

### Step 2 — Configure symbols (`_NT_SYMBOL_PATH`) BEFORE launching `cdb.exe`

Without symbols the stack degrades to raw offsets like `ntdll!+0x12345`. Always
set `_NT_SYMBOL_PATH` in the environment **before** starting `cdb.exe`:

- Do **not** use `.symfix`, `.sympath`, or `.sympath+` inside `-c`: those
  commands consume the rest of the line, swallowing `; .reload` and preventing
  analysis from running.
- `C:\Symbols` is the machine-wide SymSrv cache shared by Microsoft symbols,
  OpenGlass symbols, and on-demand downloaded GlassPlatform PDBs.

For an **x64** dump:

```powershell
$env:_NT_SYMBOL_PATH = "srv*C:\Symbols*https://msdl.microsoft.com/download/symbols;Build\x64\Release;Build\x64\Debug"
```

For an **x86** dump (never mix bitnesses):

```powershell
$env:_NT_SYMBOL_PATH = "srv*C:\Symbols*https://msdl.microsoft.com/download/symbols;Build\x86\Release;Build\x86\Debug"
```

Use absolute paths to the repo's `Build\<arch>\<Config>` directories if the
working directory is not the repository root. If output contains
`*** ERROR: Symbol file could not be found`, fix the symbol path before drawing
conclusions.

A nearest symbol with a huge displacement (for example `WndCompat!__..._xmemory`
or an unrelated STL template) is not a valid frame — verify function boundaries
with `ln`. Delphi binaries have no PDB: reconstruct frames from function prolog
(`push` / `sub rsp` / `mov rbp,rsp`) and the return slot rather than bare `k`.

### Step 3 — Launch `cdb.exe`: one command chain, timeout 120 s, log to temp

Invoke with `&` (the path contains spaces), always end the command chain with
`; q`, use a 120-second timeout, and redirect verbose output to `.claude/tmp/cdb.log`
(delete the log after analysis per repository hygiene):

```powershell
& "$cdb" -z "D:\Path\To\explorer.1234.dmp" `
    -c ".reload /f; !analyze -v; .ecxr; k 50; lmvm GlassCompat; lmvm GlassCore; lmvm WndCompat; lmvm ExplorerCompat; lmvm TaskbarCompat; lmvm UICompat; lmvm GlassSettings_Native; lmvm GlassShellExt; q" |
    Out-File ".claude/tmp/cdb.log" -Encoding utf8
```

Rules:

- one `cdb.exe` invocation = full command chain, not one launch per command;
- for a hang, run `!analyze -hang` first instead of `!analyze -v`;
- for .NET FailFast / CLR exceptions (`GlassSettings.exe`), add `!pe; !clrstack`
  after `.ecxr` (if SOS loaded);
- if a companion `.report.txt` exists in `%LOCALAPPDATA%\GlassPlatform\Reports\`,
  also read its `[GLASS_STATE]` section (decoded `GlassCrashSnapshotV1` custom
  minidump stream `0x474C0001`).

## Step 4 — Parsing: what to extract

Required fields:

| Field | Where to look |
|---|---|
| `ExceptionCode` | `!analyze -v` header (`EXCEPTION_RECORD`) or `.report.txt` `[SUMMARY]` |
| Faulting module + offset | `FAULTING_IP`, `IMAGE_NAME`, `MODULE_NAME`, or `FaultingModule` |
| Guilty stack (top 10–15) | `STACK_TEXT` after `.ecxr` + `k 50` or `[FAULTING_THREAD_STACK]` |
| Module version and path | `lmvm <Module>` or `[GLASS_MODULES]` |
| Symbols OK? | No `ERROR: Symbol file could not be found` / `MATCHED` RSDS status |

Exception code map:

- `c0000409` / `FAST_FAIL_GUARD_ICALL_CHECK_FAILURE` — CFG violation (invalid
  indirect call, often a hook without `/guard:cf`);
- `c000027b` / `clr!ClrFailFastException` — .NET FailFast (root cause is higher
  in managed stack — inspect `!pe` / `[MANAGED_EXCEPTION]`);
- `c0000005` — Access Violation (null pointer / use-after-free — inspect exact
  faulting read/write/DEP address);
- `e0434352` — .NET exception (inspect `!pe`, `!clrstack`, or
  `[MANAGED_EXCEPTION]`);
- `80000003` — Breakpoint / forgotten `DebugBreak`.

## Step 5 — Tying to GlassProject

1. Check whether `GlassCompat!`, `GlassCore!`, `WndCompat!`, `ExplorerCompat!`,
   `TaskbarCompat!`, `UICompat!`, `GlassSettings_Native!`, or `GlassShellExt!`
   appears in `STACK_TEXT` / `[FAULTING_THREAD_STACK]`. If yes, jump directly to
   the resolved function and source file, and read that module's `README.md`.
2. Inspect `lmvm <our module>` (or `[GLASS_MODULES]`): verify path and version.
   Check whether the process loaded a fresh `Build\<arch>\<Config>` binary or a
   stale DLL from `Program Files` — stale DLLs are a common source of false
   stacks and RSDS mismatches.
3. Check `[GLASS_STATE]` / `[UNLOADED_MODULES]` (or live
   `Local\GlassPlatform.InjectMap` if investigating locally): if an unload or
   shutdown event was active (`StopEvent`, `HostShutdown`, `UnloadRequest`) or a
   Glass DLL was recently unloaded, read `GlassCompat/docs/GlassCompat-unload.md`
   before proposing any change (**do not break** `path=1` vs `BlockList`).
4. If none of our code appears in the stack, state honestly which foreign module
   crashed and check whether Glass DLLs were even loaded (`lm` / `[GLASS_MODULES]`)
   plus hooks (`glass-hooks` skill).
5. Do not blame CFG or CLR "by default" — only when exception codes and symbols
   confirm it.

## Step 6 — Required report format

End every analysis with this block:

```text
Dump / Report: <name, date>
Process: <exe, bitness>
ExceptionCode: <code + decoding>
Culprit: <module!function+offset [file:line]>
Stack (top): <up to 10 lines>
Symbols: OK / PARTIAL / NO (<what did not load or RSDS status>)
Our code: yes/no (<which module>)
Verdict: <1-2 sentences>
Next: <source/line or what to capture>
```

## Prohibitions

- Do not launch `windbg.exe` / `WinDbgX.exe` GUI.
- Do not draw culprit conclusions without RSDS-verified symbols loaded.
- Do not hardcode the WinDbg package version in paths.
- Do not invent a stack from the dump filename.
- Do not mix bitnesses: x86 dump → x86 PDBs (`Build\x86\*` or `GlassSymbols-x86.zip`).
- Keep one-off `cdb.exe` logs only in `.claude/tmp/` (or `.agent-temp/`) and
  delete them after analysis; never commit `.dmp`, `.report.txt`, or `.pdb` files.

See also: `glass-crashdump-cloud` (pure Python 3 offline resolver for cloud
agents), `glass-hooks` (whose hooks are in stack), `glass-workflow` (backup,
encoding, repo-hygiene), `build` (where fresh PDBs come from).
