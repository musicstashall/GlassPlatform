using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using GlassFeedbackBot;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

var token = Environment.GetEnvironmentVariable("GLASS_TELEGRAM_BOT_TOKEN");
var destination = Environment.GetEnvironmentVariable("GLASS_TELEGRAM_CHAT_ID");
if (token is null || !Regex.IsMatch(token, @"\A[0-9]{1,20}:[A-Za-z0-9_-]{20,100}\z")
    || !long.TryParse(destination, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var chatId)
    || chatId >= 0)
{
    Console.Error.WriteLine("Configure GLASS_TELEGRAM_BOT_TOKEN and a negative GLASS_TELEGRAM_CHAT_ID for a private support chat.");
    return 1;
}

var builder = WebApplication.CreateBuilder(args);
if (string.IsNullOrEmpty(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://127.0.0.1:8080");

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = FeedbackProtocol.MaxRequestBytes;
    options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
});
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    options.RequireHeaderSymmetry = true;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
    options.KnownProxies.Add(IPAddress.Loopback);
    options.KnownProxies.Add(IPAddress.IPv6Loopback);
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<HttpContext, string>(_ => RateLimitPartition.GetConcurrencyLimiter(
            "active", _ => new ConcurrencyLimiterOptions { PermitLimit = 4, QueueLimit = 0 })),
        PartitionedRateLimiter.Create<HttpContext, string>(_ => RateLimitPartition.GetFixedWindowLimiter(
            "global", _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) })),
        PartitionedRateLimiter.Create<HttpContext, string>(context => RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.MapToIPv6().ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 3, Window = TimeSpan.FromMinutes(1) })));
});

using var telegramClient = new HttpClient(new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseCookies = false,
    ConnectTimeout = TimeSpan.FromSeconds(10),
})
{
    Timeout = TimeSpan.FromSeconds(45),
    MaxResponseContentBufferSize = 64 * 1024,
};
var telegram = new TelegramRelay(telegramClient, token, chatId);

var app = builder.Build();
app.UseForwardedHeaders();
app.Use(async (context, next) =>
{
    var remote = context.Connection.RemoteIpAddress;
    if (!context.Request.IsHttps && (remote is null || !IPAddress.IsLoopback(remote)))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next(context);
});
app.UseRateLimiter();
app.MapPost(FeedbackProtocol.Route,
    (HttpRequest request, CancellationToken cancellationToken) => ReceiveAsync(request, telegram, cancellationToken));
await app.RunAsync();
return 0;

static async Task<IResult> ReceiveAsync(HttpRequest request, TelegramRelay telegram, CancellationToken requestAborted)
{
    if (!request.Headers.TryGetValue(FeedbackProtocol.VersionHeader, out var version) || version.Count != 1 || version[0] != "1")
        return Results.BadRequest();
    if (request.ContentLength is > FeedbackProtocol.MaxRequestBytes)
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType)
        || !string.Equals(contentType.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    var boundary = HeaderUtilities.RemoveQuotes(contentType.Boundary).Value;
    if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > 70)
        return Results.BadRequest();

    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
    timeout.CancelAfter(TimeSpan.FromMinutes(2));
    var cancellationToken = timeout.Token;

    try
    {
        var parts = new MultipartReader(boundary, request.Body)
        {
            HeadersCountLimit = 8,
            HeadersLengthLimit = 2 * 1024,
            BodyLengthLimit = FeedbackProtocol.MaxRequestBytes,
        };
        var metadata = await parts.ReadNextSectionAsync(cancellationToken);
        if (metadata is null || !TryGetFileName(metadata, FeedbackProtocol.ReportPartName, out var reportFileName)
            || reportFileName is not null)
            return Results.BadRequest();

        var json = new byte[FeedbackProtocol.MaxReportBytes + 1];
        var count = await metadata.Body.ReadAtLeastAsync(json, json.Length, false, cancellationToken);
        if (count > FeedbackProtocol.MaxReportBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        var report = JsonSerializer.Deserialize(json.AsSpan(0, count), FeedbackJsonContext.Default.FeedbackReport);
        var attachment = await parts.ReadNextSectionAsync(cancellationToken);
        if (!FeedbackProtocol.IsValid(report, attachment is not null))
            return Results.BadRequest();

        if (attachment is null)
            return await SubmitAsync(telegram, report!, null, cancellationToken);
        if (!TryGetFileName(attachment, FeedbackProtocol.DumpPartName, out var name)
            || name is null || !name.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase))
            return Results.BadRequest();

        await using var dump = new FileBufferingReadStream(attachment.Body, 64 * 1024, FeedbackProtocol.MaxDumpBytes + 1L, Path.GetTempPath);
        var signature = new byte[4];
        if (await dump.ReadAtLeastAsync(signature, signature.Length, false, cancellationToken) != signature.Length
            || !signature.AsSpan().SequenceEqual("MDMP"u8))
            return Results.BadRequest();

        var buffer = new byte[64 * 1024];
        while (dump.Length <= FeedbackProtocol.MaxDumpBytes)
        {
            var remaining = (int)Math.Min(buffer.Length, FeedbackProtocol.MaxDumpBytes + 1L - dump.Length);
            if (await dump.ReadAsync(buffer.AsMemory(0, remaining), cancellationToken) == 0)
                break;
        }
        if (dump.Length > FeedbackProtocol.MaxDumpBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        if (dump.Length < FeedbackProtocol.MinimumDumpBytes || await parts.ReadNextSectionAsync(cancellationToken) is not null)
            return Results.BadRequest();

        dump.Position = 0;
        return await SubmitAsync(telegram, report!, dump, cancellationToken);
    }
    catch (BadHttpRequestException ex)
    {
        return Results.StatusCode(ex.StatusCode);
    }
    catch (Exception ex) when (ex is JsonException or InvalidDataException)
    {
        return Results.BadRequest();
    }
    catch (IOException)
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
    catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
    {
        return Results.StatusCode(StatusCodes.Status408RequestTimeout);
    }
}

static bool TryGetFileName(MultipartSection part, string expected, out string? fileName)
{
    fileName = null;
    if (!ContentDispositionHeaderValue.TryParse(part.ContentDisposition, out var disposition)
        || !string.Equals(disposition.DispositionType.Value, "form-data", StringComparison.OrdinalIgnoreCase)
        || !string.Equals(HeaderUtilities.RemoveQuotes(disposition.Name).Value, expected, StringComparison.Ordinal))
        return false;
    if (disposition.FileNameStar.HasValue || disposition.FileName.HasValue)
    {
        var value = disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName;
        fileName = HeaderUtilities.RemoveQuotes(value).Value;
    }
    return true;
}

static async Task<IResult> SubmitAsync(TelegramRelay telegram, FeedbackReport report, Stream? dump, CancellationToken cancellationToken)
{
    var ticketId = $"GP-{Convert.ToHexString(RandomNumberGenerator.GetBytes(8))}";
    var message = FeedbackProtocol.FormatMessage(report, ticketId);
    if (message.Length > 1024)
        return Results.BadRequest();
    if (!await telegram.IsPrivateDestinationAsync(cancellationToken))
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    if (!await telegram.SendAsync(ticketId, message, dump, cancellationToken))
        return Results.StatusCode(StatusCodes.Status502BadGateway);
    return Results.Json(new FeedbackReceipt(ticketId), FeedbackJsonContext.Default.FeedbackReceipt);
}
