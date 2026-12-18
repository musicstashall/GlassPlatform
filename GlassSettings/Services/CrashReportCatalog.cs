using System.Globalization;
using System.Text.Json;

namespace GlassSettings.Services;

/// <summary>
/// Каталог текстовых отчётов о падениях (<c>*.report.txt</c>).
/// Отчёты хранятся в отдельном каталоге <c>%LOCALAPPDATA%\GlassPlatform\Reports</c>,
/// не смешиваясь с минидампами (<c>Crashes</c> / <c>CrashDumps</c>).
/// Учитывает общий файл игнора (<see cref="CrashDumpIgnoreList"/>).
/// </summary>
public static class CrashReportCatalog
{
    public const string DefaultReportsFolderTpl = @"%LOCALAPPDATA%\GlassPlatform\Reports";
    public const string ReportSuffix = CrashReportCompanion.ReportSuffix;
    public const string SearchPattern = "*.report.txt";
    public const string CompanionJsonSuffix = CrashReportCompanion.JsonSuffix;

    /// <summary>Отдельный каталог хранения сформированных текстовых отчётов.</summary>
    public static string ResolveReportsFolder() =>
        Environment.ExpandEnvironmentVariables(DefaultReportsFolderTpl).TrimEnd('\\', '/');

    /// <summary>
    /// Стандартный путь файла отчёта для минидампа в выделенном каталоге отчётов:
    /// <c>%LOCALAPPDATA%\GlassPlatform\Reports\{dumpFileNameWithoutDmp}.report.txt</c>.
    /// </summary>
    public static string GetReportFilePathForDump(string dumpPath)
    {
        var fileName = Path.GetFileName(dumpPath ?? string.Empty);
        if (string.IsNullOrWhiteSpace(fileName))
            fileName = "crash";

        var reportFileName = fileName.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^4] + ReportSuffix
            : fileName + ReportSuffix;

