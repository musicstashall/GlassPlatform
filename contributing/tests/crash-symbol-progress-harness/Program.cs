using System.Text;
using GlassSettings.Services;

internal static class Program
{
    private static int Main()
    {
        try
        {
            Protocol();
            Checklist();
            Debugger();
            Transfer();
            Native();
            Companion();
            Console.WriteLine("PASS: crash checklist, symbol progress protocol, debugger parsing, transfer events and legacy companion cleanup");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void Protocol()
    {
        var expected = new CrashDumpAnalysisProgress(CrashDumpAnalysisStage.Symbols, 37, "CrashReportDialog_SymbolDownload",
            "GlassSymbols-x64.zip", 63, 63_000, 100_000, true);
        Check(CrashDumpProgressProtocol.TryDecode(CrashDumpProgressProtocol.Encode(expected), out var actual), "roundtrip failed");
        Check(actual == expected, "extended fields changed");
        var legacy = "GLASS_REPORT_PROGRESS 2 25 " + Convert.ToBase64String(Encoding.UTF8.GetBytes("legacy"));
        Check(CrashDumpProgressProtocol.TryDecode(legacy, out var old) && old?.Detail == "legacy" && old.TransferActive is null, "legacy protocol");
        Check(!CrashDumpProgressProtocol.TryDecode("GLASS_REPORT_PROGRESS 8 25 -", out _), "invalid stage accepted");
        Check(!CrashDumpProgressProtocol.TryDecode("GLASS_REPORT_PROGRESS 2 101 -", out _), "invalid percent accepted");
        Check(!CrashDumpProgressProtocol.TryDecode("GLASS_REPORT_PROGRESS 2 25 ||101|-|-|1", out _), "transfer percent not bounded");
        Check(!CrashDumpProgressProtocol.TryDecode("GLASS_REPORT_PROGRESS 2 25 ||-|-1|-|1", out _), "negative bytes accepted");
        Check(!CrashDumpProgressProtocol.TryDecode("GLASS_REPORT_PROGRESS 2 25 ||-|-|-|2", out _), "invalid active flag accepted");
        var oversized = new CrashDumpAnalysisProgress(CrashDumpAnalysisStage.Symbols, 25, new string('x', 400));
        Check(CrashDumpProgressProtocol.TryDecode(CrashDumpProgressProtocol.Encode(oversized), out var bounded) && bounded?.Detail?.Length == 256,
            "field not bounded");
        Check(!CrashDumpProgressProtocol.TryDecode("ordinary stdout", out _), "ordinary stdout treated as progress");
    }

    private static void Checklist()
    {
        var tracker = new CrashDumpAnalysisStepTracker();
        Check(tracker.CurrentStage is null && tracker.Get(CrashDumpAnalysisStage.Worker).State == CrashDumpAnalysisStepState.Pending,
            "initial checklist state");
        Check(tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Worker))
            && tracker.Get(CrashDumpAnalysisStage.Worker).State == CrashDumpAnalysisStepState.Active, "worker not active");
        Check(tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Metadata))
            && tracker.Get(CrashDumpAnalysisStage.Worker).State == CrashDumpAnalysisStepState.Completed, "previous step not completed");
        Check(!tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Metadata)), "duplicate progress changed checklist");
        Check(!tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Worker)) && tracker.CurrentStage == CrashDumpAnalysisStage.Metadata,
            "stale stage regressed checklist");
        Check(tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.WinDbg, "CrashReportDialog_DetailWinDbgDisabled"))
            && tracker.Get(CrashDumpAnalysisStage.WinDbg).State == CrashDumpAnalysisStepState.Skipped
            && tracker.Get(CrashDumpAnalysisStage.WinDbg).SkipReason == "CrashReportDialog_DetailWinDbgDisabled", "disabled WinDbg not skipped");
        Check(!tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.WinDbg))
            && tracker.Get(CrashDumpAnalysisStage.WinDbg).State == CrashDumpAnalysisStepState.Skipped, "generic event cleared WinDbg skip");
        Check(tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.WinDbg, "CrashReportDialog_DetailWinDbgMissing"))
            && tracker.Get(CrashDumpAnalysisStage.WinDbg).SkipReason == "CrashReportDialog_DetailWinDbgMissing", "WinDbg skip reason not updated");
        Check(tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.WinDbg, "CrashReportDialog_DetailWinDbgRun"))
            && tracker.Get(CrashDumpAnalysisStage.WinDbg).State == CrashDumpAnalysisStepState.Active, "actual WinDbg work did not clear skip");
        Check(tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Native, "CrashReportDialog_DetailNativeSkip"))
            && tracker.Get(CrashDumpAnalysisStage.Native).State == CrashDumpAnalysisStepState.Skipped, "native skip not recorded");
        Check(tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Managed, "CrashReportDialog_DetailManagedDisabled"))
            && tracker.Get(CrashDumpAnalysisStage.Managed).State == CrashDumpAnalysisStepState.Skipped, "managed skip not recorded");
        Check(tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Formatting))
            && tracker.Get(CrashDumpAnalysisStage.Native).State == CrashDumpAnalysisStepState.Skipped
            && tracker.Get(CrashDumpAnalysisStage.Managed).State == CrashDumpAnalysisStepState.Skipped, "skip became completed");
        Check(tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Complete))
            && tracker.Get(CrashDumpAnalysisStage.Formatting).State == CrashDumpAnalysisStepState.Completed
            && tracker.Get(CrashDumpAnalysisStage.Complete).State == CrashDumpAnalysisStepState.Completed, "completion checklist state");
        Check(!tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Complete)), "duplicate completion changed checklist");
        Check(!tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Native, "CrashReportDialog_DetailNativeSkip")),
            "stale native event accepted after completion");
        tracker.Reset();
        Check(tracker.CurrentStage is null && tracker.Get(CrashDumpAnalysisStage.Native).State == CrashDumpAnalysisStepState.Pending
            && tracker.Get(CrashDumpAnalysisStage.Managed).SkipReason is null, "reset did not clear checklist");
        Check(tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Native, "CrashReportDialog_DetailNativeRun"))
            && tracker.Get(CrashDumpAnalysisStage.Native).State == CrashDumpAnalysisStepState.Active, "native execution misclassified");
        Check(tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Managed, "CrashReportDialog_DetailManagedCheck"))
            && tracker.Get(CrashDumpAnalysisStage.Native).State == CrashDumpAnalysisStepState.Completed
            && tracker.Get(CrashDumpAnalysisStage.Managed).State == CrashDumpAnalysisStepState.Active, "actual native/managed work misclassified");
        Check(CrashDumpAnalysisStepTracker.GetSkipReason(CrashDumpAnalysisStage.Native, "CrashReportDialog_DetailManagedDisabled") is null,
            "skip reason accepted for wrong stage");
        Check(!tracker.Update(CrashDumpAnalysisProgress.For((CrashDumpAnalysisStage)99)), "invalid stage accepted");
        tracker.Reset();
        tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.WinDbg, "CrashReportDialog_DetailWinDbgMissing"));
        tracker.Update(CrashDumpAnalysisProgress.For(CrashDumpAnalysisStage.Complete));
        Check(tracker.Get(CrashDumpAnalysisStage.WinDbg).State == CrashDumpAnalysisStepState.Skipped
            && tracker.Get(CrashDumpAnalysisStage.WinDbg).SkipReason == "CrashReportDialog_DetailWinDbgMissing", "WinDbg skip lost on completion");
    }

    private static void Debugger()
    {
        Check(CrashDumpSymbolProgress.TryParseCdbSymbol("SYMSRV:  HTTPGET: /download/symbols/ntdll.pdb/GUID/ntdll.pd_", out var name, out _, out var detail)
            && name == "ntdll.pdb" && detail == "CrashReportDialog_SymbolDebuggerDownload", "compressed symbol download not recognized");
        Check(CrashDumpSymbolProgress.TryParseCdbSymbol("1:002> SYMSRV:  42%", out var unnamed, out var percent, out _)
            && unnamed is null && percent == 42, "percent-only prompt not recognized");
        Check(CrashDumpSymbolProgress.TryParseCdbSymbol("DBGHELP: ntdll.pdb - file not found", out _, out _, out var failure)
            && failure == "CrashReportDialog_SymbolDebuggerUnavailable", "failure not recognized");
        Check(CrashDumpSymbolProgress.TryParseCdbSymbol("SYMSRV:  C:\\Symbols\\ntdll.pdb\\id\\ntdll.pdb - cached", out _, out _, out var cached)
            && cached == "CrashReportDialog_SymbolDebuggerCached", "cached symbol not recognized");
        Check(CrashDumpSymbolProgress.TryParseCdbSymbol("SYMSRV:  C:\\Symbols\\ntdll.pdb\\id\\ntdll.pdb not found", out _, out _, out var miss)
            && miss == "CrashReportDialog_SymbolDebuggerRequest", "local cache miss classified as final failure");
        Check(!CrashDumpSymbolProgress.TryParseCdbSymbol("user output: ntdll.pdb", out _, out _, out _), "arbitrary output accepted");
        Check(CrashDumpSymbolProgress.TryParseCdbMarker("1:002> ===GLASS_STACK_BEGIN===", out var marker, out var markerPercent)
            && marker == "CrashReportDialog_DetailWinDbgStack" && markerPercent == 53, "marker not recognized");
        Check(!CrashDumpSymbolProgress.TryParseCdbMarker("===GLASS_OTHER_BEGIN===", out _, out _), "unknown marker accepted");
        var events = new List<CrashDumpAnalysisProgress>();
        var debugger = new CrashDumpDebuggerProgress(new Sink(events), CrashDumpAnalysisStage.WinDbg);
        debugger.ReportCdbLine("SYMSRV:  HTTPGET: /download/symbols/ntdll.pdb/GUID/ntdll.pd_");
        debugger.ReportCdbLine("SYMSRV:  42%");
        debugger.ReportCdbLine("SYMSRV:  42%");
        Check(events.Count == 2 && events[^1].Argument == "ntdll.pdb" && events[^1].TransferPercent == 42, "percent-only event not attached/deduplicated");
        debugger.ReportCdbLine("===GLASS_END===");
        Check(events[^1].TransferActive == false, "marker did not end transfer");
        var unnamedEvents = new List<CrashDumpAnalysisProgress>();
        var unnamedDebugger = new CrashDumpDebuggerProgress(new Sink(unnamedEvents), CrashDumpAnalysisStage.WinDbg);
        unnamedDebugger.ReportCdbLine("SYMSRV:  42%");
        Check(unnamedEvents.Count == 1 && unnamedEvents[0].TransferActive == true && unnamedEvents[0].TransferPercent == 42,
            "unnamed transfer percent was discarded");
    }

    private static void Transfer()
    {
        Check(CrashDumpSymbolProgress.Percent(1, 3) == 33 && CrashDumpSymbolProgress.Percent(100, 0) == 0
            && CrashDumpSymbolProgress.Percent(101, 100) == 100, "percent calculation");
        Check(CrashDumpSymbolProgress.Scale(65, 72, 3, 4) == 70, "native stage scale");
        Check(CrashDumpSymbolProgress.SafeName("GlassCompat.pdb") == "GlassCompat.pdb", "safe symbol name rejected");
        Check(CrashDumpSymbolProgress.SafeName("../private.pdb") is null && CrashDumpSymbolProgress.SafeArgument("C:\\Users\\name") is null,
            "unsafe path accepted");
        var events = new List<CrashDumpAnalysisProgress>();
        var transfer = new CrashDumpSymbolDownloadProgress(new Sink(events));
        transfer.StartDownload("GlassSymbols-x64.zip", 1000);
        transfer.Downloaded(100);
        transfer.Downloaded(100);
        transfer.Downloaded(999);
        transfer.Downloaded(1000);
        Check(events.Count == 4 && events[^1].TransferPercent == 100 && events[^1].TransferBytes == 1000 && events[^1].TransferTotal == 1000,
            "download event count or bytes wrong");
        Check(events.All(e => e.Percent >= 25 && e.Percent <= 43), "symbol overall percent escaped stage bounds");
    }

    private static void Native()
    {
        var events = new List<CrashDumpAnalysisProgress>();
        var native = new CrashDumpDebuggerProgress(new Sink(events), CrashDumpAnalysisStage.Native);
        native.ReportNative(CrashDumpNativeProgressKind.Module, 8, 16, "GlassCompat.dll", true);
        native.ReportNative(CrashDumpNativeProgressKind.SymbolStart, 0, 0, "GlassCompat.pdb", true);
        native.ReportNative(CrashDumpNativeProgressKind.SymbolStart, 0, 0, "GlassCompat.pdb", true);
        native.ReportNative(CrashDumpNativeProgressKind.SymbolComplete, 0, 0, "GlassCompat.pdb", true);
        native.ReportNative(CrashDumpNativeProgressKind.Walking, 0, 0, null, true);
        Check(events.Count == 4 && events[^1].Detail == "CrashReportDialog_SymbolNativeWalking", "native event deduplication");
        Check(events[0].Argument == "8/16 · GlassCompat.dll" && events[0].Percent == 68, "native count did not scale");
    }

    private static void Companion()
    {
        Check(CrashReportCompanion.GetPath("sample.report.txt") == "sample.report.json", "standard companion naming");
        Check(CrashReportCompanion.GetPath("sample.txt") == "sample.report.json", "arbitrary TXT naming");
        Check(CrashReportCompanion.GetPath("sample.md") == "sample.report.json", "other extension naming");
        var directory = Path.Combine(Path.GetTempPath(), "GlassCompanion-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var report = Path.Combine(directory, "sample.report.txt");
            var companion = CrashReportCompanion.GetPath(report);
            File.WriteAllText(report, "text report");
            File.WriteAllText(companion, CompanionJson("sample.report.txt"));
            Check(CrashReportCompanion.TryReadOwner(companion) == "sample.report.txt", "matching owner not recognized");
            CrashReportCompanion.TryRemove(report);
            Check(!File.Exists(companion) && File.Exists(report), "matching companion was not removed safely");
            File.WriteAllText(companion, CompanionJson("other.report.txt"));
            CrashReportCompanion.TryRemove(report);
            Check(File.Exists(companion), "different owner was deleted");
            File.WriteAllText(companion, CompanionJson("../sample.report.txt"));
            CrashReportCompanion.TryRemove(report);
            Check(File.Exists(companion), "unsafe owner was accepted");
            File.WriteAllText(companion, CompanionJson("other.txt"));
            Check(CrashReportCompanion.TryReadOwner(companion) is null, "mismatched companion basename accepted");
            File.WriteAllText(companion, "{\"unrelated\":true}");
            CrashReportCompanion.TryRemove(report);
            Check(File.Exists(companion), "unrelated JSON was deleted");
            File.WriteAllText(companion, CompanionJson("sample.report.txt").Replace("native", ""));
            CrashReportCompanion.TryRemove(report);
            Check(File.Exists(companion), "malformed summary was deleted");
            File.WriteAllText(companion, new string('x', (int)CrashReportCompanion.MaxBytes + 1));
            CrashReportCompanion.TryRemove(report);
            Check(File.Exists(companion), "oversized JSON was deleted");
            File.WriteAllText(companion, CompanionJson("sample.report.txt"));
            File.Delete(report);
            CrashReportCompanion.TryRemove(report);
            Check(!File.Exists(companion), "verified companion was not removed after explicit report deletion");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static string CompanionJson(string owner) =>
        "{\"schemaVersion\":1,\"reportFile\":\"" + owner + "\",\"reportTextSha256\":\"" + new string('A', 64)
        + "\",\"summary\":{\"engine\":\"native\",\"process\":\"explorer.exe\"}}";

    private sealed class Sink(List<CrashDumpAnalysisProgress> events) : IProgress<CrashDumpAnalysisProgress>
    {
        public void Report(CrashDumpAnalysisProgress value) => events.Add(value);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
