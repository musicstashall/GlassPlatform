using System.Globalization;
using System.Text.RegularExpressions;

namespace GlassSettings.Services;

// Immutable scalar projection shared by the report and the diagnostic JSON contract.
public sealed record CrashAttribution(
    string GlassPresence, string GlassParticipation, string GlassInvolvement,
    string FailureClassification, string ClassificationConfidence, string RuleId,
    string ExceptionOriginModule, string ExceptionMetadataModule, string OriginStrategy,
    string ModuleInventoryQuality, string UnloadInventoryQuality, string UnloadRelation,
    string StackRecoveryStatus, string ExceptionContext, string EvidenceConflict,
    string ExceptionDetail, string EvidenceSource, string GlassAtExceptionAddress,
    string GlassStackEvidence, string OriginConfidence, string GlassParticipationConfidence,
    string RecoveredExceptionPathModule, string DebuggerBucketModule, string ExceptionEvidenceQuality,
    string StackEvidenceQuality, string GlassPresenceConfidence, string CaptureOrigin, string CaptureMechanism,
    string ModuleIdentityBasis, string ExceptionAddressStatus, string StackNegativeEvidenceEligible,
    string ExceptionThread, string AnalyzedThread, string CapturePurpose, string EvidenceLimitations,
    int EvidenceSchemaVersion = 1, int ClassifierVersion = 1, int OriginResolverVersion = 1,
    string ProcessTermination = "Unknown", string ExceptionDisposition = "Unknown")
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Summary => $"{FailureClassification}: {ExceptionOriginModule}; Glass participation: {GlassParticipation} ({GlassInvolvement})";
}

