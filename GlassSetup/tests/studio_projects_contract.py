#!/usr/bin/env python3
"""Contract checks for the `.glassproj` format and the studio workspace.

The format is defined twice on purpose: once in code (`Services/Project/*`) and
once in `docs/ProjectFormat.md`, so a reader does not have to parse C#. This test
keeps the two in step and pins the invariants that the archive must not lose:

Contract:
- one zip archive, `.glassproj`, format v2, entries `project.json`, `tree.json`,
  `traces/<id>.<mode>.trace`, `patches/<name>`, unknown entries round-trip;
- ids address nodes, never handles; unknown trace names make the project invalid;
- the loader refuses unsafe names (zip-slip, absolute, duplicates) and archives
  over the limits; the writer goes through a temporary file and a move;
- a trace file starts with the `GST1` magic and a 148-byte record body (v3;
  a v2 file with 144-byte and a v1 file with 120-byte records still open);
- the workspace is `%TEMP%\\GlassPlatform\\GlassUIStudio\\<pid>`, one draft per
  instance, `session.json` for routing, sweep on start;
- the registry holds the settings, the ten recent projects and the association.

The file-name rules are mirrored below from `StudioProjectFormat` so their
behaviour is checked, not only their presence in the source.
"""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


FORMAT_CS = read("GlassUIStudio/Services/Project/StudioProjectFormat.cs")
JSON_CS = read("GlassUIStudio/Services/Project/ProjectJson.cs")
TRACE_CS = read("GlassUIStudio/Services/Project/TraceDocument.cs")
WORKSPACE_CS = read("GlassUIStudio/Services/Project/ProjectWorkspace.cs")
COPY_CS = read("GlassUIStudio/Services/Project/ProjectWorkingCopy.cs")
INDEX_CS = read("GlassUIStudio/Services/Project/ProjectIndex.cs")
MAP_CS = read("GlassUIStudio/Services/Project/WindowMap.cs")
ROUTER_CS = read("GlassUIStudio/Services/Project/StudioInstanceRouter.cs")
ASSOC_CS = read("GlassUIStudio/Services/StudioFileAssociation.cs")
RECENT_CS = read("GlassUIStudio/Services/StudioRecentProjects.cs")
SETTINGS_CS = read("GlassUIStudio/Services/StudioSettings.cs")
DOC = read("GlassUIStudio/docs/ProjectFormat.md")
ACCEPTANCE = read("GlassUIStudio/docs/StudioAcceptance.md")
README = read("GlassUIStudio/README.md")

checks = 0


def check(condition: bool, message: str) -> None:
    global checks
    assert condition, message
    checks += 1


# --- mirror of StudioProjectFormat.IsSafeEntryName -------------------------

def is_safe_entry_name(name: str) -> bool:
    if not name or len(name) > 4096:
        return False
    if "\\" in name:
        return False
    if name.startswith("/") or (len(name) > 1 and name[1] == ":"):
        return False
    for part in name.split("/"):
        if part in ("", ".", ".."):
            return False
        if part.endswith(".") or part.endswith(" "):
            return False
    return True


# --- mirror of StudioProjectFormat.IsWindowId / trace entry parsing ---------

def is_window_id(value: str) -> bool:
    if not value or len(value) > 64:
        return False
    return all(ch.isalnum() or ch in "_-" for ch in value)


TRACE_MODES = {0: "default", 1: "hover", 2: "scroll", 3: "select", 4: "custom"}


def parse_trace_entry_name(name: str) -> tuple[str, int] | None:
    if not name.startswith("traces/"):
        return None
    file_name = name[len("traces/"):]
    if "/" in file_name or not file_name.endswith(".trace"):
        return None
    stem = file_name[: -len(".trace")]
    dot = stem.rfind(".")
    if dot <= 0:
        return None
    mode_name = stem[dot + 1:]
    modes = {label: code for code, label in TRACE_MODES.items()}
    if mode_name not in modes:
        return None
    window_id = stem[:dot]
    if not is_window_id(window_id):
        return None
    return window_id, modes[mode_name]


# --- 1. format constants ---------------------------------------------------