        return Path.Combine(ResolveReportsFolder(), reportFileName);
    }

    public static string GetCompanionJsonPath(string reportPath) => CrashReportCompanion.GetPath(reportPath);

    public static IReadOnlyList<CrashReportEntry> EnumerateAll(bool excludeIgnored = true)
    {
        var reportsFolder = ResolveReportsFolder();
        var ignored = excludeIgnored ? CrashDumpIgnoreList.ReadIgnoredProcesses() : null;
        var list = new List<CrashReportEntry>();

        CollectFolder(reportsFolder, ignored, list);

        list.Sort(static (a, b) => b.Timestamp.CompareTo(a.Timestamp));
        return list;
    }

    public static int CountAllFilesOnDisk() =>
        CountFolder(ResolveReportsFolder());

    public static bool DeleteOne(string fullPath)
    {
        var deleted = CrashDumpCatalog.DeleteOne(fullPath);
        if (deleted)
            TryDeleteCompanion(fullPath);
        return deleted;
    }

    public static int DeleteAll() =>
        DeleteFolder(ResolveReportsFolder());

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
        {
            if (fallbackEntry is null)
                return null;
            var emptyCompanion = CrashDumpReportService.TryReadCompanionSummary(fallbackEntry.FullPath);
            CrashDumpReportService.TryRemoveLegacyCompanion(fallbackEntry.FullPath);
            return emptyCompanion;
        }

        string? process = null;
        string? exception = null;
        string? module = null;
        string? owner = null;
        string? engine = null;
        string? symbolMode = null;
        bool? glassInStack = null;
        bool? glassLoaded = null;

        using var reader = new StringReader(reportText);
        var lineCount = 0;
        var classification = new Dictionary<string, object>();
        var readingClassification = false;
        while (reader.ReadLine() is { } line && lineCount++ < 160)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('['))
                readingClassification = trimmed == "[CRASH_CLASSIFICATION]";
            if (readingClassification)
            {
                var separator = trimmed.IndexOf(':');
                if (separator > 0 && trimmed.Length <= 4096)
                {
                    var key = char.ToLowerInvariant(trimmed[0]) + trimmed[1..separator];
                    var value = trimmed[(separator + 1)..].Trim();
                    classification.TryAdd(key, key.EndsWith("Version", StringComparison.Ordinal) && int.TryParse(value, out var v) ? v : value);
                }
                continue;
            }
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

        var companion = fallbackEntry is null ? null : CrashDumpReportService.TryReadCompanionSummary(fallbackEntry.FullPath);
        if (fallbackEntry is not null)
            CrashDumpReportService.TryRemoveLegacyCompanion(fallbackEntry.FullPath);
        if (process is null && exception is null && module is null && owner is null && engine is null)
            return companion;

        CrashAttribution? attribution = null;
        if (classification.GetValueOrDefault("evidenceSchemaVersion") is 1)
        {
            using var buffer = new MemoryStream();
            using (var json = new Utf8JsonWriter(buffer))
            {
                json.WriteStartObject();
                foreach (var (key, value) in classification)
                    if (value is int version) json.WriteNumber(key, version);
                    else json.WriteString(key, (string)value);
                json.WriteEndObject();
            }
            try
            {
                var parsed = JsonSerializer.Deserialize(buffer.ToArray(), CrashReportJsonContext.Default.CrashAttribution);
                if (parsed is { GlassParticipation: not null, FailureClassification: not null, GlassInvolvement: not null, ExceptionOriginModule: not null })
                    attribution = parsed;
            }
            catch (JsonException) { /* Keep the original v1 summary for malformed optional sections. */ }
        }
        return new CrashDumpReportSummary(
            Engine: engine ?? companion?.Engine ?? "—",
            SymbolMode: symbolMode ?? companion?.SymbolMode ?? "—",
            ProcessDisplay: process ?? companion?.ProcessDisplay ?? fallbackEntry?.ProcessName ?? "—",
            ExceptionDisplay: exception ?? companion?.ExceptionDisplay ?? "—",
            FaultingModuleDisplay: module ?? companion?.FaultingModuleDisplay ?? "—",
            LikelyOwner: owner ?? companion?.LikelyOwner ?? "—",
            GlassInFaultingStack: glassInStack ?? companion?.GlassInFaultingStack ?? false,
            GlassLoadedInProcess: glassLoaded ?? companion?.GlassLoadedInProcess ?? false,
            Diagnostics: companion?.Diagnostics, ReportAttribution: attribution);
    }

    private static void CollectFolder(
        string folder,
        IReadOnlySet<string>? ignored,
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

        var platformDumpFolder = CrashDumpCatalog.ResolvePlatformFolder();
        var systemDumpFolder = CrashDumpCatalog.ResolveSystemFolder();

        foreach (var path in files)
        {
            var entry = TryCreateEntry(path, platformDumpFolder, systemDumpFolder);
            if (entry is null)
                continue;

            if (ignored is not null && CrashDumpIgnoreList.IsProcessIgnored(entry.ProcessName, ignored))
                continue;

            target.Add(entry);
        }
    }

    private static CrashReportEntry? TryCreateEntry(
        string fullPath,
        string platformDumpFolder,
        string systemDumpFolder)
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
        if (fileName.EndsWith(ReportSuffix, StringComparison.OrdinalIgnoreCase))
        {
            var dumpFileName = fileName[..^ReportSuffix.Length] + ".dmp";
            var platformCandidate = Path.Combine(platformDumpFolder, dumpFileName);
            if (File.Exists(platformCandidate))
            {
                companionDump = platformCandidate;
            }
            else if (!string.Equals(platformDumpFolder, systemDumpFolder, StringComparison.OrdinalIgnoreCase))
            {
                var systemCandidate = Path.Combine(systemDumpFolder, dumpFileName);
                if (File.Exists(systemCandidate))
                    companionDump = systemCandidate;
            }
        }

        if (companionDump is null)
        {
            var dumpName = TryReadDumpFileName(fullPath)
                ?? CrashDumpReportService.TryReadCompanionSummary(fullPath)?.Diagnostics?.DumpFileName;
            if (dumpName is not null && dumpName.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(dumpName) == dumpName)
            {
                var platformCandidate = Path.Combine(platformDumpFolder, dumpName);
                var systemCandidate = Path.Combine(systemDumpFolder, dumpName);
                if (File.Exists(platformCandidate))
                    companionDump = platformCandidate;
                else if (File.Exists(systemCandidate))
                    companionDump = systemCandidate;
            }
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
            CompanionDumpPath = companionDump,
            DateText = timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture),
            SizeText = CrashDumpCatalog.FormatSize(info.Length),
            PidText = pid is uint p ? p.ToString(CultureInfo.CurrentCulture) : "—",
        };
    }

    private static string? TryReadDumpFileName(string reportPath)
    {
        try
        {
            using var stream = File.OpenRead(reportPath);
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var characters = 0;
            while (characters < 32 * 1024 && reader.ReadLine() is { } line)
            {
                characters += line.Length + 1;
                if (!line.TrimStart().StartsWith("DumpFile:", StringComparison.OrdinalIgnoreCase))
                    continue;
                var value = line[(line.IndexOf(':') + 1)..].Trim();
                if (!value.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase) && value.EndsWith(')'))
                {
                    var details = value.LastIndexOf(" (", StringComparison.Ordinal);
                    if (details > 0)
                        value = value[..details].Trim();
                }
                return value.Length > 0 && value.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(value) == value ? value : null;
            }
        }
        catch { }
        return null;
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
                TryDeleteCompanion(path);
                deleted++;
            }
            catch (Exception)
            {
            }
        }

        try
        {
            foreach (var path in Directory.EnumerateFiles(folder, "*.report.json", SearchOption.TopDirectoryOnly))
            {
                var reportFile = CrashDumpReportService.TryReadCompanionReportFile(path);
                if (reportFile is null || File.Exists(Path.Combine(folder, reportFile)))
                    continue; // Do not delete unrelated JSON or a companion naming an existing report.
                try { File.Delete(path); } catch { }
            }
        }
        catch { }
        return deleted;
    }

    private static void TryDeleteCompanion(string path) => CrashDumpReportService.TryRemoveLegacyCompanion(path);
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
    public string? CompanionDumpPath { get; init; }
    public required string DateText { get; init; }
    public required string SizeText { get; init; }
    public required string PidText { get; init; }
}
