using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Docs = Multiplex.Web.Services.LinkedIn.LinkedInDocs;
using static Multiplex.Web.Services.LinkedIn.LinkedInInvitationTools;

namespace Multiplex.Web.Services.LinkedIn;

/// <summary>
/// LinkedIn messaging tools at <c>/linkedin/mcp</c>, for the request's signed-in account. A reply
/// takes the confirm step and goes to one existing conversation per call.
/// </summary>
[McpServerToolType]
[McpEndpoint("linkedin")]
public sealed class LinkedInMessagingTools(LinkedInToolContext linkedIn)
{
    /// <summary>The longest message these tools send.</summary>
    public const int MaxMessageLength = 8000;

    [McpServerTool(Name = "linkedin_list_conversations", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.ListConversations)]
    public Task<string> ListConversations(CancellationToken ct = default)
        => linkedIn.RunAsync("linkedin_list_conversations", async api =>
        {
            var page = await api.ListConversationsAsync(ct).ConfigureAwait(false);
            return LinkedInToolContext.ToJson(new
            {
                conversations = page.Conversations.Select(c => new
                {
                    conversation_id = c.ConversationId,
                    participants = c.Participants.Select(Describe),
                    last_message = c.LastMessage,
                    last_activity_at = c.LastActivityAt,
                    unread = c.Unread,
                }),
            });
        }, ct);

    [McpServerTool(Name = "linkedin_read_conversation", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(Docs.ReadConversation)]
    public Task<string> ReadConversation(
        [Description(Docs.ConversationId)] string conversationId,
        [Description(Docs.OlderCursor)] string? olderCursor = null,
        CancellationToken ct = default)
        => linkedIn.RunAsync("linkedin_read_conversation", async api =>
        {
            var conversation = await FindConversationAsync(api, conversationId, ct).ConfigureAwait(false);
            var page = await api.ReadConversationAsync(conversationId, string.IsNullOrWhiteSpace(olderCursor) ? null : olderCursor, ct)
                .ConfigureAwait(false);
            return LinkedInToolContext.ToJson(new
            {
                conversation_id = conversation.ConversationId,
                participants = conversation.Participants.Select(Describe),
                messages = page.Messages.Select(m => new
                {
                    from = m.From is null ? "you" : m.From.Name,
                    from_profile_id = m.From?.ProfileId,
                    text = m.Text,
                    sent_at = m.SentAt,
                }),
                older_cursor = page.OlderCursor,
            });
        }, ct);

    [McpServerTool(Name = "linkedin_reply", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description(Docs.Reply)]
    public Task<string> Reply(
        [Description(Docs.ConversationId)] string conversationId,
        [Description(Docs.ReplyText)] string text,
        [Description(Docs.ConfirmToken)] string? confirm_token = null,
        CancellationToken ct = default)
    {
        CheckText(text);
        return linkedIn.RunConfirmedAsync("linkedin_reply", confirm_token,
            new Dictionary<string, string?> { ["conversationId"] = conversationId, ["text"] = text },
            async api =>
            {
                var conversation = await FindConversationAsync(api, conversationId, ct).ConfigureAwait(false);
                var to = conversation.Participants.Count switch
                {
                    0 => "this conversation",
                    1 => Name(conversation.Participants[0]),
                    _ => "everyone in this group conversation: " + string.Join("; ", conversation.Participants.Select(Name)),
                };
                return Prepared.Change(conversation, $"Will send this LinkedIn message to {to}:\n\n{text}",
                    new Dictionary<string, string?>
                    {
                        ["recipients"] = string.Join(",", conversation.Participants.Select(p => p.ProfileId).Order(StringComparer.Ordinal)),
                    });
            },
            async (api, conversation) =>
            {
                await api.ReplyAsync(conversationId, text, ct).ConfigureAwait(false);
                return LinkedInToolContext.ToJson(new
                {
                    sent = true,
                    conversation_id = conversation.ConversationId,
                    to = conversation.Participants.Select(Describe),
                });
            }, ct);
    }

    private static void CheckText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new McpException("text is empty. Nothing was sent.");
        if (text.Length > MaxMessageLength)
            throw new McpException($"text is {text.Length} characters; these tools send at most {MaxMessageLength}. Nothing was sent.");
    }

    private static async Task<LinkedInConversation> FindConversationAsync(ILinkedInApi api, string conversationId, CancellationToken ct)
        => await api.FindConversationAsync(conversationId, ct).ConfigureAwait(false)
           ?? throw new McpException(
               "That conversation_id is not among this account's 20 most recent conversations. Call " +
               "linkedin_list_conversations again. Nothing was changed.");
}