check('public const string Extension = ".glassproj";' in FORMAT_CS, "extension constant")
check('public const string FormatName = "GlassStudio.Project";' in FORMAT_CS, "manifest format name")
check('public const string TreeFormatName = "GlassStudio.Tree";' in FORMAT_CS, "tree format name")
check("public const int Version = 2;" in FORMAT_CS, "format version 2")
check('private const string ManifestEntry = "project.json";' in FORMAT_CS, "manifest entry name")
check('private const string TreeEntry = "tree.json";' in FORMAT_CS, "tree entry name")
check('private const string TracesPrefix = "traces/";' in FORMAT_CS, "traces prefix")
check('private const string PatchesPrefix = "patches/";' in FORMAT_CS, "patches prefix")

# The document must name the same fixed strings: a renamed entry in code without
# the document (or the other way round) is a broken contract for other tools.
for token in (".glassproj", "GlassStudio.Project", "GlassStudio.Tree",
              "`project.json`", "`tree.json`", "`traces/<id>.<mode>.trace`",
              "`patches/<name>`", "`version: 2`"):
    check(token in DOC, f"document names {token}")

# --- 2. capture modes ------------------------------------------------------

for code, label in TRACE_MODES.items():
    check(f'{code} => "{label}.trace",' in FORMAT_CS, f"mode {code} -> {label}.trace")
    check(f"`{code} {label}`" in DOC, f"document lists mode {code} {label}")

# --- 3. ids instead of handles --------------------------------------------

check("public static bool IsWindowId(string id)" in FORMAT_CS, "id validator exists")
check("c == '_' || c == '-'" in FORMAT_CS, "id alphabet")
check("id.Length > 64" in FORMAT_CS, "id length limit")
check("Hwnd/SiblingIndex v1" in JSON_CS, "v1 handle addressing is documented as dropped in the model")
check("Hwnd" not in JSON_CS.split("public sealed class TreeSnapshot")[1].split("public sealed class StudioSessionInfo")[0],
      "tree snapshot does not carry handles")
check("Key in" in MAP_CS or "ключ" in MAP_CS, "map matching key is explained")
check("(normalised class, controlId)" in DOC, "document states the matching key")
check("title" in DOC and "not part of the key" in DOC, "document states the title is not a key")

# --- 4. entry-name rules ---------------------------------------------------

check("if (name.Contains('\\\\'))" in FORMAT_CS, "backslash separator refused")
check('error = "backslash separator";' in FORMAT_CS, "backslash error reported")
check("name.StartsWith('/') || (name.Length > 1 && name[1] == ':')" in FORMAT_CS,
      "absolute name refused")
check('if (part.Length == 0 || part == "." || part == "..")' in FORMAT_CS, "empty/parent segment refused")
check("part.EndsWith('.') || part.EndsWith(' ')" in FORMAT_CS, "trailing dot/space refused")
check("|| !fileName.EndsWith(\".trace\", StringComparison.Ordinal)" in FORMAT_CS,
      "flat trace name required")
check("fileName.Contains('/')" in FORMAT_CS, "nested trace directories refused")

for unsafe in ("../evil", "traces/../x.trace", "/abs", "C:/abs", "a\\b", "dir/", "./x",
               "traces/w1.default.trace/", "trail./x", "space /x"):
    check(not is_safe_entry_name(unsafe), f"model refuses unsafe entry {unsafe!r}")
for safe in ("project.json", "tree.json", "traces/w0001.hover.trace", "patches/a.glasspatch",
             "extra/notes.txt"):
    check(is_safe_entry_name(safe), f"model accepts safe entry {safe!r}")

for name, expected in (
    ("traces/w0001.default.trace", ("w0001", 0)),
    ("traces/W-2_x.scroll.trace", ("W-2_x", 2)),
    ("traces/w1.custom.trace", ("w1", 4)),
):
    check(parse_trace_entry_name(name) == expected, f"model parses {name!r}")
for name in ("traces/w1.other.trace", "traces/w1.trace", "traces/sub/w1.default.trace",
             "traces/w 1.hover.trace", "work/w1.default.trace", "traces/.default.trace"):
    check(parse_trace_entry_name(name) is None, f"model refuses trace entry {name!r}")

check("if (!TryParseTraceEntryName(name, out _, out _))" in FORMAT_CS,
      "loader validates trace names")
