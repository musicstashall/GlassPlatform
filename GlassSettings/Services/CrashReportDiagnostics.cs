namespace GlassSettings.Services;

public sealed record CrashReportModuleSymbolEvidence(
    string Module,
    string? Pdb,
    string? PdbId,
    string Status,
    string? Source,
    string? Detail);

public sealed record CrashReportDiagnosticSnapshot(
    string AnalysisQuality,
    string StackSource,
    IReadOnlyList<string> FallbackReasons,
    string CaptureSite,
    string GlassStreamStatus,
    string? GlassStreamError,
    string DumpTier,
    ulong DumpHeaderFlags,
    string? DumpSha256,
    string DumpHashStatus,
    string LikelyOwner,
    string OwnershipConfidence,
    IReadOnlyList<string> OwnershipEvidence,
    IReadOnlyList<CrashReportModuleSymbolEvidence> ModuleSymbols,
    string ManagedDiagnosticsStatus,
    IReadOnlyList<GlassCrashBreadcrumb> Breadcrumbs,
    uint BreadcrumbSequence,
    uint BreadcrumbFlags,
    string? CrashGuardStackPattern,
    int CdbPhysicalFrames,
    int CdbInlineFrames,
    int NativePhysicalFrames,
    int NativeInlineFrames,
    int RawCandidates,
    string? DumpFileName = null,
    bool StreamDirectoryValid = true,
    uint DeclaredStreamCount = 0,
    int ScannedStreamCount = 0,
    string? GlassInFaultingStackStatus = null,
    string? GlassLoadedStatus = null,
    CrashAttribution? Attribution = null);

/// <summary>Evidence-only helpers: a named debugger symbol is not proof of an exact PDB match.</summary>
internal static class CrashReportDiagnostics
{
    public static string Quality(int cdbPhysical, int nativePhysical, int rawCandidates, bool stackWarning, int inlineFrames = 0)
    {
        if (cdbPhysical >= 4 && !stackWarning)
            return "high";
        if (cdbPhysical >= 4 || nativePhysical >= 4 || (cdbPhysical > 0 && !stackWarning))
            return "medium";
        if (cdbPhysical > 0 || nativePhysical > 0 || rawCandidates > 0 || inlineFrames > 0)
            return "low";
        return "metadata-only";
    }

    public static string StackSource(int cdbPhysical, int nativePhysical, int rawCandidates, int cdbInline = 0, int nativeInline = 0) =>
        cdbPhysical > 0 ? "cdb" : nativePhysical > 0 ? "native DbgHelp"
            : cdbInline > 0 ? "cdb (inline only)" : nativeInline > 0 ? "native DbgHelp (inline only)"
            : rawCandidates > 0 ? "raw candidates (unverified)" : "none";

    public static string DumpTier(MinidumpMetadata meta)
    {
        if (meta.GlassSnapshot is { DumpTier: > 0 and <= 3 } snapshot)
            return $"Glass tier {snapshot.DumpTier} (recorded by CrashGuard)";
        if (meta.GlassSnapshot is { DumpTier: > 3 })
            return "unknown (invalid Glass tier value)";

        var flags = meta.MinidumpFlags;
        if ((flags & 0x2) != 0)
            return "full-memory flags present (capture writer not verified)";
        if ((flags & 0x1000) != 0 && (flags & 0x20) != 0)
            return (flags & 0x400) != 0
                ? "thread-info + unloaded modules + without-optional-data (tier 1-like; capture writer not verified)"
                : "thread-info + unloaded modules (tier 2-like; capture writer not verified)";
        if (meta.StreamTypes is { } types)
        {
            if (types.Contains(9u))
                return "memory64 stream present (full-memory-like; capture writer not verified)";
            if (types.Contains(17u) && types.Contains(14u))
                return "thread-info + unloaded streams present (tier 2-like; capture writer not verified)";
            if (flags == 0 && types.Contains(3u) && types.Contains(4u))
                return "MiniDumpNormal-like (header flags 0; tier not proven)";
        }
        return "unknown (header flags and/or streams do not identify a Glass tier)";
    }

