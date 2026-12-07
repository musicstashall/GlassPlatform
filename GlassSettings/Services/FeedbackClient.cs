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

    /// <summary>Дамп принят к отправке: MDMP и размер в допустимых границах.</summary>
    public static bool TryValidateDump(string path, out long sizeBytes)
    {
        sizeBytes = 0;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return false;

            sizeBytes = info.Length;
            if (sizeBytes < MinimumDumpBytes || sizeBytes > MaxDumpBytes)
                return false;

            using var stream = File.OpenRead(path);
            Span<byte> signature = stackalloc byte[4];
            return stream.ReadAtLeast(signature, signature.Length, throwOnEndOfStream: false) == signature.Length
                   && signature.SequenceEqual("MDMP"u8);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"GlassSettings feedback dump check failed: {ex}");
            return false;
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

        try
        {
            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(15)
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(90) };
            using var content = BuildMultipart(report, dumpPath, out var dumpStream);
            using var dumpDescriptor = dumpStream;

            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = content };
            request.Headers.TryAddWithoutValidation(VersionHeader, "1");

            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var receipt = await JsonSerializer
                    .DeserializeAsync(body, FeedbackJsonContext.Default.FeedbackReceipt, cancellationToken)
                    .ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(receipt?.TicketId)
                    ? new FeedbackSendResult(FeedbackSendStatus.DeliveryFailed, null)
                    : new FeedbackSendResult(FeedbackSendStatus.Delivered, receipt!.TicketId);
            }

            return new FeedbackSendResult(MapStatus(response.StatusCode), null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new FeedbackSendResult(FeedbackSendStatus.Timeout, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"GlassSettings feedback send failed: {ex}");
            return new FeedbackSendResult(FeedbackSendStatus.Unavailable, null);
        }
    }

    private static HttpContent BuildMultipart(
        FeedbackReportPayload report,
        string? dumpPath,
        out FileStream? dumpStream)
    {
        dumpStream = null;
        var content = new MultipartFormDataContent();

        var json = JsonSerializer.SerializeToUtf8Bytes(report, FeedbackJsonContext.Default.FeedbackReportPayload);
        var reportPart = new ByteArrayContent(json);
        reportPart.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        // Часть report — строго без filename: сервер отклоняет вложение в метаданных.
        // HttpContent с одним именем не пишет filename= (в отличие от Add(content, name, fileName)).
        content.Add(reportPart, ReportPartName);

        if (string.IsNullOrWhiteSpace(dumpPath) || !report.DumpConsent)
            return content;

        try
        {
            dumpStream = File.OpenRead(dumpPath);
            var dumpPart = new StreamContent(dumpStream);
            dumpPart.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            content.Add(dumpPart, DumpPartName, "dump.dmp");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Файл перестал читаться: заявку без вложения не отправляем — DumpConsent уже true,
            // сервер отклонил бы её как несогласованную.
            content.Dispose();
            dumpStream?.Dispose();
            dumpStream = null;
            throw;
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
        _ => FeedbackSendStatus.DeliveryFailed
    };
}
