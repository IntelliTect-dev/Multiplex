using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Multiplex.Sites.WhatsApp;
using Docs = Multiplex.Sites.WhatsApp.WhatsAppDocs;

namespace Multiplex.Web.Services.WhatsApp;

/// <summary>WhatsApp, <c>/whatsapp/mcp</c>: the signed-in person's chats, messages, search and media, and sending one message.</summary>
[McpServerToolType]
[McpEndpoint(WhatsAppServiceRegistration.Slug)]
public static class WhatsAppTools
{
    private const string Prefix = WhatsAppServiceRegistration.Slug + "_";
    private const string SendTool = Prefix + "send_message";

    /// <summary>What an assistant can take in one answer.</summary>
    private const long MaxMediaBytes = 5 * 1024 * 1024;

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // The text goes to an assistant, not into a page: keep it readable.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [McpServerTool(Name = Prefix + "list_chats", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.ListChats)]
    public static async Task<CallToolResult> ListChats(
        WhatsAppAccount account,
        [Description(Docs.Query)] string? query = null,
        [Description(Docs.UnreadOnly)] bool unreadOnly = false,
        [Description(Docs.Archived)] bool archived = false,
        [Description(Docs.Offset)] int offset = 0,
        [Description(Docs.ChatLimit)] int limit = 30,
        CancellationToken ct = default) =>
        Answer(await account.RunAsync(w => w.ListChatsAsync(query, unreadOnly, archived, offset, limit, ct), ct).ConfigureAwait(false));

    [McpServerTool(Name = Prefix + "read_messages", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.ReadMessages)]
    public static async Task<CallToolResult> ReadMessages(
        WhatsAppAccount account,
        [Description(Docs.ChatId)] string chatId,
        [Description(Docs.BeforeMessageId)] string? beforeMessageId = null,
        [Description(Docs.MessageLimit)] int limit = 30,
        CancellationToken ct = default) =>
        Answer(await account.RunAsync(w => w.ReadMessagesAsync(chatId, beforeMessageId, limit, ct), ct).ConfigureAwait(false));

    [McpServerTool(Name = Prefix + "search_messages", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.SearchMessages)]
    public static async Task<CallToolResult> SearchMessages(
        WhatsAppAccount account,
        [Description(Docs.SearchQuery)] string query,
        [Description(Docs.SearchChatId)] string? chatId = null,
        [Description(Docs.Page)] int page = 1,
        [Description(Docs.SearchLimit)] int limit = 20,
        CancellationToken ct = default) =>
        Answer(await account.RunAsync(w => w.SearchMessagesAsync(query, chatId, page, limit, ct), ct).ConfigureAwait(false));

    [McpServerTool(Name = Prefix + "get_media", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.GetMedia)]
    public static async Task<CallToolResult> GetMedia(
        WhatsAppAccount account,
        [Description(Docs.MessageId)] string messageId,
        CancellationToken ct = default)
    {
        var media = await account.RunAsync(w => w.GetMediaAsync(messageId, MaxMediaBytes, ct), ct).ConfigureAwait(false);
        var answer = Answer(media.Message);
        answer.Content.Add(media.MimeType switch
        {
            var type when type.StartsWith("image/", StringComparison.Ordinal) => ImageContentBlock.FromBytes(media.Data, type),
            var type when type.StartsWith("audio/", StringComparison.Ordinal) => AudioContentBlock.FromBytes(media.Data, type),
            var type => new EmbeddedResourceBlock
            {
                Resource = BlobResourceContents.FromBytes(media.Data, "whatsapp://media/" + Uri.EscapeDataString(media.Message.MessageId), type),
            },
        });
        return answer;
    }

    [McpServerTool(Name = SendTool, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true),
     Description(Docs.SendMessage)]
    public static async Task<CallToolResult> SendMessage(
        WhatsAppAccount account,
        ConfirmTokens confirmTokens,
        [Description(Docs.ChatId)] string chatId,
        [Description(Docs.Text)] string text,
        [Description(Docs.ConfirmToken)] string? confirm_token = null,
        CancellationToken ct = default)
    {
        var (chat, message) = await account.RunAsync(async w =>
        {
            var checkedText = WhatsAppClient.CheckText(text);
            var found = await w.GetChatAsync(chatId, ct).ConfigureAwait(false);
            return found.CanSend ? (found, checkedText) : throw new WhatsAppInputException("The person cannot send messages in this chat. Nothing was sent.");
        }, ct).ConfigureAwait(false);
        var arguments = new Dictionary<string, string?> { ["chatId"] = chat.ChatId, ["text"] = message };
        if (string.IsNullOrWhiteSpace(confirm_token))
        {
            return Answer(new
            {
                confirmation_required = true,
                nothing_sent = true,
                chat,
                text = message,
                confirm_token = confirmTokens.Issue(account.ConfirmKey, SendTool, arguments),
                expires_in_seconds = (int)ConfirmTokens.Lifetime.TotalSeconds,
                next_step = $"Show the person the chat and the text, and ask whether to send it. Only if they agree, call {SendTool} again " +
                            "with the same chatId and text plus this confirm_token.",
            });
        }
        confirmTokens.Redeem(confirm_token, account.ConfirmKey, SendTool, arguments);
        var started = false;
        WhatsAppMessage sent;
        try
        {
            sent = await account.RunAsync(w =>
            {
                started = true;
                return w.SendTextAsync(chat.ChatId, message, ct);
            }, ct).ConfigureAwait(false);
        }
        catch (McpException ex) when (!started)
        {
            throw new McpException(ex.Message + $" Nothing was sent. The confirm_token is used up: call {SendTool} again without one.");
        }
        return Answer(new { sent = true, message = sent });
    }

    private static CallToolResult Answer<T>(T answer) => new() { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(answer, s_json) }] };
}