check('error = $"unknown trace kind: {name}";' in FORMAT_CS, "unknown trace kind reported")
check("foreach (var (name, _) in bundle.Traces)\n            if (!IsSafeEntryName(name, out _) || "
      "!TryParseTraceEntryName(name, out _, out _))" in FORMAT_CS,
      "writer validates trace names too")
check("name.IndexOfAny(['/', '\\\\']) >= 0" in FORMAT_CS, "patch file name must be flat")

# --- 5. loader hardening ---------------------------------------------------

check("public const int MaxEntries = 100_000;" in FORMAT_CS, "entry count limit")
check("public const long MaxEntryBytes = 512L * 1024 * 1024;" in FORMAT_CS, "entry size limit")
check("public const long MaxTotalBytes = 2L * 1024 * 1024 * 1024;" in FORMAT_CS, "archive size limit")
check("public const int MaxJsonBytes = 64 * 1024 * 1024;" in FORMAT_CS, "json size limit")
check("if (!seen.Add(entry.FullName))" in FORMAT_CS, "duplicate entries refused")
check('error = $"duplicate entry: {entry.FullName}";' in FORMAT_CS, "duplicate reported")
check("if (entry.Length > MaxEntryBytes)" in FORMAT_CS, "entry size enforced")
check("if (total > MaxTotalBytes)" in FORMAT_CS, "archive size enforced")
check("if (zip.Entries.Count > MaxEntries)" in FORMAT_CS, "entry count enforced")
check('error = "project.json is missing";' in FORMAT_CS, "manifest required")
check('error = "tree.json is missing";' in FORMAT_CS, "tree required")
check('error = $"unsupported project: {manifest.Format} v{manifest.Version}";' in FORMAT_CS,
      "unsupported manifest refused")
check('error = $"unsupported tree snapshot: {tree.Format} v{tree.Version}";' in FORMAT_CS,
      "unsupported tree refused")
check("if (string.IsNullOrWhiteSpace(bundle.Manifest.TargetExe))" in FORMAT_CS,
      "target exe required on save")
check("if (Encoding.UTF8.GetByteCount(json) > StudioProjectFormat.MaxJsonBytes)" in JSON_CS,
      "json limit enforced while parsing")
check("catch (JsonException ex)" in JSON_CS, "invalid json reported as an error")

for token in ("100 000", "512 MiB", "2 GiB", "64 MiB", "duplicate", "backslash"):
    check(token in DOC, f"document states the limit/rule {token}")

# --- 6. atomic save and round-trip ----------------------------------------

check('var temp = filePath + ".write." + Environment.ProcessId + "." + Environment.TickCount64;'
      in FORMAT_CS, "temporary file name is per process")
check("File.Move(temp, filePath, overwrite: true);" in FORMAT_CS, "move over the target")
check("TryDelete(temp);" in FORMAT_CS, "temporary file is always removed")
check("foreach (var (name, data) in bundle.Unknown.OrderBy(u => u.EntryName, StringComparer.Ordinal))"
      in FORMAT_CS, "unknown entries are written back")
check("result.Unknown.Add((entry.FullName, data));" in FORMAT_CS, "unknown entries are collected")
check(COPY_CS.count("foreach (var (entryName, data) in bundle.Unknown)") == 1 and
      COPY_CS.count("in bundle.Unknown)") >= 1, "working copy keeps unknown entries")
check('"patches/" + fileName' in COPY_CS, "working copy restores the patches prefix")
check("Preserved verbatim" in DOC, "document states unknown entries round-trip")
check("source-generated model" in DOC, "document states unknown fields are not preserved")

# --- 7. trace file contract ------------------------------------------------

