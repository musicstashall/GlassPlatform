using System.Text.Json;
namespace GlassSettings.Services;

public static partial class CrashDumpReportService
{
    private static void Check(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException(scenario);
    }

    private static MinidumpModuleInfo Module(ulong address, string name, bool system = false) =>
        new(address, 0x1000, 0, 0, name, name, "", null, null, MinidumpReader.IsGlassModuleName(name), system, false);

    public static void Main()
    {
        var glass = Module(0x1000, "GlassCompat.dll");
        var dispatcher = Module(0x2000, "KERNELBASE.dll", true);
        var account = Module(0x3000, "AccountHealth.dll", true);
        var runtime = Module(0x4000, "ucrtbase.dll", true);
        var end = Module(0x5000, "ntdll.dll", true);
        MinidumpModuleInfo[] modules = [dispatcher, account, runtime, end];
        var ex = new MinidumpExceptionInfo(42, 0xE06D7363, 0, 0x2020, [0x19930520, 1, 0x3030, 0x3000]);
        var dump = new MinidumpMetadata("", 0, null, 0, 9, true, false, 1, 10, 0, 0, null, null, ex,
            modules, [], null, InventoryStatus: "Complete", ExceptionContextValid: true);
        var cdb = new CdbAnalysisData();
        cdb.RegistersLines.Add("GLASS_CTX=2a:00002020");
        cdb.FaultingStackLines.AddRange([
            "00001000 00004001 KERNELBASE!RaiseException",
            "00001080 00003001 ucrtbase!CxxThrowException",
            "00001100 00005001 AccountHealth!catch$45",
            "00001200 00000000 ntdll!RtlUserThreadStart+0x20"]);
        CrashAttribution Analyze(MinidumpMetadata d, bool handler = false) => AttributeCrash(d,
            FindModuleContaining(d.Modules, d.Exception!.ExceptionAddress), cdb, null, "taskhostw.exe", handler);
        var sample = Analyze(dump);
        Check(sample is { FailureClassification: "WindowsComponent", GlassParticipation: "NotObserved",
            ExceptionMetadataModule: "AccountHealth.dll", ProcessTermination: "Unknown" }, "AccountHealth rethrow");
        Check(Analyze(dump with { Modules = modules.Reverse().ToArray() }) == sample, "inventory order");
        Check(JsonSerializer.Deserialize<CrashAttribution>(JsonSerializer.Serialize(sample)) == sample, "round trip");
        Check(Analyze(dump, true).GlassParticipation == "Unknown", "capture handler");
        foreach (var status in new[] { "Partial", "Invalid", "Unknown" })
            Check(Analyze(dump with { InventoryStatus = status }).GlassPresence == "Unknown", $"incomplete inventory: {status}");
        var emptyAttribution = Analyze(dump with { Modules = [], InventoryStatus = "Empty" });
        Check(emptyAttribution.GlassPresence == "Absent" && !emptyAttribution.EvidenceLimitations.Contains("IncompleteInventory"),
            "empty inventory is complete but has no Glass modules");
        Check(Analyze(dump with { Exception = ex with { ThreadId = 99 } }).GlassParticipation == "Unknown", "wrong thread");
        var loaded = dump with { Modules = [glass, .. modules] };
        Check(Analyze(loaded).GlassInvolvement == "LoadedOnly", "presence is not participation");
        Check(Analyze(loaded with { Exception = ex with { ExceptionAddress = 0x1010 } }).RuleId == "IP", "direct");
        cdb.FaultingStackLines[2] = "00001100 00001001 AccountHealth!catch$45";
        cdb.FaultingStackLines.Insert(3, "00001120 00005001 GlassCompat!Hook");
        Check(Analyze(loaded).FailureClassification == "MixedComponentPath", "mixed");
        cdb.FaultingStackLines.RemoveAt(3);
        Check(Analyze(loaded).EvidenceConflict == "ModuleIdentityMismatch", "frame identity conflict");
        cdb.FaultingStackLines[2] = "00001100 00005001 AccountHealth!catch$45";
        cdb.FaultingStackWarning = "truncated";
        Check(Analyze(loaded).GlassParticipation == "Unknown", "truncated");
        Check(!MinidumpReader.IsGlassModuleName("GlassCompatBackup.dll"), "prefix");
        Check(MinidumpReader.IsGlassModuleName("gLaSsCoRe.DLL"), "case-insensitive known name");
        Check(MinidumpReader.IsGlassModuleName("OpenGlass.dll"), "OpenGlass name");
        MinidumpInventoryFixtures.Run();
        Check(FindModuleContaining([glass], 0x1000) == glass && FindModuleContaining([glass], 0x2000) == null, "bounds");
        Check(FindModuleContaining([glass, glass], 0x1001) == null, "overlap");
        var history = dump with { UnloadedModules = [new(0x1000, 0x1000, 0, 0, "", glass.BaseName, true)] };
        Check(Analyze(history).UnloadRelation == "HistoricalOnly", "unrelated unload");
        Check(Analyze(history with { Exception = ex with { ExceptionAddress = 0x1010 } }).UnloadRelation == "PriorIPRangeMatch", "old range");
        Console.WriteLine("PASS: attribution scenarios");
    }
}
