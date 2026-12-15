using System.Globalization;

namespace GlassSettings.Services;

/// <summary>
/// Каталог текстовых отчётов о падениях (<c>*.report.txt</c>) в пользовательском
/// и системном каталогах минидампов. Учитывает общий файл игнора (<see cref="CrashDumpIgnoreList"/>).
/// </summary>
public static class CrashReportCatalog
{
    public const string ReportSuffix = ".report.txt";
    public const string SearchPattern = "*.report.txt";

    public static IReadOnlyList<CrashReportEntry> EnumerateAll(bool excludeIgnored = true)
    {
        var platformFolder = CrashDumpCatalog.ResolvePlatformFolder();
        var systemFolder = CrashDumpCatalog.ResolveSystemFolder();

        var ignored = excludeIgnored ? CrashDumpIgnoreList.ReadIgnoredProcesses() : null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<CrashReportEntry>();

        CollectFolder(platformFolder, isSystemFolder: false, ignored, seen, list);
        if (!string.Equals(platformFolder, systemFolder, StringComparison.OrdinalIgnoreCase))
            CollectFolder(systemFolder, isSystemFolder: true, ignored, seen, list);

        list.Sort(static (a, b) => b.Timestamp.CompareTo(a.Timestamp));
        return list;
    }

    public static int CountAllFilesOnDisk()
    {
        var platformFolder = CrashDumpCatalog.ResolvePlatformFolder();
        var systemFolder = CrashDumpCatalog.ResolveSystemFolder();
        var total = CountFolder(platformFolder);
        if (!string.Equals(platformFolder, systemFolder, StringComparison.OrdinalIgnoreCase))
            total += CountFolder(systemFolder);
        return total;
    }

    public static bool DeleteOne(string fullPath) =>
        CrashDumpCatalog.DeleteOne(fullPath);

    public static int DeleteAll()
    {
        var platformFolder = CrashDumpCatalog.ResolvePlatformFolder();
        var systemFolder = CrashDumpCatalog.ResolveSystemFolder();
        var deleted = DeleteFolder(platformFolder);
        if (!string.Equals(platformFolder, systemFolder, StringComparison.OrdinalIgnoreCase))
            deleted += DeleteFolder(systemFolder);
        return deleted;
    }

    /// <summary>
    /// Извлекает имя процесса из имени файла отчёта:
    /// <c>explorer.exe.41104.report.txt</c> → <c>explorer.exe</c>.
    /// </summary>
    internal static string ExtractProcessName(string fileName)
    {
        if (TryParseReportFileName(fileName, out var processName, out _))
            return processName;

        var trimmed = (fileName ?? string.Empty).Trim();
        if (trimmed.EndsWith(ReportSuffix, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^ReportSuffix.Length];
        else if (trimmed.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        return trimmed;
    }

    internal static bool TryParseReportFileName(
        string fileName,
        out string processName,
        out uint pid)
    {
        processName = string.Empty;
        pid = 0;

        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        var trimmed = fileName.Trim();
        if (trimmed.EndsWith(ReportSuffix, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^ReportSuffix.Length];
        else if (trimmed.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];

        var lastDot = trimmed.LastIndexOf('.');
        if (lastDot <= 0 || lastDot >= trimmed.Length - 1)
            return false;

        var pidPart = trimmed[(lastDot + 1)..];
        if (!uint.TryParse(pidPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out pid))
            return false;

        processName = trimmed[..lastDot];
        return processName.Length > 0;
    }

    /// <summary>
    /// Извлекает краткую сводку для верхней карточки диалога из заголовка готового <c>.report.txt</c>.
    /// </summary>
    public static CrashDumpReportSummary? TryParseSummaryFromReportText(
        string reportText,
        CrashReportEntry? fallbackEntry = null)
    {
        if (string.IsNullOrWhiteSpace(reportText))
            return null;

        string? process = null;
        string? exception = null;
        string? module = null;
        string? owner = null;
        string? engine = null;
        string? symbolMode = null;
        var glassInStack = false;
        var glassLoaded = false;

        using var reader = new StringReader(reportText);
        var lineCount = 0;
        while (reader.ReadLine() is { } line && lineCount++ < 160)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Process:", StringComparison.OrdinalIgnoreCase))
                process ??= trimmed["Process:".Length..].Trim();
            else if (trimmed.StartsWith("Exception:", StringComparison.OrdinalIgnoreCase))
                exception ??= trimmed["Exception:".Length..].Trim();
            else if (trimmed.StartsWith("FaultingModule:", StringComparison.OrdinalIgnoreCase))
                module ??= trimmed["FaultingModule:".Length..].Trim();
            else if (trimmed.StartsWith("Faulting module:", StringComparison.OrdinalIgnoreCase))
                module ??= trimmed["Faulting module:".Length..].Trim();
            else if (trimmed.StartsWith("LikelyOwner:", StringComparison.OrdinalIgnoreCase))
                owner ??= trimmed["LikelyOwner:".Length..].Trim();
            else if (trimmed.StartsWith("Likely owner:", StringComparison.OrdinalIgnoreCase))
                owner ??= trimmed["Likely owner:".Length..].Trim();
            else if (trimmed.StartsWith("Engine:", StringComparison.OrdinalIgnoreCase))
                engine ??= trimmed["Engine:".Length..].Trim();
            else if (trimmed.StartsWith("SymbolMode:", StringComparison.OrdinalIgnoreCase))
                symbolMode ??= trimmed["SymbolMode:".Length..].Trim();
            else if (trimmed.StartsWith("Symbol mode:", StringComparison.OrdinalIgnoreCase))
                symbolMode ??= trimmed["Symbol mode:".Length..].Trim();
            else if (trimmed.StartsWith("GlassInFaultingStack:", StringComparison.OrdinalIgnoreCase))
                glassInStack = trimmed["GlassInFaultingStack:".Length..].Trim().StartsWith("yes", StringComparison.OrdinalIgnoreCase);
            else if (trimmed.StartsWith("GlassLoadedInProcess:", StringComparison.OrdinalIgnoreCase))
                glassLoaded = trimmed["GlassLoadedInProcess:".Length..].Trim().StartsWith("yes", StringComparison.OrdinalIgnoreCase);
        }

        if (process is null && exception is null && module is null && owner is null && engine is null)
            return null;

        return new CrashDumpReportSummary(
            Engine: engine ?? "—",
            SymbolMode: symbolMode ?? "—",
            ProcessDisplay: process ?? fallbackEntry?.ProcessName ?? "—",
            ExceptionDisplay: exception ?? "—",
            FaultingModuleDisplay: module ?? "—",
            LikelyOwner: owner ?? "—",
            GlassInFaultingStack: glassInStack,
            GlassLoadedInProcess: glassLoaded);
    }

    private static void CollectFolder(
        string folder,
        bool isSystemFolder,
        IReadOnlySet<string>? ignored,
        HashSet<string> seen,
        List<CrashReportEntry> target)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return;

        string[] files;
        try
        {
            files = Directory.GetFiles(folder, SearchPattern, SearchOption.TopDirectoryOnly);
        }
        catch (Exception)
        {
            return;
        }

        foreach (var path in files)
        {
            if (!seen.Add(path))
                continue;

            var entry = TryCreateEntry(path, isSystemFolder);
            if (entry is null)
                continue;

            if (ignored is not null && CrashDumpIgnoreList.IsProcessIgnored(entry.ProcessName, ignored))
                continue;

            target.Add(entry);
        }
    }

    private static CrashReportEntry? TryCreateEntry(string fullPath, bool isSystemFolder)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(fullPath);
            if (!info.Exists)
                return null;
        }
        catch (Exception)
        {
            return null;
        }

