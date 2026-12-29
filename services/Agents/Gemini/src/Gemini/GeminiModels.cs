namespace Multiplex.Agents.Gemini;

/// <summary>Why a Gemini call failed, so the caller can say what to do next.</summary>
public enum GeminiFailure
{
    /// <summary>Google does not show the stored session as signed in: renew it, or the person signs in again.</summary>
    SignedOut,

    /// <summary>Google asked for a check that only a person in a browser can clear, or said there were too many requests.</summary>
    Blocked,

    /// <summary>Gemini refused the call itself, as it does for an account that may not have custom apps (a work or school one).</summary>
    Refused,

    /// <summary>The answer was not the shape the recording showed: Google changed its site.</summary>
    Changed,

    /// <summary>Any other failure: a server error, a timeout, a network error.</summary>
    Failed,
}

/// <summary>A Gemini call failed. The message holds no cookie, code or token.</summary>
public sealed class GeminiException(GeminiFailure failure, string message, Exception? inner = null) : Exception(message, inner)
{
    public GeminiFailure Failure { get; } = failure;
}

/// <summary>One custom app on the person's Gemini account.</summary>
/// <param name="Id">What <see cref="GeminiAgentClient.DeleteAppAsync"/> takes.</param>
/// <param name="Url">The MCP server's address.</param>
/// <param name="Name">The name the person sees, for example "Amazon (Multiplex)".</param>
/// <param name="ServiceId">Google's id of the account link the app uses.</param>
public sealed record GeminiApp(string Id, string Url, string Name, string? ServiceId);

/// <summary>
/// An account link that waits for the person: they agree to <see cref="Notice"/>, then sign in at <see cref="AuthorizeUrl"/>.
/// Google ends it after about 8 minutes. It holds Google's link tokens: keep it encrypted.
/// </summary>
/// <param name="Seconds">With <paramref name="Nanos"/>, the time Gemini started the link, sent back on every step.</param>
public sealed record GeminiLink(string McpUrl, string ServiceId, IReadOnlyList<string> Scopes, long Seconds, long Nanos, string AuthorizeUrl, GeminiNotice Notice)
{
    public override string ToString() => $"GeminiLink {{ McpUrl = {McpUrl} }}";
}

/// <summary>
/// Google's own notice about the link, read from its page: the text the person agrees to, and what Google's page sends when
/// they do.
/// </summary>
public sealed record GeminiNotice(IReadOnlyList<GeminiNoticeBlock> Blocks, string SessionKey, string LinkToken, string AppName,
    string ConsentToken, IReadOnlyList<string> ShownTexts, IReadOnlyList<string> Permissions, string At, string? FSid, string? Bl)
{
    public override string ToString() => $"GeminiNotice {{ AppName = {AppName} }}";
}

public enum GeminiNoticeBlockKind
{
    Title,
    Heading,

    /// <summary>A permission; its <see cref="GeminiNoticeBlock.Details"/> are folded on Google's page.</summary>
    Permission,
    Paragraph,
}

/// <summary>One piece of the notice's text.</summary>
public sealed record GeminiNoticeBlock(GeminiNoticeBlockKind Kind, IReadOnlyList<GeminiNoticeRun> Text, IReadOnlyList<string> Details);

/// <summary>Text, or a link when <paramref name="Href"/> is set (always https).</summary>
public sealed record GeminiNoticeRun(string Text, string? Href);
