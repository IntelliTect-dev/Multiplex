using System.Text.Json.Serialization;

namespace Multiplex.Sites.WhatsApp;

/// <summary>What WhatsApp Web's page shows right now.</summary>
/// <param name="SignedIn">The person's chats are shown.</param>
/// <param name="Phone">The signed-in account's number, such as <c>+15555550100</c>.</param>
/// <param name="SignedOut">The page shows its QR code: no account is linked.</param>
/// <param name="Ready">Signed in, connected, and caught up with what arrived while the browser was closed.</param>
public sealed record WhatsAppState(bool SignedIn, string? Phone, bool SignedOut, bool Ready);

/// <summary>One chat: a person or a group.</summary>
public sealed record WhatsAppChat(
    string ChatId,
    string? Name,
    bool IsGroup,
    string? Phone,
    int UnreadCount,
    bool MarkedUnread,
    [property: JsonConverter(typeof(UnixSecondsConverter))] DateTimeOffset? LastActivity,
    bool Archived,
    bool Muted,
    bool CanSend);

/// <summary>One message. A voice message, photo, video or file has <see cref="MimeType"/>; <see cref="Text"/> is then its caption.</summary>
/// <param name="Status">For the person's own messages: pending, sent, delivered, read or failed.</param>
public sealed record WhatsAppMessage(
    string MessageId,
    string ChatId,
    string? ChatName,
    [property: JsonConverter(typeof(UnixSecondsConverter))] DateTimeOffset? Time,
    bool FromMe,
    string? SenderName,
    string? SenderPhone,
    string Kind,
    string? Text,
    string? FileName,
    string? MimeType,
    long? SizeBytes,
    int? DurationSeconds,
    bool ViewOnce,
    string? QuotedMessageId,
    string? Status);

/// <summary>A page of chats, and how many match in all.</summary>
public sealed record WhatsAppChatPage(IReadOnlyList<WhatsAppChat> Chats, int Total);

/// <summary>A run of a chat's messages, oldest first.</summary>
public sealed record WhatsAppConversation(WhatsAppChat Chat, IReadOnlyList<WhatsAppMessage> Messages, bool HasEarlier);

/// <summary>One page of search results, newest first as WhatsApp orders them.</summary>
public sealed record WhatsAppSearchPage(IReadOnlyList<WhatsAppMessage> Messages, bool HasMore);

/// <summary>A message's photo, video, voice message or file.</summary>
public sealed record WhatsAppMedia(WhatsAppMessage Message, byte[] Data)
{
    /// <summary>The type without parameters, such as <c>audio/ogg</c> for a voice message.</summary>
    public string MimeType => Message.MimeType?.Split(';')[0].Trim() is { Length: > 0 } type ? type : "application/octet-stream";
}
