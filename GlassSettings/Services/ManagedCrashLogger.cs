using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace GlassSettings.Services;

/// <summary>
/// Записывает диагностический sidecar-файл <c>{exe}.{pid}.managed.log</c> при необработанных
/// исключениях .NET 9 в GlassSettings, чтобы отчёт по дампу содержал managed-исключение и стек
/// даже без SOS/DAC.
/// </summary>
public static class ManagedCrashLogger
{
    private const int MaxLogChars = 64 * 1024;
    private const int MaxExceptionDepth = 8;
    private static readonly object WriteLock = new();

    public static void WriteUnhandledException(string source, Exception? exception, bool isTerminating)
    {
        if (exception is null)
            return;

        try
        {
            var folder = CrashDumpCatalog.ResolvePlatformFolder();
            if (string.IsNullOrWhiteSpace(folder))
                return;
            Directory.CreateDirectory(folder);

            var pid = Environment.ProcessId;
            var exeName = GetCurrentExeFileName();
            var path = Path.Combine(folder, $"{exeName}.{pid}.managed.log");

            var sb = new StringBuilder(4096);
            sb.AppendLine($"TimestampUtc: {DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)}");
            sb.AppendLine($"Source: {source}");
            sb.AppendLine($"IsTerminating: {isTerminating}");
            sb.AppendLine($"Process: {exeName} (PID={pid}, TID={Environment.CurrentManagedThreadId})");
            sb.AppendLine($"Architecture: {RuntimeInformation.ProcessArchitecture}");
            sb.AppendLine($"Runtime: {RuntimeInformation.FrameworkDescription}");
            sb.AppendLine($"OS: {RuntimeInformation.OSDescription}");
            sb.AppendLine();
            AppendException(sb, exception, 0);

            var text = sb.Length > MaxLogChars
                ? sb.ToString(0, MaxLogChars) + "\r\n... [truncated]\r\n"
                : sb.ToString();

            lock (WriteLock)
            {
                File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
        }
        catch
        {
            // Никогда не бросаем исключение из обработчика падения.
        }
    }

    public static string? TryReadSidecarForDump(string dumpPath, int maxChars = MaxLogChars)
    {
        if (string.IsNullOrWhiteSpace(dumpPath))
            return null;

        try
        {
            var dumpDir = Path.GetDirectoryName(dumpPath);
            var dumpFileName = Path.GetFileName(dumpPath);
            if (string.IsNullOrWhiteSpace(dumpFileName))
                return null;

            var sidecarName = dumpFileName.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase)
                ? dumpFileName[..^4] + ".managed.log"
                : dumpFileName + ".managed.log";

            var candidates = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(dumpDir))
                candidates.Add(Path.Combine(dumpDir, sidecarName));

            var platformDir = CrashDumpCatalog.ResolvePlatformFolder();
            if (!string.IsNullOrWhiteSpace(platformDir) &&
                !string.Equals(dumpDir, platformDir, StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(Path.Combine(platformDir, sidecarName));
            }

            foreach (var candidate in candidates)
            {
                if (!File.Exists(candidate))
                    continue;

                var info = new FileInfo(candidate);
                if (info.Length == 0 || info.Length > 512 * 1024)
                    continue;

                var text = File.ReadAllText(candidate, Encoding.UTF8);
                if (text.Length > maxChars)
                    text = text[..maxChars] + "\r\n... [truncated]";
                return text;
            }
        }
        catch
        {
            // Sidecar — необязательное дополнение.
        }

        return null;
    }

    private static string GetCurrentExeFileName()
    {
        try
        {
            var p = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(p))
            {
                var name = Path.GetFileName(p);
                if (!string.IsNullOrWhiteSpace(name))
                    return name;
            }
        }
        catch
        {
        }

        return "GlassSettings.exe";
    }

    private static void AppendException(StringBuilder sb, Exception ex, int depth)
    {
        if (depth > MaxExceptionDepth || sb.Length >= MaxLogChars)
            return;

        var prefix = depth == 0 ? "Exception" : $"InnerException[{depth}]";
        sb.AppendLine($"{prefix}: {ex.GetType().FullName}");
        sb.AppendLine($"HResult: 0x{unchecked((uint)ex.HResult):X8}");
        if (!string.IsNullOrWhiteSpace(ex.Message))
            sb.AppendLine($"Message: {ex.Message}");
        if (!string.IsNullOrWhiteSpace(ex.Source))
            sb.AppendLine($"Source: {ex.Source}");
        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            sb.AppendLine("StackTrace:");
            sb.AppendLine(ex.StackTrace);
        }

        if (ex is AggregateException agg && agg.InnerExceptions.Count > 1)
        {
            for (var i = 0; i < agg.InnerExceptions.Count && i < 6; i++)
            {
                sb.AppendLine();
                AppendException(sb, agg.InnerExceptions[i], depth + 1);
            }
        }
        else if (ex.InnerException is not null)
        {
            sb.AppendLine();
            AppendException(sb, ex.InnerException, depth + 1);
        }
    }
}
