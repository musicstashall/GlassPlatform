using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GlassSettings.Services;

/// <summary>Заявка для <c>POST /v1/reports</c> (контракт <c>docs/GlassFeedbackBot/AGENT_HANDOFF.md</c>).</summary>
internal sealed record FeedbackReportPayload(
    string Description,
    string WindowsVersion,
    string WindowsArchitecture,
    Dictionary<string, string> Products,
    bool DumpConsent);

internal sealed record FeedbackReceipt(string TicketId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(FeedbackReportPayload))]
[JsonSerializable(typeof(FeedbackReceipt))]
internal sealed partial class FeedbackJsonContext : JsonSerializerContext;

/// <summary>Итог отправки: номер заявки либо категория ошибки для локализованного текста.</summary>
internal enum FeedbackSendStatus
{
    Delivered,
    InvalidData,
    InvalidDump,
    TooLarge,
    UnsupportedMediaType,
    RateLimited,
    Insecure,
    Timeout,
    DeliveryFailed,
    Unavailable,
    NotConfigured
}

internal readonly record struct FeedbackSendResult(FeedbackSendStatus Status, string? TicketId)
{
    public bool IsDelivered => Status == FeedbackSendStatus.Delivered;
}

/// <summary>
/// Клиент приёмника GlassFeedbackBot. Только HTTPS-адрес из конфигурации сборки,
/// без редиректов и без токена: токен бота хранится на сервере.
/// </summary>
internal static class FeedbackClient
{
    private const string VersionHeader = "X-Glass-Feedback-Version";
    private const string ReportPartName = "report";
    private const string DumpPartName = "dump";
    private const int MaxDumpBytes = 32 * 1024 * 1024;
    private const int MinimumDumpBytes = 32;
    private const int MaxResponseBytes = 4 * 1024;

    public static long? GetValidDumpSize(string path)
    {
        using var dump = OpenValidatedDump(path);
        return dump?.Length;
    }

    private static FileStream? OpenValidatedDump(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !string.Equals(Path.GetExtension(path), ".dmp", StringComparison.OrdinalIgnoreCase))
            return null;

        FileStream? stream = null;
        try
        {
            stream = File.OpenRead(path);
            if (stream.Length is < MinimumDumpBytes or > MaxDumpBytes)
                return null;

            Span<byte> signature = stackalloc byte[4];
            if (stream.ReadAtLeast(signature, signature.Length, false) != signature.Length || !signature.SequenceEqual("MDMP"u8))
                return null;

            stream.Position = 0;
            var validated = stream;
            stream = null;
            return validated;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    public static async Task<FeedbackSendResult> SendAsync(
        FeedbackReportPayload report,
        string? dumpPath,
        CancellationToken cancellationToken)
    {
        var uri = FeedbackEndpoint.ReportsUri;
        if (uri is null)
            return new FeedbackSendResult(FeedbackSendStatus.NotConfigured, null);

        if (report.DumpConsent != !string.IsNullOrWhiteSpace(dumpPath))
            return new FeedbackSendResult(FeedbackSendStatus.InvalidDump, null);

        try
        {
            using var dump = report.DumpConsent
                ? await Task.Run(() => OpenValidatedDump(dumpPath), cancellationToken).ConfigureAwait(false)
                : null;
            if (report.DumpConsent && dump is null)
                return new FeedbackSendResult(FeedbackSendStatus.InvalidDump, null);

            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(15)
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(90),
                MaxResponseContentBufferSize = MaxResponseBytes
            };
            using var content = BuildMultipart(report, dump);

            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = content };
            request.Headers.TryAddWithoutValidation(VersionHeader, "1");

            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var receipt = await JsonSerializer
                    .DeserializeAsync(body, FeedbackJsonContext.Default.FeedbackReceipt, cancellationToken)
                    .ConfigureAwait(false);
                return receipt?.TicketId is { Length: 19 } ticketId
                       && ticketId.StartsWith("GP-", StringComparison.Ordinal)
                       && ticketId.AsSpan(3).IndexOfAnyExcept("0123456789ABCDEF") < 0
                    ? new FeedbackSendResult(FeedbackSendStatus.Delivered, ticketId)
                    : new FeedbackSendResult(FeedbackSendStatus.DeliveryFailed, null);
            }

            return new FeedbackSendResult(MapStatus(response.StatusCode), null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new FeedbackSendResult(FeedbackSendStatus.Timeout, null);
        }
        catch (JsonException)
        {
            return new FeedbackSendResult(FeedbackSendStatus.DeliveryFailed, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            return new FeedbackSendResult(FeedbackSendStatus.Unavailable, null);
        }
    }

    private static HttpContent BuildMultipart(FeedbackReportPayload report, Stream? dump)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(report, FeedbackJsonContext.Default.FeedbackReportPayload);
        var content = new MultipartFormDataContent();
        var reportPart = new ByteArrayContent(json);
        reportPart.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        content.Add(reportPart, ReportPartName);

        if (dump is not null)
        {
            var dumpPart = new StreamContent(dump);
            dumpPart.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            content.Add(dumpPart, DumpPartName, "dump.dmp");
        }

        return content;
    }

    private static FeedbackSendStatus MapStatus(HttpStatusCode status) => (int)status switch
    {
        400 => FeedbackSendStatus.InvalidData,
        413 => FeedbackSendStatus.TooLarge,
        415 => FeedbackSendStatus.UnsupportedMediaType,
        429 => FeedbackSendStatus.RateLimited,
        403 => FeedbackSendStatus.Insecure,
        408 => FeedbackSendStatus.Timeout,
        503 => FeedbackSendStatus.Unavailable,
        _ => FeedbackSendStatus.DeliveryFailed
    };
}
