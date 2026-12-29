namespace Multiplex.Hosting;

/// <summary>What the hand-over page shows for one open robot check.</summary>
public sealed record HandOverView(string Id, DateTimeOffset ExpiresAt, bool NeedsTyping, int WrongAnswers);

public sealed record HandOverPicture(byte[] Data, string MimeType);

public enum HandOverOutcome
{
    /// <summary>The site accepted the answer; its requests are open again.</summary>
    Passed,
    /// <summary>The site asked again; the person may try once more.</summary>
    WrongAnswer,
    /// <summary>The check is over without a pass (too many wrong answers, or the site refused); the service is paused.</summary>
    Closed,
    /// <summary>The answer could not be sent just now; the check is still open.</summary>
    NotSent,
    /// <summary>No such check: the link expired or was already used.</summary>
    Gone,
}

public sealed record HandOverResult(HandOverOutcome Outcome, string Message);

/// <summary>
/// A service whose website sometimes asks for a person: it holds at most one open robot check,
/// and a signed-in person answers it on the <c>/check/{slug}/{id}</c> page. Nothing in Multiplex
/// answers for them; the service only passes on what the person presses or types.
/// </summary>
public interface ISiteHandOver
{
    /// <summary>The service's address part, e.g. <c>amazon</c>.</summary>
    string Slug { get; }

    /// <summary>The website's name as the person knows it, e.g. <c>Amazon</c>.</summary>
    string Site { get; }

    /// <summary>The open check with this id, or null when there is none (expired, answered, or never was).</summary>
    HandOverView? Find(string id);

    /// <summary>The picture the person reads the characters from, fetched by the service; null when the check has none.</summary>
    Task<HandOverPicture?> PictureAsync(string id, CancellationToken ct);

    /// <summary>Sends the person's answer to the website, in the service's own session, and says what came of it.</summary>
    Task<HandOverResult> AnswerAsync(string id, string? typed, CancellationToken ct);
}
