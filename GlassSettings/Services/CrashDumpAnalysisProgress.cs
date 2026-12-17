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

public sealed record CrashDumpAnalysisProgress(
    CrashDumpAnalysisStage Stage,
    int Percent,
    string? Detail = null,
    string? Argument = null,
    int? TransferPercent = null,
    long? TransferBytes = null,
    long? TransferTotal = null,
    bool? TransferActive = null)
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
        or "CrashReportDialog_DetailManagedCheck" or "CrashReportDialog_DetailManagedDisabled"
        or "CrashReportDialog_SymbolNone" or "CrashReportDialog_SymbolCacheCheck"
        or "CrashReportDialog_SymbolCached" or "CrashReportDialog_SymbolMismatch"
        or "CrashReportDialog_SymbolCacheLock" or "CrashReportDialog_SymbolCacheLockUnavailable"
        or "CrashReportDialog_SymbolAdjacent" or "CrashReportDialog_SymbolAdjacentFound"
        or "CrashReportDialog_SymbolLocalArchive" or "CrashReportDialog_SymbolLocalArchiveFound"
        or "CrashReportDialog_SymbolCatalog" or "CrashReportDialog_SymbolCatalogUnavailable"
        or "CrashReportDialog_SymbolReleaseMismatch" or "CrashReportDialog_SymbolDownload"
        or "CrashReportDialog_SymbolDownloadFailed" or "CrashReportDialog_SymbolVerify"
        or "CrashReportDialog_SymbolVerifyFailed" or "CrashReportDialog_SymbolExtract"
        or "CrashReportDialog_SymbolReady" or "CrashReportDialog_SymbolMissing"
        or "CrashReportDialog_SymbolOfflineMissing" or "CrashReportDialog_SymbolDebuggerWaiting"
        or "CrashReportDialog_SymbolDebuggerRequest" or "CrashReportDialog_SymbolDebuggerDownload"
        or "CrashReportDialog_SymbolDebuggerComplete" or "CrashReportDialog_SymbolDebuggerUnavailable"
        or "CrashReportDialog_SymbolDebuggerCached" or "CrashReportDialog_SymbolNativeModules"
        or "CrashReportDialog_SymbolNativeModulesDone" or "CrashReportDialog_SymbolNativeWalking"
        or "CrashReportDialog_SymbolNativeDone" or "CrashReportDialog_DetailWinDbgAnalyze"
        or "CrashReportDialog_DetailWinDbgRegisters" or "CrashReportDialog_DetailWinDbgStack"
        or "CrashReportDialog_DetailWinDbgDisasm" or "CrashReportDialog_DetailWinDbgThreads"
        or "CrashReportDialog_DetailWinDbgManaged" or "CrashReportDialog_DetailWinDbgDone";
}

/// <summary>Bounded, line-oriented worker protocol; arbitrary debugger text is never forwarded as progress.</summary>
internal static class CrashDumpProgressProtocol
{
    public const string Prefix = "GLASS_REPORT_PROGRESS ";
    private const int MaxFieldLength = 256;

    public static string Encode(CrashDumpAnalysisProgress progress)
    {
        var detail = EncodeField(progress.Detail);
        var data = detail + "|" + EncodeField(progress.Argument) + "|"
            + EncodeInt(progress.TransferPercent) + "|" + EncodeLong(progress.TransferBytes) + "|"
            + EncodeLong(progress.TransferTotal) + "|" + (progress.TransferActive is null ? "-" : progress.TransferActive.Value ? "1" : "0");
        return Prefix + ((int)progress.Stage).ToString(CultureInfo.InvariantCulture) + " "
            + Math.Clamp(progress.Percent, 0, 100).ToString(CultureInfo.InvariantCulture) + " " + data;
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
            var data = parts[2].Split('|');
            if (data.Length is not (1 or 6))
                return false;
            var detail = DecodeField(data[0]);
            if (data.Length == 1)
            {
                progress = new CrashDumpAnalysisProgress((CrashDumpAnalysisStage)stage, percent, detail);
                return true;
            }
            var argument = DecodeField(data[1]);
            var transferPercent = DecodeInt(data[2]);
            var transferBytes = DecodeLong(data[3]);
            var transferTotal = DecodeLong(data[4]);
            if (transferPercent is < 0 or > 100 || transferBytes is < 0 || transferTotal is < 0
                || data[5] is not ("-" or "0" or "1"))
                return false;
            var active = data[5] == "-" ? (bool?)null : data[5] == "1";
            progress = new CrashDumpAnalysisProgress((CrashDumpAnalysisStage)stage, percent, detail, argument,
                transferPercent, transferBytes, transferTotal, active);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static string EncodeField(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        if (value.Length > MaxFieldLength)
            value = value[..MaxFieldLength];
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    }

    private static string? DecodeField(string field)
    {
        if (field.Length > 4 * ((MaxFieldLength * 4 + 2) / 3))
            throw new FormatException();
        var value = Encoding.UTF8.GetString(Convert.FromBase64String(field));
        return string.IsNullOrEmpty(value) ? null : value.Length > MaxFieldLength ? value[..MaxFieldLength] : value;
    }

    private static string EncodeInt(int? value) => value.HasValue
        ? Math.Clamp(value.Value, 0, 100).ToString(CultureInfo.InvariantCulture) : "-";
    private static string EncodeLong(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "-";

    private static int? DecodeInt(string field) => field == "-" ? null
        : int.TryParse(field, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value
        : throw new FormatException();

    private static long? DecodeLong(string field) => field == "-" ? null
        : long.TryParse(field, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value
        : throw new FormatException();
}

internal sealed class CrashDumpProgressReporter(Action<CrashDumpAnalysisProgress> callback) : IProgress<CrashDumpAnalysisProgress>
{
    public void Report(CrashDumpAnalysisProgress value) => callback(value);
}
