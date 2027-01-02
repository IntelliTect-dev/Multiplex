using System.ComponentModel;
using System.Text.Json;
using PuppeteerSharp;
using Docs = Multiplex.Sites.WhatsApp.WhatsAppDocs;

namespace Multiplex.Sites.WhatsApp;

/// <summary>
/// One person's WhatsApp, through WhatsApp Web's own page (#594). Reading never opens a chat, so it marks nothing read.
/// A message is sent once and never again by itself.
/// </summary>
public sealed class WhatsAppClient(IWhatsAppPage page)
{
    public const int MaxChats = 200;
    public const int MaxMessages = 200;
    public const int MaxResults = 50;
    public const int MaxPage = 1000;
    public const int MaxTextLength = 4096;

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web);

    public Task<WhatsAppState> GetStateAsync(CancellationToken ct) => AskAsync<WhatsAppState>("state", new { }, ct);

    [Description(Docs.ListChats)]
    public Task<WhatsAppChatPage> ListChatsAsync(string? query, bool unreadOnly, bool archived, int offset, int limit, CancellationToken ct)
    {
        InRange(offset, 0, int.MaxValue, nameof(offset));
        InRange(limit, 1, MaxChats, nameof(limit));
        return AskAsync<WhatsAppChatPage>("chats", new { query, unreadOnly, archived, offset, limit }, ct);
    }

    /// <summary>One chat by its id.</summary>
    public Task<WhatsAppChat> GetChatAsync(string chatId, CancellationToken ct) =>
        AskAsync<WhatsAppChat>("chat", new { chatId = Required(chatId, nameof(chatId)) }, ct);

    [Description(Docs.ReadMessages)]
    public Task<WhatsAppConversation> ReadMessagesAsync(string chatId, string? beforeMessageId, int limit, CancellationToken ct)
    {
        InRange(limit, 1, MaxMessages, nameof(limit));
        beforeMessageId = string.IsNullOrWhiteSpace(beforeMessageId) ? null : beforeMessageId.Trim();
        return AskAsync<WhatsAppConversation>("messages", new { chatId = Required(chatId, nameof(chatId)), beforeMessageId, limit }, ct);
    }

    [Description(Docs.SearchMessages)]
    public Task<WhatsAppSearchPage> SearchMessagesAsync(string query, string? chatId, int page, int limit, CancellationToken ct)
    {
        InRange(page, 1, MaxPage, nameof(page));
        InRange(limit, 1, MaxResults, nameof(limit));
        chatId = string.IsNullOrWhiteSpace(chatId) ? null : chatId.Trim();
        return AskAsync<WhatsAppSearchPage>("search", new { query = Required(query, nameof(query)), chatId, page, limit }, ct);
    }

    [Description(Docs.GetMedia)]
    public async Task<WhatsAppMedia> GetMediaAsync(string messageId, long maxBytes, CancellationToken ct)
    {
        var answer = await AskAsync<MediaAnswer>("media", new { messageId = Required(messageId, nameof(messageId)), maxBytes }, ct).ConfigureAwait(false);
        return new WhatsAppMedia(answer.Message, answer.Base64);
    }

    [Description(Docs.SendMessage)]
    public async Task<WhatsAppMessage> SendTextAsync(string chatId, string text, CancellationToken ct)
    {
        chatId = Required(chatId, nameof(chatId));
        text = CheckText(text);
        ct.ThrowIfCancellationRequested();
        JsonElement answer;
        try
        {
            // Not canceled from here on: a canceled wait would not take the message back.
            answer = await page.AskAsync("send", new { chatId, message = text }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not SiteException)
        {
            throw new WhatsAppSendUncheckedException();
        }
        // The page gives these three only before it hands the message to WhatsApp.
        if (ErrorOf(answer) is "input" or "not_found" or "layout") throw Failure(answer);
        try
        {
            return Read<WhatsAppMessage>("send", answer);
        }
        catch (SiteException)
        {
            throw new WhatsAppSendUncheckedException();
        }
    }

    /// <summary>The text as WhatsApp sends it, without blank ends; refuses one that it would not send as one message.</summary>
    public static string CheckText(string text)
    {
        text = (text ?? "").ReplaceLineEndings("\n").Trim();
        if (text.Length == 0) throw new WhatsAppInputException("Give the text of the message. Nothing was sent.");
        return text.Length <= MaxTextLength
            ? text
            : throw new WhatsAppInputException($"The text has {text.Length} characters; one message holds at most {MaxTextLength}. Nothing was sent.");
    }

    private async Task<T> AskAsync<T>(string operation, object arguments, CancellationToken ct)
    {
        try
        {
            return Read<T>(operation, await page.AskAsync(operation, arguments, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is PuppeteerException or TimeoutException)
        {
            throw new SiteUnavailableException("The browser with WhatsApp Web stopped answering. Try again.");
        }
    }

    private static T Read<T>(string operation, JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("ok", out var ok)) throw Failure(answer);
        try
        {
            return ok.Deserialize<T>(s_json) ?? throw new JsonException();
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            throw new SiteLayoutChangedException("WhatsApp Web", $"the expected answer to '{operation}'");
        }
    }

    private static string? ErrorOf(JsonElement answer) =>
        answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("error", out var error) ? error.GetString() : null;

    private static SiteException Failure(JsonElement answer)
    {
        if (ErrorOf(answer) is not { } error) return new SiteLayoutChangedException("WhatsApp Web", "an answer");
        var message = answer.TryGetProperty("message", out var said) ? said.GetString() ?? "" : "";
        return error switch
        {
            "not_found" => new SiteNotFoundException(message),
            "input" or "too_large" or "gone" => new WhatsAppInputException(message),
            "busy" => new SiteBusyException(message),
            "layout" => new SiteLayoutChangedException("WhatsApp Web", message),
            "unchecked" => new WhatsAppSendUncheckedException(),
            _ => new SiteUnavailableException($"WhatsApp Web's page could not answer ({message}). Try again; if it keeps failing, the WhatsApp service needs updating."),
        };
    }

    private static string Required(string value, string name) =>
        string.IsNullOrWhiteSpace(value) ? throw new WhatsAppInputException($"Give {name}.") : value.Trim();

    private static void InRange(int value, int least, int most, string name)
    {
        if (value < least || value > most)
            throw new WhatsAppInputException(most == int.MaxValue ? $"{name} must be at least {least}." : $"{name} must be from {least} to {most}.");
    }

    private sealed record MediaAnswer(WhatsAppMessage Message, byte[] Base64);
}
