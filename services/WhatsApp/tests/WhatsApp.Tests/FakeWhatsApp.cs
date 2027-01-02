using System.Collections.Concurrent;
using System.Text.Json;
using Multiplex.Sites.WhatsApp;

namespace Multiplex.Sites.WhatsApp.Tests;

/// <summary>A stand-in for WhatsApp Web's page that answers as <c>WhatsAppPage.js</c> does. Every name, number and message is invented.</summary>
public sealed class FakeWhatsApp : IWhatsAppPage
{
    public const string Phone = "+15555550100";
    public const string Sam = "15555550111@c.us";
    public const string Club = "120363000000000001@g.us";
    public const string ClubAdmins = "120363000000000002@g.us";
    public const string Old = "15555550122@c.us";
    public const string Photo = "false_120363000000000001@g.us_PHOTO";
    public const string Voice = "false_15555550111@c.us_VOICE";
    public const string File = "false_15555550111@c.us_FILE";

    public static readonly byte[] MediaBytes = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web);

    /// <summary>Every question but "state", in order.</summary>
    public ConcurrentQueue<(string Operation, JsonElement Arguments)> Asked { get; } = new();

    /// <summary>Texts that left, in order.</summary>
    public ConcurrentQueue<(string ChatId, string Text)> Sent { get; } = new();

    public object State { get; set; } = new { signedIn = true, phone = Phone, signedOut = false, ready = true };

    /// <summary>Answers an operation itself when it returns something; it may throw, as a broken browser does.</summary>
    public Func<string, JsonElement, object?> Instead { get; set; } = (_, _) => null;

    public List<Dictionary<string, object?>> Chats { get; } =
    [
        Chat(Sam, "Sam Example", 1_798_800_000, unread: 2, phone: "+15555550111"),
        Chat(Club, "Hiking club", 1_798_700_000),
        Chat(ClubAdmins, "Hiking club admins", 1_798_600_000, canSend: false),
        Chat(Old, "Old friend", 1_700_000_000, archived: true, phone: "+15555550122"),
    ];

    public List<Dictionary<string, object?>> Messages { get; } =
    [
        Message("false_15555550111@c.us_1", Sam, 1_798_799_000, "Are you free for dinner?"),
        Message("true_15555550111@c.us_2", Sam, 1_798_799_100, "Yes, dinner at 7.", fromMe: true),
        Message(Voice, Sam, 1_798_799_200, null, "voice", "audio/ogg; codecs=opus"),
        Message(File, Sam, 1_798_800_000, null, "file", "application/pdf", "menu: dinner.pdf"),
        Message("false_120363000000000001@g.us_1", Club, 1_798_690_000, "Dinner after the hike?"),
        Message(Photo, Club, 1_798_700_000, "The lake", "photo", "image/jpeg"),
    ];

    public static Dictionary<string, object?> Chat(string id, string name, long last, int unread = 0, bool archived = false, bool canSend = true, string? phone = null) => new()
    {
        ["chatId"] = id,
        ["name"] = name,
        ["isGroup"] = id.EndsWith("@g.us", StringComparison.Ordinal),
        ["phone"] = phone,
        ["unreadCount"] = unread,
        ["markedUnread"] = false,
        ["lastActivity"] = last,
        ["archived"] = archived,
        ["muted"] = false,
        ["canSend"] = canSend,
    };

    public static Dictionary<string, object?> Message(string id, string chat, long time, string? text, string kind = "text", string? mime = null,
        string? fileName = null, bool fromMe = false) => new()
        {
            ["messageId"] = id,
            ["chatId"] = chat,
            ["chatName"] = null,
            ["time"] = time,
            ["fromMe"] = fromMe,
            ["senderName"] = fromMe ? null : "Sam Example",
            ["senderPhone"] = null,
            ["kind"] = kind,
            ["text"] = text,
            ["fileName"] = fileName,
            ["mimeType"] = mime,
            ["sizeBytes"] = mime is null ? null : MediaBytes.Length,
            ["durationSeconds"] = null,
            ["viewOnce"] = false,
            ["quotedMessageId"] = null,
            ["status"] = fromMe ? "sent" : null,
        };

    /// <summary>A page that no longer answers what it shows.</summary>
    public bool Hangs { get; set; }

    public static object Refusal(string error, string message = "No.") => new { error, message };

    public Task<JsonElement> AskAsync(string operation, object arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var a = JsonSerializer.SerializeToElement(arguments, s_json);
        if (operation != "state") Asked.Enqueue((operation, a));
        if (Hangs && operation == "state") return new TaskCompletionSource<JsonElement>().Task;
        var instead = Instead(operation, a);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(JsonSerializer.SerializeToElement(instead ?? Answer(operation, a), s_json));
    }

    private object Answer(string operation, JsonElement a)
    {
        string? Text(string name) => a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        int Number(string name) => a.GetProperty(name).GetInt32();
        var chatId = Text("chatId");
        var chat = Chats.Find(c => (string)c["chatId"]! == chatId);
        bool InChat(Dictionary<string, object?> m) => chat is null || (string)m["chatId"]! == chatId;
        if (chatId is not null && chat is null) return Refusal("not_found", "No chat has that id.");
        switch (operation)
        {
            case "state":
                return new { ok = State };
            case "chats":
                var chats = Chats.Where(c => (bool)c["archived"]! == a.GetProperty("archived").GetBoolean()
                                             && (!a.GetProperty("unreadOnly").GetBoolean() || (int)c["unreadCount"]! > 0)
                                             && ((string)c["name"]!).Contains(Text("query")?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)).ToList();
                return new { ok = new { chats = chats.Skip(Number("offset")).Take(Number("limit")), total = chats.Count } };
            case "chat":
                return new { ok = chat };
            case "messages":
                var all = Messages.Where(InChat).ToList();
                if (Text("beforeMessageId") is { } before) all = [.. all.TakeWhile(m => (string)m["messageId"]! != before)];
                return new { ok = new { chat, messages = all.TakeLast(Number("limit")), hasEarlier = all.Count > Number("limit") } };
            case "search":
                var found = Messages.Where(m => InChat(m) && m["text"] is string t && t.Contains(Text("query")!, StringComparison.OrdinalIgnoreCase)).Reverse().ToList();
                var skip = (Number("page") - 1) * Number("limit");
                return new { ok = new { messages = found.Skip(skip).Take(Number("limit")), hasMore = found.Count > skip + Number("limit") } };
            case "media":
                if (Messages.Find(m => (string)m["messageId"]! == Text("messageId")) is not { } message) return Refusal("not_found", "No message has that id.");
                return message["mimeType"] is null
                    ? Refusal("input", "That message has no photo, video, voice message or file.")
                    : new { ok = new { message, base64 = MediaBytes } };
            case "send":
                Sent.Enqueue((chatId!, Text("message")!));
                return new { ok = Message("true_sent", chatId!, 1_798_900_000, Text("message"), fromMe: true) };
            default:
                throw new InvalidOperationException(operation);
        }
    }
}