        var fileName = info.Name;
        var timestamp = info.LastWriteTime > DateTime.MinValue ? info.LastWriteTime : info.CreationTime;
        string processName;
        uint? pid = null;

        if (TryParseReportFileName(fileName, out var parsedProcess, out var parsedPid))
        {
            processName = parsedProcess;
            pid = parsedPid;
        }
        else
        {
            processName = ExtractProcessName(fileName);
            if (string.IsNullOrEmpty(processName))
                processName = fileName;
        }

        string? companionDump = null;
        if (fullPath.EndsWith(ReportSuffix, StringComparison.OrdinalIgnoreCase))
        {
            var candidate = fullPath[..^ReportSuffix.Length] + ".dmp";
            if (File.Exists(candidate))
                companionDump = candidate;
        }

        return new CrashReportEntry
        {
            FullPath = fullPath,
            FileName = fileName,
            DisplayName = fileName,
            ProcessName = processName,
            Timestamp = timestamp,
            Pid = pid,
            SizeBytes = info.Length,
            IsSystemFolder = isSystemFolder,
            CompanionDumpPath = companionDump,
            DateText = timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture),
            SizeText = CrashDumpCatalog.FormatSize(info.Length),
            PidText = pid is uint p ? p.ToString(CultureInfo.CurrentCulture) : "—",
        };
    }

    private static int CountFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return 0;

        try
        {
            return Directory.GetFiles(folder, SearchPattern, SearchOption.TopDirectoryOnly).Length;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static int DeleteFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return 0;

        string[] files;
        try
        {
            files = Directory.GetFiles(folder, SearchPattern, SearchOption.TopDirectoryOnly);
        }
        catch (Exception)
        {
            return 0;
        }

        var deleted = 0;
        foreach (var path in files)
        {
            try
            {
                File.Delete(path);
                deleted++;
            }
            catch (Exception)
            {
            }
        }

        return deleted;
    }
}

public sealed class CrashReportEntry
{
    public required string FullPath { get; init; }
    public required string FileName { get; init; }
    public required string DisplayName { get; init; }
    public required string ProcessName { get; init; }
    public DateTime Timestamp { get; init; }
    public uint? Pid { get; init; }
    public long SizeBytes { get; init; }
    public bool IsSystemFolder { get; init; }
    public string? CompanionDumpPath { get; init; }
    public required string DateText { get; init; }
    public required string SizeText { get; init; }
    public required string PidText { get; init; }
}
