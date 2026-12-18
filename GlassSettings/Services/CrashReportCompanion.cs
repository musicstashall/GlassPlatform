using System.Text.Json;

namespace GlassSettings.Services;

/// <summary>Legacy v1 companion recognition and cleanup; text reports are the only user-facing artifact.</summary>
internal static class CrashReportCompanion
{
    internal const string ReportSuffix = ".report.txt";
    internal const string JsonSuffix = ".report.json";
    internal const long MaxBytes = 1024 * 1024;

    internal static string GetPath(string reportPath)
    {
        if (reportPath.EndsWith(ReportSuffix, StringComparison.OrdinalIgnoreCase))
            return reportPath[..^4] + ".json";
        if (reportPath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            return reportPath[..^4] + JsonSuffix;
        return Path.ChangeExtension(reportPath, JsonSuffix);
    }

    internal static string? TryReadOwner(string companionPath)
    {
        try
        {
            if (!File.Exists(companionPath) || new FileInfo(companionPath).Length > MaxBytes)
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(companionPath));
            var owner = TryReadOwner(doc.RootElement);
            return owner is not null && string.Equals(GetPath(owner), Path.GetFileName(companionPath), StringComparison.OrdinalIgnoreCase)
                ? owner : null;
        }
        catch { return null; }
    }

    internal static string? TryReadOwner(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version != 1
            || !root.TryGetProperty("summary", out var summary) || summary.ValueKind != JsonValueKind.Object
            || !summary.TryGetProperty("engine", out var engine) || engine.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(engine.GetString())
            || !summary.TryGetProperty("process", out var process) || process.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(process.GetString())
            || !root.TryGetProperty("reportTextSha256", out var hash) || hash.ValueKind != JsonValueKind.String
            || hash.GetString() is not { Length: 64 } hex || !hex.All(Uri.IsHexDigit)
            || !root.TryGetProperty("reportFile", out var file) || file.ValueKind != JsonValueKind.String
            || file.GetString() is not { } name || string.IsNullOrWhiteSpace(name)
            || name.Contains('/') || name.Contains('\\') || name.Contains(':') || name.Contains('<') || name.Contains('>')
            || name.Contains('"') || name.Contains('|') || name.Contains('?') || name.Contains('*') || name.Any(char.IsControl)
            || Path.GetFileName(name) != name)
            return null;
        return name;
    }

    internal static void TryRemove(string reportPath)
    {
        if (string.IsNullOrWhiteSpace(reportPath))
            return;
        try
        {
            var path = GetPath(reportPath);
            var owner = TryReadOwner(path);
            if (owner is not null && string.Equals(owner, Path.GetFileName(reportPath), StringComparison.OrdinalIgnoreCase))
                File.Delete(path);
        }
        catch { }
    }
}
