using System.Text;

namespace GlassSettings.Services;

/// <summary>
/// Файл игнора минидампов и отчётов по имени процесса (<c>.ignore</c>).
/// Создаётся строго в пользовательском каталоге дампов платформы (<see cref="CrashDumpCatalog.ResolvePlatformFolder"/>),
/// но применяется ко всем каталогам (включая системный <c>%LOCALAPPDATA%\CrashDumps</c>).
/// Прежний <c>ignore.txt</c> читается только для совместимости и больше не создаётся.
/// </summary>
public static class CrashDumpIgnoreList
{
    public const string IgnoreFileName = ".ignore";
    private const string LegacyIgnoreFileName = "ignore.txt";
    private const string HeaderComment =
        "# GlassPlatform crash dump ignore list (one process name per line, case-insensitive)";

    private static readonly object FileLock = new();

    public static event EventHandler? Changed;

    /// <summary>Полный путь к файлу игнора в пользовательском каталоге платформы.</summary>
    public static string ResolveIgnoreFilePath() =>
        Path.Combine(CrashDumpCatalog.ResolvePlatformFolder(), IgnoreFileName);

    private static string ResolveLegacyIgnoreFilePath() =>
        Path.Combine(CrashDumpCatalog.ResolvePlatformFolder(), LegacyIgnoreFileName);

    private static void MarkHidden(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
        }
        catch (Exception)
        {
            // Чтение списка не должно зависеть от поддержки hidden attribute.
        }
    }

    private static void ReadProcessNames(string path, HashSet<string> result)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return;

            MarkHidden(path);
            foreach (var rawLine in File.ReadLines(path, Encoding.UTF8))
            {
                var normalized = NormalizeProcessName(rawLine);
                if (!string.IsNullOrEmpty(normalized))
                    result.Add(normalized);
            }
        }
        catch (Exception)
        {
            // Нечитаемый файл не должен ронять UI или хост.
        }
    }

    public static IReadOnlySet<string> ReadIgnoredProcesses()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = ResolveIgnoreFilePath();
        var legacyPath = ResolveLegacyIgnoreFilePath();
        if (string.IsNullOrWhiteSpace(path))
            return result;

        lock (FileLock)
        {
            ReadProcessNames(path, result);
            if (!string.Equals(path, legacyPath, StringComparison.OrdinalIgnoreCase))
                ReadProcessNames(legacyPath, result);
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

        // Поддержка ручного редактирования .ignore без ".exe" или с ".exe".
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
    /// Добавляет имя процесса в <c>.ignore</c> в пользовательском каталоге.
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
            var legacyPath = Path.Combine(folder, LegacyIgnoreFileName);
            lock (FileLock)
            {
                Directory.CreateDirectory(folder);

                var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                ReadProcessNames(path, existing);
                ReadProcessNames(legacyPath, existing);

                if (IsProcessIgnored(normalized, existing))
                {
                    MarkHidden(path);
                    MarkHidden(legacyPath);
                    return false;
                }

                var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                if (!File.Exists(path))
                {
                    // Keep existing entries when the first new file is created.
                    var initialText = File.Exists(legacyPath)
                        ? File.ReadAllText(legacyPath, Encoding.UTF8)
                        : HeaderComment + Environment.NewLine;
                    if (initialText.Length > 0 && initialText[^1] != '\n')
                        initialText += Environment.NewLine;
                    File.WriteAllText(path, initialText + normalized + Environment.NewLine, utf8NoBom);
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

                MarkHidden(path);
                MarkHidden(legacyPath);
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
