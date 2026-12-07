using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace GlassFeedbackBot;

internal sealed class TelegramRelay(HttpClient client, string token, long chatId)
{
    private readonly string _chatId = chatId.ToString(CultureInfo.InvariantCulture);

    public async Task<bool> IsPrivateDestinationAsync(CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent([new("chat_id", _chatId)]);
        using var reply = await CallAsync("getChat", content, cancellationToken);
        return TryGetResult(reply, out var chat)
            && HasExpectedId(chat)
            && chat.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String
            && type.GetString() is "group" or "supergroup" or "channel"
            && !HasPublicUsername(chat);
    }

    public async Task<bool> SendAsync(string ticketId, string message, Stream? dump, CancellationToken cancellationToken)
    {
        if (dump is null)
        {
            using var form = new FormUrlEncodedContent([
                new("chat_id", _chatId),
                new("text", message),
                new("link_preview_options", "{\"is_disabled\":true}"),
            ]);
            using var reply = await CallAsync("sendMessage", form, cancellationToken);
            return IsDelivered(reply);
        }

        using var formWithDump = new MultipartFormDataContent();
        formWithDump.Add(new StringContent(_chatId), "chat_id");
        formWithDump.Add(new StringContent(message), "caption");
        var document = new StreamContent(dump);
        document.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        formWithDump.Add(document, "document", $"{ticketId}.dmp");
        using var dumpReply = await CallAsync("sendDocument", formWithDump, cancellationToken);
        return IsDelivered(dumpReply);
    }

    private async Task<JsonDocument?> CallAsync(string method, HttpContent content, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.PostAsync($"https://api.telegram.org/bot{token}/{method}", content, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;
            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            return null;
        }
    }

    private bool IsDelivered(JsonDocument? reply) =>
        TryGetResult(reply, out var result)
        && result.TryGetProperty("message_id", out var id)
        && id.ValueKind == JsonValueKind.Number
        && id.TryGetInt64(out var messageId)
        && messageId > 0
        && result.TryGetProperty("chat", out var chat)
        && HasExpectedId(chat);

    private bool HasExpectedId(JsonElement chat) =>
        chat.ValueKind == JsonValueKind.Object
        && chat.TryGetProperty("id", out var id)
        && id.ValueKind == JsonValueKind.Number
        && id.TryGetInt64(out var value)
        && value == chatId;

    private static bool HasPublicUsername(JsonElement chat) =>
        (chat.TryGetProperty("username", out var username)
            && username.ValueKind != JsonValueKind.Null
            && (username.ValueKind != JsonValueKind.String || !string.IsNullOrWhiteSpace(username.GetString())))
        || (chat.TryGetProperty("active_usernames", out var usernames)
            && (usernames.ValueKind != JsonValueKind.Array || usernames.GetArrayLength() != 0));

    private static bool TryGetResult(JsonDocument? reply, out JsonElement result)
    {
        result = default;
        return reply is not null
            && reply.RootElement.ValueKind == JsonValueKind.Object
            && reply.RootElement.TryGetProperty("ok", out var ok)
            && ok.ValueKind == JsonValueKind.True
            && reply.RootElement.TryGetProperty("result", out result)
            && result.ValueKind == JsonValueKind.Object;
    }
}