check('public const string FormatName = "GlassStudio.Trace";' in TRACE_CS, "trace format name")
check("public const int Version = 3;" in TRACE_CS, "trace version")
check("private const uint Magic = 0x31545347;" in TRACE_CS, "trace magic")
check("private const int RecordSize = 148;" in TRACE_CS, "trace record size")
check("private const int LegacyRecordSize = 120;" in TRACE_CS, "legacy v1 record size")
check("private const int BeforeThemeRecordSize = 144;" in TRACE_CS, "legacy v2 record size")
check("public const int Version = 3;" in TRACE_CS, "trace body version v3")
check("public const int LegacyVersion = 1;" in TRACE_CS, "legacy v1 body version")
check("public const int BeforeThemeVersion = 2;" in TRACE_CS, "legacy v2 body version")
check("private const int MaxEntryCount = 1_000_000;" in TRACE_CS, "trace entry limit")
check("public long CaptureTick64 { get; set; }" in TRACE_CS, "trace header keeps the time anchor")
check("public DateTime CapturedUtc { get; set; }" in TRACE_CS, "trace header keeps the wall-clock anchor")
check("BitConverter.ToUInt32(data, 0) != 0x31545347" in FORMAT_CS, "loader checks the magic")
check("`GST1`" in DOC and "148-byte" in DOC and "1 000 000" in DOC,
      "document states magic, record size and limit")

# --- 8. workspace, routing and sweep --------------------------------------

check('Path.Combine(Path.GetTempPath(), "GlassPlatform", "GlassUIStudio")' in WORKSPACE_CS,
      "workspace base path")
check('var root = Path.Combine(BaseRoot, Environment.ProcessId.ToString());' in WORKSPACE_CS,
      "one root per process")
check('var dir = Path.Combine(InstanceRoot, "free", safeExe + "." + arch.ToLowerInvariant());'
      in WORKSPACE_CS, "free draft keyed by exe and arch")
check('root = Path.Combine(BaseRoot, Environment.ProcessId + "_" + Environment.TickCount64);'
      in WORKSPACE_CS, "fallback root is still unique")
check("public readonly record struct SweepReport(int Scanned, int Removed, int Kept, int Failed);"
      in WORKSPACE_CS, "sweep report shape")
check('"workspace sweep: removed=' in WORKSPACE_CS, "sweep summary log")
check("return process.StartTime.ToUniversalTime().Ticks == session.OwnerStartTicks;" in ROUTER_CS,
      "routing rejects reused pids")
check("public long OwnerStartTicks { get; set; }" in JSON_CS, "session card carries the start time")
check("public static string NormalizeProjectPath(string path)" in ROUTER_CS, "path comparison")
check("StringComparison.OrdinalIgnoreCase" in ROUTER_CS, "path comparison ignores case")

for token in ("`session.lock`", "`session.json`", "`project\\`", "`draft\\`", "`free\\<exe>.<arch>\\`",
              "`%TEMP%\\GlassPlatform\\GlassUIStudio\\<pid>\\`"):
    check(token in DOC, f"document describes {token}")
check("workspace sweep: removed=" in DOC, "document shows the sweep summary")

# --- 9. registry and association ------------------------------------------

check('public const string SubKey = @"Software\\StanislavKa\\GlassPlatform\\GlassUIStudio";'
      in SETTINGS_CS, "settings key")
check("public const int MaxCount = 10;" in RECENT_CS, "ten recent projects")
check("Registry.CurrentUser" in RECENT_CS, "recent projects are per user")
check("HKCU" in DOC and "at most 10" in DOC, "document states the recent projects rule")
check("GlassPlatform.StudioProject" in ASSOC_CS and "GlassPlatform.StudioProject" in DOC,
      "prog id in code and document")
check("SHChangeNotify" in ASSOC_CS, "shell notification after association")
check("per user, never elevated" in DOC or "per-user" in DOC, "document states per-user association")

# --- 10. documents are reachable ------------------------------------------

check("[ProjectFormat.md](docs/ProjectFormat.md)" in README, "README links the format document")
check("[StudioAcceptance.md](docs/StudioAcceptance.md)" in README, "README links the acceptance matrix")
check("## 1. Open and Save split sections" in ACCEPTANCE, "acceptance covers open/save")
check("## 6. HUD ownership" in ACCEPTANCE, "acceptance covers HUD ownership")
check("## 8. What this pass does not cover" in ACCEPTANCE, "acceptance states its bounds")
check("Apply is" in ACCEPTANCE and "stub" in ACCEPTANCE, "acceptance keeps Apply a stub")
check("installer" in ACCEPTANCE, "acceptance keeps the installer out of scope")

print(f"studio_projects_contract: {checks} checks passed")