    public static string BreadcrumbName(uint eventId) => eventId switch
    {
        1 => "guard-installed",
        2 => "guard-reasserted",
        3 => "guard-uninstalling",
        4 => "guard-uninstalled",
        5 => "VEH-entered",
        6 => "UEF-entered",
        7 => "dump-attempt",
        8 => "dump-throttled",
        9 => "dump-written",
        10 => "dump-failed",
        11 => "snapshot-built",
        12 => "reentry-blocked",
        13 => "guard-exception",
        _ => $"unknown({eventId})",
    };

    public static IReadOnlyList<CrashReportModuleSymbolEvidence> BuildModuleSymbols(
        MinidumpMetadata meta,
        GlassSymbolPrepareResult? glassSymbols,
        IReadOnlySet<string> namedModules,
        bool allowRemote)
    {
        var result = new List<CrashReportModuleSymbolEvidence>(meta.Modules.Count);
        foreach (var module in meta.Modules)
        {
            if (string.IsNullOrWhiteSpace(module.BaseName))
                continue;
            var named = namedModules.Contains(module.BaseName)
                || namedModules.Contains(Path.GetFileNameWithoutExtension(module.BaseName));
            if (glassSymbols?.Modules is not null && glassSymbols.Modules.TryGetValue(module.BaseName, out var observed))
            {
                result.Add(new(module.BaseName, module.PdbFileName, module.PdbId, observed.Status, observed.Source,
                    observed.Detail ?? (named ? "debugger named symbols; exact GUID/Age verified separately" : null)));
                continue;
            }

            var cachedPath = SymbolCacheService.TryGetCachedPdbPath(module.PdbFileName, module.PdbId);
            if (cachedPath is not null && File.Exists(cachedPath))
            {
                if (GlassSymbolDownloadService.TryReadPdbIdentity(cachedPath, out var actual)
                    && string.Equals(actual, module.PdbId, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(new(module.BaseName, module.PdbFileName, module.PdbId, "matched", "symbol cache", "PDB GUID/Age matched"));
                    continue;
                }
                result.Add(new(module.BaseName, module.PdbFileName, module.PdbId,
                    string.IsNullOrWhiteSpace(actual) ? "missing" : "mismatch", "symbol cache",
                    string.IsNullOrWhiteSpace(actual) ? "cached PDB identity could not be read" : $"expected {module.PdbId}; found {actual}"));
                continue;
            }

            if (string.IsNullOrWhiteSpace(module.PdbFileName) || string.IsNullOrWhiteSpace(module.PdbId))
            {
                result.Add(new(module.BaseName, module.PdbFileName, module.PdbId, named ? "named-only" : "not-requested",
                    named ? "debugger output (unverified)" : null, "no RSDS identity in dump"));
                continue;
            }

            if (GlassSymbolDownloadService.PackagedModuleNames.Contains(module.BaseName, StringComparer.OrdinalIgnoreCase))
            {
                var detail = glassSymbols?.DiagnosticNote;
                if (named)
                    detail = string.IsNullOrWhiteSpace(detail) ? "debugger named symbols; exact GUID/Age not verified"
                        : $"debugger named symbols; exact GUID/Age not verified; {detail}";
                result.Add(new(module.BaseName, module.PdbFileName, module.PdbId, "missing", null, detail));
                continue;
            }

            var note = named ? "debugger named symbols; exact GUID/Age not verified" : "not requested by Glass PDB resolver";
            if (allowRemote && !named)
                note += "; debugger symbol-server use is not verified for this module";
            result.Add(new(module.BaseName, module.PdbFileName, module.PdbId, named ? "named-only" : "not-requested",
                named ? "debugger output (unverified)" : null, note));
        }
        return result;
    }
}
