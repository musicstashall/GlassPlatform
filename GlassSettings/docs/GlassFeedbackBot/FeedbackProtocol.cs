using System.Text.Json.Serialization;

namespace GlassFeedbackBot;

internal static class FeedbackProtocol
{
    public const string Route = "/v1/reports";
    public const string VersionHeader = "X-Glass-Feedback-Version";
    public const string ReportPartName = "report";
    public const string DumpPartName = "dump";
    public const int MaxDescriptionLength = 600;
    public const int MaxWindowsVersionLength = 56;
    public const int MaxProductVersionLength = 24;
    public const int MaxReportBytes = 16 * 1024;
    public const int MaxDumpBytes = 32 * 1024 * 1024;
    public const int MinimumDumpBytes = 32;
    public const int MaxRequestBytes = MaxDumpBytes + MaxReportBytes + 8 * 1024;

    private static readonly Dictionary<string, string> ProductNames = new(StringComparer.Ordinal)
    {
        ["platform-x64"] = "GlassPlatform x64",
        ["platform-x86"] = "GlassPlatform x86",
        ["settings"] = "GlassSettings",
        ["openglass"] = "OpenGlass",
        ["secureuxtheme"] = "SecureUxTheme",
        ["openglass-resources"] = "OpenGlass Resources",
    };

    public static bool IsValid(FeedbackReport? report, bool hasDump) =>
        report is not null
        && !string.IsNullOrWhiteSpace(report.Description)
        && report.Description.Length <= MaxDescriptionLength
        && report.Description.All(c => !char.IsControl(c) || c is '\r' or '\n' or '\t')
        && IsVersionText(report.WindowsVersion, MaxWindowsVersionLength, windows: true)
        && report.WindowsArchitecture is "x64" or "x86" or "arm64" or "arm" or "unknown"
        && report.Products is not null
        && report.Products.All(p => ProductNames.ContainsKey(p.Key) && IsVersionText(p.Value, MaxProductVersionLength))
        && report.DumpConsent == hasDump;

    public static string FormatMessage(FeedbackReport report, string ticketId)
    {
        var lines = new List<string>
        {
            $"GlassPlatform · {ticketId}",
            $"Windows: {report.WindowsVersion} ({report.WindowsArchitecture})",
        };
        foreach (var (id, name) in ProductNames)
        {
            if (report.Products.TryGetValue(id, out var version))
                lines.Add($"{name}: {version}");
        }
        lines.Add("");
        lines.Add(report.Description.Trim());
        return string.Join('\n', lines);
    }

    private static bool IsVersionText(string? value, int max, bool windows = false) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= max
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+'
            || windows && c is ' ' or '(' or ')');
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FeedbackReport(
    string Description,
    string WindowsVersion,
    string WindowsArchitecture,
    Dictionary<string, string> Products,
    bool DumpConsent);

internal sealed record FeedbackReceipt(string TicketId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(FeedbackReport))]
[JsonSerializable(typeof(FeedbackReceipt))]
internal sealed partial class FeedbackJsonContext : JsonSerializerContext;
