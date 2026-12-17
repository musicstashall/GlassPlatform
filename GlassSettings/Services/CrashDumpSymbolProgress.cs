using System.Globalization;
using System.Text.RegularExpressions;

namespace GlassSettings.Services;

internal enum CrashDumpNativeProgressKind
{
    Module = 1,
    ModulesDone = 2,
    SymbolStart = 3,
    SymbolComplete = 4,
    SymbolFailure = 5,
    Walking = 6,
    Complete = 7,
}

/// <summary>Pure, bounded progress helpers shared by the worker, archive downloader and debugger output.</summary>
internal static class CrashDumpSymbolProgress
{
    private static readonly Regex PdbNameRegex = new(
        @"(?<![\p{L}\p{N}_.-])(?<name>[\p{L}\p{N}_-][\p{L}\p{N}_.-]{0,127}\.pd[b_])(?![\p{L}\p{N}_.-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PercentRegex = new(
        @"(?<![\p{L}\p{N}])(?<percent>100|[0-9]{1,2})\s*%(?![\p{L}\p{N}])",
        RegexOptions.CultureInvariant);
    private static readonly Regex MarkerRegex = new(
        @"^(?:[0-9A-Fa-f]+:[0-9A-Fa-f]+>[ \t]*)?===GLASS_(?<marker>ANALYZE|ECXR|STACK|DISASM|THREADS|MANAGED|END)(?:_BEGIN===|===)$",
        RegexOptions.CultureInvariant);

    public static int Percent(long current, long total) => total <= 0 ? 0
        : current <= 0 ? 0 : current >= total ? 100 : (int)((decimal)current * 100 / total);

    public static int Scale(int start, int end, long current, long total) =>
        total <= 0 ? start : start + (int)((decimal)(end - start) * Math.Clamp(current, 0, total) / total);

    public static string? SafeName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var name = value.Trim();
        if (name.Length is < 1 or > 128 || name.Contains("..", StringComparison.Ordinal))
            return null;
        foreach (var ch in name)
        {
            if (!char.IsLetterOrDigit(ch) && ch is not (' ' or '_' or '-' or '.'))
                return null;
        }
        return name;
    }

    public static string? SafeArgument(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var text = value.Trim();
        if (text.Length is < 1 or > 256 || text.Contains("..", StringComparison.Ordinal))
            return null;
        foreach (var ch in text)
        {
            if (!char.IsLetterOrDigit(ch) && ch is not (' ' or '_' or '-' or '.' or '/' or ',' or '·'))
                return null;
        }
        return text;
    }

    public static string? PdbName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var match = PdbNameRegex.Match(value);
        if (!match.Success)
            return null;
        var name = match.Groups["name"].Value;
        return name.EndsWith(".pd_", StringComparison.OrdinalIgnoreCase) ? name[..^4] + ".pdb" : name;
    }

    public static bool TryParseCdbSymbol(string? line, out string? name, out int? percent, out string? detail)
    {
        name = null;
        percent = null;
        detail = null;
        if (string.IsNullOrWhiteSpace(line) || line.Length > 4096)
            return false;
        var text = line.TrimStart();
        var prompt = Regex.Match(text, @"^[0-9A-Fa-f]+:[0-9A-Fa-f]+>\s*", RegexOptions.CultureInvariant);
        if (prompt.Success)
            text = text[prompt.Length..];
        if (text.StartsWith("SYMSRV:", StringComparison.OrdinalIgnoreCase))
            text = text[7..].TrimStart();
        else if (text.StartsWith("DBGHELP:", StringComparison.OrdinalIgnoreCase))
            text = text[8..].TrimStart();
        else
            return false;

        var matches = PdbNameRegex.Matches(text);
        if (matches.Count > 0)
            name = PdbName(matches[^1].Value);
        var percentMatch = PercentRegex.Match(text);
        if (percentMatch.Success && int.TryParse(percentMatch.Groups["percent"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var p))
            percent = p;

        var lower = text.ToLowerInvariant();
        var localCacheMiss = lower.Contains("not found", StringComparison.Ordinal)
            && (lower.Contains(":\\", StringComparison.Ordinal) || lower.Contains(":/", StringComparison.Ordinal))
            && !lower.Contains("http", StringComparison.Ordinal);
        if (localCacheMiss)
            detail = name is not null ? "CrashReportDialog_SymbolDebuggerRequest" : "CrashReportDialog_SymbolDebuggerWaiting";
        else if (lower.Contains("not found", StringComparison.Ordinal) || lower.Contains("not available", StringComparison.Ordinal)
            || Regex.IsMatch(lower, @"\b(?:failed|failure|error)(?=\s|:|$)|\b(?:http(?: status)?\s*[:=]?\s*|status\s*[:=]?\s*)404\b", RegexOptions.CultureInvariant))
            detail = "CrashReportDialog_SymbolDebuggerUnavailable";
        else if (Regex.IsMatch(lower, @"\b(?:downloaded|success(?:ful(?:ly)?)?)(?=\s|:|$)|\bresult\s*:\s*0x0+(?![0-9a-f])", RegexOptions.CultureInvariant))
            detail = "CrashReportDialog_SymbolDebuggerComplete";
        else if (lower.Contains("httpget", StringComparison.Ordinal) || Regex.IsMatch(lower, @"\bdownload(?=\s|:|$)", RegexOptions.CultureInvariant) || percent.HasValue)
            detail = "CrashReportDialog_SymbolDebuggerDownload";
        else if (Regex.IsMatch(lower, @"\b(?:cached|found)(?=\s|:|$)", RegexOptions.CultureInvariant))
            detail = "CrashReportDialog_SymbolDebuggerCached";
        else if (name is not null)
            detail = "CrashReportDialog_SymbolDebuggerRequest";
        else if (lower.Contains("http", StringComparison.Ordinal) || lower.Contains("byindex", StringComparison.Ordinal))
            detail = "CrashReportDialog_SymbolDebuggerWaiting";
        return detail is not null || percent.HasValue;
    }

    public static bool TryParseCdbMarker(string? line, out string? detail, out int percent)
    {
        detail = null;
        percent = 0;
        if (string.IsNullOrWhiteSpace(line) || line.Length > 256)
            return false;
        var match = MarkerRegex.Match(line.Trim());
        if (!match.Success)
            return false;
        switch (match.Groups["marker"].Value)
        {
            case "ANALYZE": detail = "CrashReportDialog_DetailWinDbgAnalyze"; percent = 47; break;
            case "ECXR": detail = "CrashReportDialog_DetailWinDbgRegisters"; percent = 50; break;
            case "STACK": detail = "CrashReportDialog_DetailWinDbgStack"; percent = 53; break;
            case "DISASM": detail = "CrashReportDialog_DetailWinDbgDisasm"; percent = 56; break;
            case "THREADS": detail = "CrashReportDialog_DetailWinDbgThreads"; percent = 59; break;
            case "MANAGED": detail = "CrashReportDialog_DetailWinDbgManaged"; percent = 61; break;
            case "END": detail = "CrashReportDialog_DetailWinDbgDone"; percent = 63; break;
            default: return false;
        }
        return true;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
            return bytes.ToString(CultureInfo.CurrentCulture) + " B";
        string[] units = ["KiB", "MiB", "GiB"];
        double value = bytes;
        var index = -1;
        while (value >= 1024 && index < units.Length - 1)
        {
            value /= 1024;
            index++;
        }
        return value.ToString("0.0", CultureInfo.CurrentCulture) + " " + units[index];
    }
}

