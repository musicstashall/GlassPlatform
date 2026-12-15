using System.Text;

namespace GlassSettings.Services;

/// <summary>
/// Файл игнора минидампов и отчётов по имени процесса (<c>ignore.txt</c>).
/// Создаётся строго в пользовательском каталоге дампов платформы (<see cref="CrashDumpCatalog.ResolvePlatformFolder"/>),
/// но применяется ко всем каталогам (включая системный <c>%LOCALAPPDATA%\CrashDumps</c>).
/// </summary>
public static class CrashDumpIgnoreList
{
    public const string IgnoreFileName = "ignore.txt";
    private const string HeaderComment =
        "# GlassPlatform crash dump ignore list (one process name per line, case-insensitive)";

    private static readonly object FileLock = new();

    public static event EventHandler? Changed;

    /// <summary>Полный путь к файлу игнора в пользовательском каталоге платформы.</summary>
    public static string ResolveIgnoreFilePath() =>
        Path.Combine(CrashDumpCatalog.ResolvePlatformFolder(), IgnoreFileName);

    public static IReadOnlySet<string> ReadIgnoredProcesses()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = ResolveIgnoreFilePath();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return result;

        try
        {
            lock (FileLock)
            {
                if (!File.Exists(path))
                    return result;

                foreach (var rawLine in File.ReadLines(path, Encoding.UTF8))
                {
                    var normalized = NormalizeProcessName(rawLine);
                    if (!string.IsNullOrEmpty(normalized))
                        result.Add(normalized);
                }
            }
        }
        catch (Exception)
        {
            // нечитаемый файл не должен ронять UI или хост
        }

        return result;
    }

    public static bool IsProcessIgnored(string? processName, IReadOnlySet<string>? preloaded = null)
    {
        var normalized = NormalizeProcessName(processName);
        if (string.IsNullOrEmpty(normalized))
            return false;

        var set = preloaded ?? ReadIgnoredProcesses();
        if (set.Count == 0)
            return false;

        if (set.Contains(normalized))
            return true;

        // Поддержка ручного редактирования ignore.txt без ".exe" или с ".exe".
        if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            var stem = normalized[..^4];
            return stem.Length > 0 && set.Contains(stem);
        }

        return set.Contains(normalized + ".exe");
    }

    public static bool IsDumpFileIgnored(string? dumpPath, IReadOnlySet<string>? preloaded = null)
    {
        if (string.IsNullOrWhiteSpace(dumpPath))
            return false;

        var fileName = Path.GetFileName(dumpPath);
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        string processName;
        if (CrashDumpCatalog.TryParseFileName(fileName, out var parsed, out _))
            processName = parsed;
        else
            processName = Path.GetFileNameWithoutExtension(fileName);

        return IsProcessIgnored(processName, preloaded);
    }

    public static bool IsReportFileIgnored(string? reportPath, IReadOnlySet<string>? preloaded = null)
    {
        if (string.IsNullOrWhiteSpace(reportPath))
            return false;

        var fileName = Path.GetFileName(reportPath);
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        var processName = CrashReportCatalog.ExtractProcessName(fileName);
        return IsProcessIgnored(processName, preloaded);
    }

    /// <summary>
    /// Добавляет имя процесса в <c>ignore.txt</c> в пользовательском каталоге.
    /// Возвращает <c>true</c>, если процесс добавлен (не был в списке ранее).
    /// </summary>
    public static bool AddIgnoredProcess(string? processName)
    {
        var normalized = NormalizeProcessName(processName);
        if (string.IsNullOrEmpty(normalized))
            return false;

        var added = false;
        try
        {
            var folder = CrashDumpCatalog.ResolvePlatformFolder();
            if (string.IsNullOrWhiteSpace(folder))
                return false;

            var path = Path.Combine(folder, IgnoreFileName);
            lock (FileLock)
            {
                Directory.CreateDirectory(folder);

                var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var fileExists = File.Exists(path);
                if (fileExists)
                {
                    foreach (var line in File.ReadLines(path, Encoding.UTF8))
                    {
                        var norm = NormalizeProcessName(line);
                        if (!string.IsNullOrEmpty(norm))
                            existing.Add(norm);
                    }
                }

                if (IsProcessIgnored(normalized, existing))
                    return false;

                var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                if (!fileExists)
                {
                    File.WriteAllText(
                        path,
                        HeaderComment + Environment.NewLine + normalized + Environment.NewLine,
                        utf8NoBom);
                }
                else
                {
                    var text = File.ReadAllText(path, Encoding.UTF8);
                    var sb = new StringBuilder(text);
                    if (sb.Length > 0 && sb[^1] != '\n')
                        sb.Append(Environment.NewLine);
                    sb.Append(normalized).Append(Environment.NewLine);
                    File.WriteAllText(path, sb.ToString(), utf8NoBom);
                }

                added = true;
            }
        }
        catch (Exception)
        {
            return false;
        }

        if (added)
            Changed?.Invoke(null, EventArgs.Empty);

        return added;
    }

    internal static string NormalizeProcessName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('#') || trimmed.StartsWith(';'))
            return string.Empty;

        // Разрешаем только имя файла без директорий.
        var sep = trimmed.LastIndexOfAny(['\\', '/']);
        if (sep >= 0)
            trimmed = trimmed[(sep + 1)..].Trim();

        return trimmed;
    }
}
