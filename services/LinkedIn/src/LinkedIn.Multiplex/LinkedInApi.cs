namespace Multiplex.Web.Services.LinkedIn;

/// <summary>A LinkedIn member as the tools show them.</summary>
/// <param name="ProfileId">The member's public profile id: the part of their profile URL after <c>/in/</c>.</param>
/// <param name="Name">Their name as LinkedIn shows it.</param>
/// <param name="Headline">Their headline, when LinkedIn sends one.</param>
public sealed record LinkedInPerson(string ProfileId, string Name, string? Headline)
{
    /// <summary>The member's profile page, so a person can check who a tool means.</summary>
    public string ProfileUrl => $"https://www.linkedin.com/in/{Uri.EscapeDataString(ProfileId)}/";
}

public enum InvitationDirection
{
    Received,
    Sent,
}

/// <param name="InvitationId">Opaque id the accept and ignore tools take.</param>
/// <param name="Person">Who sent it (received) or who it was sent to (sent).</param>
/// <param name="Note">The note that came with it, if any.</param>
/// <param name="Warning">LinkedIn's own warning about accepting it (e.g. "Take care when connecting"), if LinkedIn shows one.</param>
public sealed record LinkedInInvitation(string InvitationId, LinkedInPerson Person, string? Note, DateTimeOffset? SentAt, string? Warning = null);

/// <param name="Invitations">The invitations LinkedIn's page shows first (its most recent ones).</param>
public sealed record LinkedInInvitationPage(IReadOnlyList<LinkedInInvitation> Invitations);

/// <param name="ConversationId">Opaque id the read and reply tools take.</param>
/// <param name="Participants">Everyone in it except the signed-in person.</param>
public sealed record LinkedInConversation(
    string ConversationId,
    IReadOnlyList<LinkedInPerson> Participants,
    string? LastMessage,
    DateTimeOffset? LastActivityAt,
    bool Unread);

/// <param name="Conversations">The most recent conversations (LinkedIn sends 20), newest first.</param>
public sealed record LinkedInConversationPage(IReadOnlyList<LinkedInConversation> Conversations);

/// <param name="From">The sender; null when it is the signed-in person.</param>
public sealed record LinkedInMessage(string MessageId, LinkedInPerson? From, string Text, DateTimeOffset SentAt);

/// <param name="Messages">Oldest first.</param>
/// <param name="OlderCursor">Pass back to get the messages before these, or null when there are none.</param>
public sealed record LinkedInMessagePage(IReadOnlyList<LinkedInMessage> Messages, string? OlderCursor);

/// <summary>
/// The LinkedIn operations the invitation and messaging tools use, for one signed-in account.
/// Every change acts on exactly one invitation or one conversation.
/// </summary>
public interface ILinkedInApi
{
    /// <summary>The waiting invitations LinkedIn's page shows first; older ones are not reachable (its paging was not built).</summary>
    Task<LinkedInInvitationPage> ListInvitationsAsync(InvitationDirection direction, CancellationToken ct);

    /// <summary>A received invitation that is still waiting and among those listed, or null.</summary>
    Task<LinkedInInvitation?> FindReceivedInvitationAsync(string invitationId, CancellationToken ct);

    Task AcceptInvitationAsync(string invitationId, CancellationToken ct);

    Task IgnoreInvitationAsync(string invitationId, CancellationToken ct);

    /// <summary>The most recent conversations; older ones are not reachable (their paging was never recorded).</summary>
    Task<LinkedInConversationPage> ListConversationsAsync(CancellationToken ct);

    /// <summary>One of the most recent conversations by id, or null when it is not among them.</summary>
    Task<LinkedInConversation?> FindConversationAsync(string conversationId, CancellationToken ct);

    Task<LinkedInMessagePage> ReadConversationAsync(string conversationId, string? olderCursor, CancellationToken ct);

    Task ReplyAsync(string conversationId, string text, CancellationToken ct);
}

/// <summary>Creates the <see cref="ILinkedInApi"/> of one person's account for one request.</summary>
public interface ILinkedInApiFactory
{
    Task<ILinkedInApi> CreateAsync(string owner, string accountId, IServiceProvider requestServices, CancellationToken ct);
}

/// <summary>LinkedIn refused or failed a request; <see cref="Exception.Message"/> is short and safe to show.</summary>
public class LinkedInApiException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// A LinkedIn page this server could not read. <see cref="Outline"/> says why, for the server's log: it holds the
/// page's structure only, never what people wrote, who they are, or a token.
/// </summary>
public sealed class LinkedInPageChangedException(string message, string outline) : LinkedInApiException(message)
{
    public string Outline { get; } = outline;
}

/// <summary>The account is signed out of LinkedIn; the connector must reconnect.</summary>
public sealed class LinkedInSessionEndedException()
    : LinkedInApiException("The LinkedIn session ended (signed out).");

/// <summary>
/// LinkedIn stopped the request with a security check or a block. The service never tries to get
/// past one: the person deals with it on LinkedIn.
/// </summary>
public sealed class LinkedInChallengeException(string message) : LinkedInApiException(message);