/// <summary>Tracks actual archive bytes and keeps the overall Symbols stage in its 25–43% range.</summary>
internal sealed class CrashDumpSymbolDownloadProgress(IProgress<CrashDumpAnalysisProgress>? progress)
{
    private int _lastOverall = 25;
    private int _lastDownloadPercent = -1;
    private string? _downloadName;
    private long _downloadTotal;

    public void Report(int percent, string detail, string? argument = null, bool? transferActive = null,
        int? transferPercent = null, long? transferBytes = null, long? transferTotal = null)
    {
        if (progress is null)
            return;
        _lastOverall = Math.Max(_lastOverall, Math.Clamp(percent, 25, 43));
        progress.Report(new CrashDumpAnalysisProgress(CrashDumpAnalysisStage.Symbols, _lastOverall, detail,
            CrashDumpSymbolProgress.SafeArgument(argument), transferPercent, transferBytes, transferTotal, transferActive));
    }

    public void StartDownload(string name, long total)
    {
        _downloadName = CrashDumpSymbolProgress.SafeName(name);
        _downloadTotal = total;
        _lastDownloadPercent = -1;
        Report(32, "CrashReportDialog_SymbolDownload", _downloadName, true, 0, 0, total > 0 ? total : null);
        _lastDownloadPercent = 0;
    }

    public void Downloaded(long bytes)
    {
        if (_downloadTotal <= 0 || _downloadName is null)
            return;
        var percent = CrashDumpSymbolProgress.Percent(bytes, _downloadTotal);
        if (percent == _lastDownloadPercent)
            return;
        _lastDownloadPercent = percent;
        Report(32 + (int)(percent * 7L / 100), "CrashReportDialog_SymbolDownload", _downloadName,
            true, percent, Math.Clamp(bytes, 0, _downloadTotal), _downloadTotal);
    }

    public void EndDownload() => _lastDownloadPercent = -1;
}

/// <summary>Only known debugger markers and sanitized symbol names are turned into live UI events.</summary>
internal sealed class CrashDumpDebuggerProgress
{
    private readonly IProgress<CrashDumpAnalysisProgress>? _progress;
    private readonly CrashDumpAnalysisStage _stage;
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();
    private int _lastPercent;
    private string? _lastCdbSymbol;
    private int? _lastTransferPercent;
    private bool _transferActive;

