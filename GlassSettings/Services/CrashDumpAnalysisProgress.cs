using System.Globalization;
using System.Text;

namespace GlassSettings.Services;

public enum CrashDumpAnalysisStage
{
    Worker = 0,
    Metadata = 1,
    Symbols = 2,
    WinDbg = 3,
    Native = 4,
    Managed = 5,
    Formatting = 6,
    Complete = 7,
}

public sealed record CrashDumpAnalysisProgress(CrashDumpAnalysisStage Stage, int Percent, string? Detail = null)
{
    public static CrashDumpAnalysisProgress For(CrashDumpAnalysisStage stage, string? detail = null) =>
        new(stage, stage switch
        {
            CrashDumpAnalysisStage.Worker => 3,
            CrashDumpAnalysisStage.Metadata => 12,
            CrashDumpAnalysisStage.Symbols => 25,
            CrashDumpAnalysisStage.WinDbg => 45,
            CrashDumpAnalysisStage.Native => 65,
            CrashDumpAnalysisStage.Managed => 78,
            CrashDumpAnalysisStage.Formatting => 90,
            CrashDumpAnalysisStage.Complete => 100,
            _ => 0,
        }, detail);

    public string ResourceKey => Stage switch
    {
        CrashDumpAnalysisStage.Worker => "CrashReportDialog_StepWorker",
        CrashDumpAnalysisStage.Metadata => "CrashReportDialog_StepMetadata",
        CrashDumpAnalysisStage.Symbols => "CrashReportDialog_StepSymbols",
        CrashDumpAnalysisStage.WinDbg => "CrashReportDialog_StepWindbg",
        CrashDumpAnalysisStage.Native => "CrashReportDialog_StepNative",
        CrashDumpAnalysisStage.Managed => "CrashReportDialog_StepManaged",
        CrashDumpAnalysisStage.Formatting => "CrashReportDialog_StepFormatting",
        _ => "CrashReportDialog_StepComplete",
    };

    public int StepNumber => Math.Min((int)Stage + 1, 8);

    public static bool IsDetailResource(string? detail) => detail is
        "CrashReportDialog_DetailSymbolsRemote" or "CrashReportDialog_DetailSymbolsOffline"
        or "CrashReportDialog_DetailWinDbgDetect" or "CrashReportDialog_DetailWinDbgDisabled"
        or "CrashReportDialog_DetailWinDbgMissing" or "CrashReportDialog_DetailWinDbgRun"
        or "CrashReportDialog_DetailNativeRun" or "CrashReportDialog_DetailNativeSkip"
        or "CrashReportDialog_DetailManagedCheck" or "CrashReportDialog_DetailManagedDisabled";
}

/// <summary>Bounded, line-oriented worker protocol; arbitrary debugger text is never forwarded as progress.</summary>
internal static class CrashDumpProgressProtocol
{
    public const string Prefix = "GLASS_REPORT_PROGRESS ";

    public static string Encode(CrashDumpAnalysisProgress progress)
    {
        var detail = progress.Detail ?? string.Empty;
        if (detail.Length > 256)
            detail = detail[..256];
        return Prefix + ((int)progress.Stage).ToString(CultureInfo.InvariantCulture) + " "
            + Math.Clamp(progress.Percent, 0, 100).ToString(CultureInfo.InvariantCulture) + " "
            + Convert.ToBase64String(Encoding.UTF8.GetBytes(detail));
    }

    public static bool TryDecode(string? line, out CrashDumpAnalysisProgress? progress)
    {
        progress = null;
        if (string.IsNullOrWhiteSpace(line) || !line.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        var parts = line[Prefix.Length..].Split(' ', 3);
        if (parts.Length != 3 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var stage)
            || stage < 0 || stage > (int)CrashDumpAnalysisStage.Complete
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var percent) || percent > 100)
            return false;
        try
        {
            var detail = Encoding.UTF8.GetString(Convert.FromBase64String(parts[2]));
            progress = new CrashDumpAnalysisProgress((CrashDumpAnalysisStage)stage, percent, string.IsNullOrEmpty(detail) ? null : detail);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

internal sealed class CrashDumpProgressReporter(Action<CrashDumpAnalysisProgress> callback) : IProgress<CrashDumpAnalysisProgress>
{
    public void Report(CrashDumpAnalysisProgress value) => callback(value);
}