public static partial class CrashDumpReportService
{
    private static ulong Hex(string? text) => ulong.TryParse(text?.Replace("`", "").Replace("'", "")
        .Replace("0x", "", StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber,
        CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static bool Contains(MinidumpUnloadedModuleInfo m, ulong pc) => m.BaseAddress != 0 &&
        m.BaseAddress <= ulong.MaxValue - m.SizeOfImage && pc >= m.BaseAddress && pc - m.BaseAddress < m.SizeOfImage;

    private static bool Dispatch(string name) => name.ToLowerInvariant() is
        "kernelbase.dll" or "ntdll.dll" or "kernel32.dll" or "ucrtbase.dll" or "vcruntime140.dll" or "clr.dll" or "coreclr.dll";

    private static bool IsInfrastructureFrame(MinidumpModuleInfo module, string symbol) => Dispatch(module.BaseName) &&
        Regex.IsMatch(symbol, @"(?i)(?:^|!)_?(?:RaiseException|CxxThrowException|RtlUserThreadStart|BaseThreadInitThunk|KiUserExceptionDispatcher|RtlDispatchException|RtlUnwindEx|RtlRaiseException|CxxFrameHandler\d*|RtlpExecuteHandlerForException)\b");

    private static CrashAttribution AttributeCrash(MinidumpMetadata dump, MinidumpModuleInfo? ip,
        CdbAnalysisData? cdb, NativeAnalysisData? native, string process, bool guard, HashSet<string>? stackNames = null)
    {
        var ex = dump.Exception;
        var pc = ex?.ExceptionAddress ?? dump.GlassSnapshot?.ExceptionAddress ?? 0UL;
        // Empty is a valid, complete loaded-module inventory with no modules;
        // it must produce Absent, not Unknown. Partial/Invalid remain incomplete.
        var complete = dump.InventoryStatus is "Complete" or "Empty";
        var loaded = dump.Modules.Any(m => m.IsGlass);
        var presence = loaded ? "Present" : complete ? "Absent" : "Unknown";
        var useCdb = cdb is not null && cdb.StackFrameCount > cdb.InlineStackFrameCount;
        var frames = new List<MinidumpModuleInfo>();
        var returns = new HashSet<ulong>();
        var substantive = new List<MinidumpModuleInfo>();
        var gaps = false;
        var conflict = false;
        var terminated = false;
        var context = false;
        ulong analyzedThread = 0;
        var truncated = false;
        var limits = new List<string>();
        if (useCdb && cdb is not null)
        {
            var registers = string.Join(" ", cdb.RegistersLines);
            var marker = Regex.Match(registers, @"(?i)GLASS_CTX=([\da-fA-F`]+):([\da-fA-F`]+)");
            analyzedThread = Hex(marker.Groups[1].Value);
            context = marker.Success && ex is not null && analyzedThread == ex.ThreadId &&
                Hex(marker.Groups[2].Value) == pc && pc != 0;
            var aliases = dump.Modules.SelectMany(m => new[] {m.BaseName, Path.GetFileNameWithoutExtension(m.BaseName),
                Path.GetFileNameWithoutExtension(m.BaseName).Replace('.', '_')}.Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(key => (key, m))).ToLookup(x => x.key, x => x.m, StringComparer.OrdinalIgnoreCase);
            var expectedPc = pc;
            foreach (var line in cdb.FaultingStackLines.Where(IsCdbStackFrame))
            {
                var token = CdbFrameModuleRegex.Match(line).Groups["module"].Value;
                var matches = aliases[token];
                var addressModule = FindModuleContaining(dump.Modules, expectedPc);
                var named = matches.Count() == 1 ? matches.First() : null;
                if (named is not null && addressModule is not null && named != addressModule) conflict = true;
                var resolved = addressModule ?? named;
                if (resolved is null) { gaps = true; conflict |= matches.Any(); }
                else
                {
                    frames.Add(resolved);
                    if (!IsInfrastructureFrame(resolved, line)) substantive.Add(resolved);
                }
                if (IsCdbInlineFrame(line)) continue;
                var ret = Regex.Match(line, @"^\s*(?:#?[\da-fA-F]{2,4}\s+)?(?:0x)?[\da-fA-F`']{8,}\s+((?:0x)?[\da-fA-F`']{8,})\s");
                terminated = ret.Success && Hex(ret.Groups[1].Value) == 0 &&
                    Regex.IsMatch(line, @"(?i)!(?:_?RtlUserThreadStart|_?BaseThreadInitThunk|_?RtlUserThreadStart@8)\b");
                expectedPc = ret.Success ? Hex(ret.Groups[1].Value) : 0;
                if (expectedPc != 0) returns.Add(expectedPc);
                if (!ret.Success) gaps = true;
            }
            truncated = !terminated && cdb.StackFrameCount >= 50;
            gaps |= cdb.FaultingStackWarning is not null;
        }
        else if (native is not null)
        {
            analyzedThread = native.FaultingTid;
            context = ex is not null && native.FaultingTid == ex.ThreadId && pc != 0 &&
                Hex(native.FaultingStack.FirstOrDefault(f => !f.IsInline)?.Pc) == pc;
            foreach (var frame in native.FaultingStack)
            {
                var address = Hex(frame.Pc);
                var m = FindModuleContaining(dump.Modules, address);
                if (m is null) gaps = true;
                else
                {
                    frames.Add(m);
                    if (!IsInfrastructureFrame(m, frame.Symbol)) substantive.Add(m);
                    conflict |= !string.IsNullOrEmpty(frame.Module) &&
                        !m.BaseName.Equals(frame.Module, StringComparison.OrdinalIgnoreCase) &&
                        !Path.GetFileNameWithoutExtension(m.BaseName).Equals(frame.Module, StringComparison.OrdinalIgnoreCase);
                }
                if (!frame.IsInline && address != pc) returns.Add(address);
            }
            terminated = native.FaultingStack.LastOrDefault()?.Symbol.Contains("RtlUserThreadStart", StringComparison.Ordinal) == true;
        }
        stackNames?.UnionWith(frames.Select(m => m.BaseName));
        context &= dump.ExceptionContextValid && !guard;
        if (context && ip is not null && frames.Count > 0 && !gaps && frames[0] != ip) conflict = true;
        var source = useCdb ? "cdb" : native is { FaultingStack.Count: > 0 } ? "DbgHelp" : "Unavailable";
        if (!complete) limits.Add("IncompleteInventory");
        if (!context) limits.Add("UnverifiedExceptionContext");
        if (!terminated) limits.Add("NoConfirmedStackEnd");
        if (gaps) limits.Add("UnresolvedFramesOrWarning");
        if (conflict) limits.Add("ConflictingIdentity");
        var eligible = context && complete && !gaps && !conflict && terminated && frames.Count > 0;
        var status = source == "Unavailable" ? native is { RawCandidates.Count: > 0 } ? "RawCandidatesOnly" : "Unavailable"
            : conflict ? "Conflicting" : truncated ? "Truncated" : eligible ? "Recovered" : "Partial";
        var inStack = context && !conflict && frames.Any(m => m.IsGlass);
        var direct = ip?.IsGlass == true && ex is not null;
        var history = dump.UnloadedModules.Where(m => m.IsGlass).ToArray();
        var oldIp = history.Any(m => Contains(m, pc));
        var oldReturn = context && complete && !conflict && returns.Any(r => history.Any(m => Contains(m, r)) &&
            dump.UnloadedModules.Count(m => Contains(m, r)) == 1 && FindModuleContaining(dump.Modules, r) is null);
        var unload = oldIp ? ip is not null || !complete || dump.UnloadedModules.Count(m => Contains(m, pc)) != 1
            ? "AmbiguousOrReused" : "PriorIPRangeMatch" : oldReturn ? "PriorReturnRangeMatch" : history.Length > 0
            ? "HistoricalOnly" : dump.UnloadStatus is "Complete" or "Empty" ? "NoneObserved" : "Unknown";
        var resolution = ResolveException(dump, ip, substantive, context && !conflict);
        var (strategy, detail, metadata, path, origin, glassOrigin) = resolution;
        var participation = direct || inStack ? "Observed" : eligible && ip is not null ? "NotObserved" : "Unknown";
        var kinds = new List<string>();
        if (direct) kinds.Add("FaultingInstructionInGlass");
        if (glassOrigin) kinds.Add("ExceptionOriginInGlass");
        if (inStack) kinds.Add("InFaultingStack");
        if (loaded) kinds.Add(participation == "NotObserved" ? "LoadedOnly" : "Loaded");
        if (history.Length > 0) kinds.Add(unload);
        var (category, rule) = direct || glassOrigin ? ("GlassPlatform", direct ? "IP" : "THROW")
            : conflict || oldIp || oldReturn ? ("Undetermined", "REVIEW")
            : inStack && path.Any(m => !m.IsGlass) ? ("MixedComponentPath", "STACK")
            : origin is { IsSystem: true } ? ("WindowsComponent", "SYSTEM")
            : origin is { IsKnownHook: true } ? ("ThirdPartyModule", "HOOK")
            : origin?.BaseName.Equals(process, StringComparison.OrdinalIgnoreCase) == true ? ("HostApplication", "HOST")
            : participation == "NotObserved" ? ("ExternalUnresolved", "EXTERNAL") : ("Undetermined", "LIMITED");
        return new(
            GlassPresence: presence,
            GlassParticipation: participation,
            GlassInvolvement: kinds.Count > 0 ? string.Join(", ", kinds) : participation == "Unknown" ? "Unknown" : "NoneObserved",
            FailureClassification: category,
            ClassificationConfidence: category == "Undetermined" ? "Unknown" : complete && !conflict ? "Medium" : "Low",
            RuleId: rule,
            ExceptionOriginModule: origin?.BaseName ?? "Unknown",
            ExceptionMetadataModule: metadata?.BaseName ?? "Unknown",
            OriginStrategy: strategy,
            ModuleInventoryQuality: dump.InventoryStatus,
            UnloadInventoryQuality: dump.UnloadStatus,
            UnloadRelation: unload,
            StackRecoveryStatus: status,
            ExceptionContext: guard ? "CaptureHandlerObserved" : context ? "Verified" : "Unverified",
            EvidenceConflict: conflict ? "ModuleIdentityMismatch" : "NoneDetected",
            ExceptionDetail: detail,
            EvidenceSource: source,
            GlassAtExceptionAddress: direct ? "Yes" : ip is not null && ex is not null ? "No" : "Unknown",
            GlassStackEvidence: inStack ? "Yes" : eligible ? "No" : "Unknown",
            OriginConfidence: origin is null ? "Unknown" : "Medium",
            GlassParticipationConfidence: participation == "Unknown" ? "Unknown" : "Medium",
            RecoveredExceptionPathModule: path.FirstOrDefault()?.BaseName ?? "Unknown",
            DebuggerBucketModule: BucketModule(cdb?.FailureBucketId),
            ExceptionEvidenceQuality: ex is null ? "Unavailable" : dump.ExceptionContextValid ? "ContextAvailable" : "RecordOnly",
            StackEvidenceQuality: eligible ? "High" : context && !conflict ? "Partial" : "Unknown",
            GlassPresenceConfidence: complete ? "Medium" : loaded ? "Low" : "Unknown",
            CaptureOrigin: dump.GlassSnapshot is null ? "Unknown" : "GlassSnapshot",
            CaptureMechanism: dump.GlassSnapshot?.CaptureSite switch { 1 => "VEH", 2 => "UEF", _ => "Unknown" },
            ModuleIdentityBasis: "Dump range and exact name; system path and hook names are heuristic",
            ExceptionAddressStatus: pc == 0 ? "AddressUnavailable" : ip is not null ? "Resolved" : complete ? "OutsideLoadedModules" : "InventoryIncompleteOrAmbiguous",
            StackNegativeEvidenceEligible: eligible ? "Yes" : "No",
            ExceptionThread: ex?.ThreadId.ToString() ?? "Unknown",
            AnalyzedThread: analyzedThread == 0 ? "Unknown" : analyzedThread.ToString(),
            CapturePurpose: ex is null ? "Unknown" : "ExceptionSnapshot",
            EvidenceLimitations: limits.Count == 0 ? "NoneDetected" : string.Join(", ", limits));
    }

    private static string BucketModule(string? bucket)
    {
        var match = Regex.Match(bucket ?? "", @"(?i)(?:^|_)([a-z0-9.-]+\.(?:dll|exe))!");
        return match.Success ? match.Groups[1].Value : "Unknown";
    }

    private sealed record ExceptionResolution(string Strategy, string Detail, MinidumpModuleInfo? Metadata,
        MinidumpModuleInfo[] Path, MinidumpModuleInfo? Origin, bool GlassOrigin);

    private static ExceptionResolution ResolveException(MinidumpMetadata dump, MinidumpModuleInfo? ip,
        List<MinidumpModuleInfo> frames, bool verified)
    {
        var ex = dump.Exception;
        var direct = ip?.IsGlass == true && ex is not null;
        var parameters = ex?.Parameters ?? Array.Empty<ulong>();
        var strategy = ex?.ExceptionCode switch
        {
            0xE06D7363 => "MSVC", 0xC0000005 => "AccessViolation", 0xC0000006 => "InPageError",
            0xC0000409 or 0xC0000602 => "FailFast", 0xC0000374 => "HeapCorruption",
            0xC00000FD => "StackOverflow", 0xE0434352 => "CLR", 0xC000041D => "Callback",
            0xC000001D => "IllegalInstruction", 0x80000003 => "Breakpoint", _ => "Unknown"
        };
        var detail = "Unknown";
        if (strategy is "AccessViolation" or "InPageError" && parameters.Count >= 2)
            detail = (parameters[0] switch { 0 => "Read", 1 => "Write", 8 => "Execute", _ => "Unknown" }) + $" at 0x{parameters[1]:X}";
        if (strategy == "FailFast" && parameters.Count > 0) detail = $"Subcode 0x{parameters[0]:X}";
        MinidumpModuleInfo? metadata = null;
        if (strategy == "MSVC" && !dump.Is64BitProcess && parameters.Count == 3 &&
            parameters[0] is >= 0x19930520 and <= 0x19930522 && parameters[2] <= uint.MaxValue)
            metadata = FindModuleContaining(dump.Modules, parameters[2]);
        if (strategy == "MSVC" && dump.Is64BitProcess && parameters.Count == 4 &&
            parameters[0] is >= 0x19930520 and <= 0x19930522 && parameters[2] != 0)
        {
            var candidate = FindModuleContaining(dump.Modules, parameters[2]);
            if (candidate?.BaseAddress == parameters[3]) metadata = candidate;
        }
        var path = verified ? frames.Distinct().ToArray() : Array.Empty<MinidumpModuleInfo>();
        var corroborated = metadata is not null && path.FirstOrDefault() == metadata;
        var origin = direct ? ip : corroborated ? metadata : strategy is "AccessViolation" or "IllegalInstruction" or "InPageError"
            && ip is not null && !Dispatch(ip.BaseName) ? ip : null;
        var glassOrigin = corroborated && metadata!.IsGlass;
        return new(strategy, detail, metadata, path, origin, glassOrigin);
    }

    private static readonly Regex CdbStackFrameRegex = new(
        @"^(?:#?[ \t]*[0-9A-Fa-f]{2,}[ \t]+(?:0x)?[0-9A-Fa-f`']{8,}[ \t]+\S|(?:0x)?[0-9A-Fa-f`']{8,}[ \t]+(?:0x)?[0-9A-Fa-f`']{8,}[ \t]+\S|\(Inline Function\)[ \t]+(?:0x)?[0-9A-Fa-f`'-]{8,}[ \t]+\S)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CdbFrameModuleRegex = new(
        @"(?:^|[ \t:])(?<module>[A-Za-z0-9_.-]+)(?:!|\+(?:0x)?[0-9A-Fa-f]+\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private sealed class CdbAnalysisData
    {
        public string RawAnalyzeExcerpt { get; set; } = string.Empty;
        public string? FailureBucketId { get; set; }
        public string? ImageName { get; set; }
        public string? ModuleName { get; set; }
        public string? SymbolName { get; set; }
        public List<string> RegistersLines { get; } = [];
        public List<string> FaultingStackLines { get; } = [];
        public List<string> DisasmLines { get; } = [];
        public List<string> GlassThreadBlocks { get; } = [];
        public List<string> ManagedLines { get; } = [];
        public bool ManagedDiagnosticsRequested { get; set; }
        public string ManagedDiagnosticsStatus { get; set; } = "not requested";
        public string? FaultingStackWarning { get; set; }
        public int StackFrameCount => FaultingStackLines.Count(IsCdbStackFrame);
        public int InlineStackFrameCount => FaultingStackLines.Count(IsCdbInlineFrame);
    }

    private sealed class NativeFrame
    {
        public string Pc { get; set; } = string.Empty;
        public string Module { get; set; } = string.Empty;
        public string Rva { get; set; } = string.Empty;
        public bool IsGlass { get; set; }
        public bool IsInline { get; set; }
        public string Symbol { get; set; } = string.Empty;
        public string Disp { get; set; } = string.Empty;
        public string? File { get; set; }
        public int Line { get; set; }
    }

    private sealed class NativeRawCandidate
    {
        public string Sp { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string Module { get; set; } = string.Empty;
        public string Rva { get; set; } = string.Empty;
        public bool IsGlass { get; set; }
        public bool CallVerified { get; set; }
        public string Symbol { get; set; } = string.Empty;
        public string Disp { get; set; } = string.Empty;
    }

    private sealed class NativeGlassThread
    {
        public uint Tid { get; set; }
        public List<NativeFrame> Frames { get; } = [];
    }

    private sealed class NativeAnalysisData
    {
        public string Arch { get; set; } = "x64";
        public int ThreadCount { get; set; }
        public uint FaultingTid { get; set; }
        public string CodeBytesSource { get; set; } = string.Empty;
        public string CodeBytes { get; set; } = string.Empty;
        public List<(string Name, string Value)> Registers { get; } = [];
        public List<NativeFrame> FaultingStack { get; } = [];
        public List<NativeRawCandidate> RawCandidates { get; } = [];
        public List<NativeGlassThread> GlassThreads { get; } = [];
    }

    private static MinidumpModuleInfo? FindModuleContaining(IReadOnlyList<MinidumpModuleInfo> modules, ulong addr)
    {
        if (addr == 0)
            return null;
        MinidumpModuleInfo? match = null;
        foreach (var m in modules)
        {
            if (m.SizeOfImage == 0 || m.BaseAddress == 0 ||
                addr < m.BaseAddress || addr - m.BaseAddress >= m.SizeOfImage)
                continue;
            if (match is not null || m.BaseAddress > ulong.MaxValue - m.SizeOfImage)
                return null; // Ambiguous or malformed range: never select by list order.
            match = m;
        }
        return match;
    }

    private static bool IsCdbStackFrame(string line) => CdbStackFrameRegex.IsMatch(line.TrimStart());

    private static bool IsCdbInlineFrame(string line) =>
        line.TrimStart().StartsWith("(Inline Function)", StringComparison.Ordinal) && IsCdbStackFrame(line);
}