    public CrashDumpDebuggerProgress(IProgress<CrashDumpAnalysisProgress>? progress, CrashDumpAnalysisStage stage)
    {
        _progress = progress;
        _stage = stage;
        _lastPercent = CrashDumpAnalysisProgress.For(stage).Percent;
    }

    public void ReportCdbLine(string line)
    {
        lock (_sync)
            ReportCdbLineCore(line);
    }

    private void ReportCdbLineCore(string line)
    {
        if (_progress is null)
            return;
        if (CrashDumpSymbolProgress.TryParseCdbMarker(line, out var marker, out var markerPercent))
        {
            _transferActive = false;
            _lastTransferPercent = null;
            Report(markerPercent, marker, transferActive: false);
            return;
        }
        if (!CrashDumpSymbolProgress.TryParseCdbSymbol(line, out var name, out var percent, out var detail))
            return;
        if (name is not null)
        {
            if (!string.Equals(_lastCdbSymbol, name, StringComparison.OrdinalIgnoreCase))
                _lastTransferPercent = null;
            _lastCdbSymbol = name;
        }
        else if (percent.HasValue && _lastCdbSymbol is not null)
            name = _lastCdbSymbol;

        if (detail is "CrashReportDialog_SymbolDebuggerDownload" or "CrashReportDialog_SymbolDebuggerWaiting")
        {
            _transferActive = true;
            if (percent.HasValue)
                _lastTransferPercent = percent;
        }
        else if (detail is "CrashReportDialog_SymbolDebuggerComplete" or "CrashReportDialog_SymbolDebuggerUnavailable")
        {
            _transferActive = false;
            _lastTransferPercent = null;
        }

        if (name is null && detail == "CrashReportDialog_SymbolDebuggerDownload" && percent.HasValue)
            detail = "CrashReportDialog_SymbolDebuggerWaiting";
        if (name is null && detail != "CrashReportDialog_SymbolDebuggerWaiting")
            return;
        var key = detail + "|" + name;
        if (percent is null && !Remember(key))
            return;
        if (percent.HasValue && percent == _lastTransferPercent && !Remember(key + "|" + percent.Value.ToString(CultureInfo.InvariantCulture)))
            return;
        if (percent.HasValue && detail == "CrashReportDialog_SymbolDebuggerDownload")
            Remember(key);
        Report(46, detail, name, _transferActive ? true : detail is "CrashReportDialog_SymbolDebuggerComplete" or "CrashReportDialog_SymbolDebuggerUnavailable" ? false : null,
            percent ?? (_transferActive ? _lastTransferPercent : null));
    }

    public void ReportNative(CrashDumpNativeProgressKind kind, int current, int total, string? name, bool allowRemote)
    {
        if (_progress is null)
            return;
        name = CrashDumpSymbolProgress.SafeName(name);
        switch (kind)
        {
            case CrashDumpNativeProgressKind.Module:
                if (total <= 0 || current <= 0)
                    return;
                var count = Math.Clamp(current, 1, total).ToString(CultureInfo.InvariantCulture) + "/"
                    + total.ToString(CultureInfo.InvariantCulture);
                if (name is not null)
                    count += " · " + name;
                Report(CrashDumpSymbolProgress.Scale(65, 72, current, total), "CrashReportDialog_SymbolNativeModules", count);
                break;
            case CrashDumpNativeProgressKind.ModulesDone:
                Report(72, "CrashReportDialog_SymbolNativeModulesDone", transferActive: false);
                break;
            case CrashDumpNativeProgressKind.SymbolStart:
                if (name is not null && Remember("start|" + name))
                    Report(65, "CrashReportDialog_SymbolDebuggerRequest", name, allowRemote ? true : null);
                break;
            case CrashDumpNativeProgressKind.SymbolComplete:
                if (name is not null && Remember("complete|" + name))
                    Report(65, "CrashReportDialog_SymbolDebuggerComplete", name, transferActive: false);
                break;
            case CrashDumpNativeProgressKind.SymbolFailure:
                if (name is not null && Remember("failure|" + name))
                    Report(65, "CrashReportDialog_SymbolDebuggerUnavailable", name, transferActive: false);
                break;
            case CrashDumpNativeProgressKind.Walking:
                Report(73, "CrashReportDialog_SymbolNativeWalking", transferActive: false);
                break;
            case CrashDumpNativeProgressKind.Complete:
                Report(75, "CrashReportDialog_SymbolNativeDone", transferActive: false);
                break;
        }
    }

    private bool Remember(string key)
    {
        if (_seen.Count >= 512)
            _seen.Clear();
        return _seen.Add(key);
    }

    private void Report(int percent, string? detail, string? argument = null, bool? transferActive = null, int? transferPercent = null)
    {
        if (_progress is null || detail is null)
            return;
        _lastPercent = Math.Max(_lastPercent, percent);
        _progress.Report(new CrashDumpAnalysisProgress(_stage, _lastPercent, detail, argument,
            transferPercent, null, null, transferActive));
    }
}
