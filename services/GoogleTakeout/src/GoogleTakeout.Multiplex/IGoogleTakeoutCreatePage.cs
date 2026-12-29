using Multiplex.Sites.GoogleTakeout;

namespace Multiplex.Web.Services.GoogleTakeout;

/// <summary>
/// Starts an export in Takeout's own page, in the server's browser (use approved by the owner for this service on
/// 2026-12-27: exports the person asks for). Google starts one only when its page has passed a bot check, so Google's page
/// makes and sends the request; nothing here builds, copies or replays it.
/// </summary>
public interface IGoogleTakeoutCreatePage
{
    /// <summary>Whether this server can start an export at all: it runs site browsers, with a window.</summary>
    bool Available { get; }

    /// <summary>
    /// Starts exactly <paramref name="request"/> on the person's saved profile for <paramref name="accountId"/> and returns the
    /// export Google started. It presses Create once.
    /// </summary>
    /// <exception cref="GoogleTakeoutNotStartedException">Nothing was started.</exception>
    /// <exception cref="GoogleTakeoutStartUncheckedException">The request left, and what Google did with it is not known.</exception>
    Task<TakeoutExport> CreateAsync(string owner, string accountId, TakeoutExportRequest request, CancellationToken ct);
}

/// <summary>Takeout's page did not get as far as sending the request.</summary>
public sealed class GoogleTakeoutNotStartedException(string why) : SiteException(why + " No export was started.");

/// <summary>The request to start an export left the page, and no usable answer came. It must not be sent again unread.</summary>
public sealed class GoogleTakeoutStartUncheckedException() : SiteException(
    "Google Takeout was asked to start the export, but it gave no usable answer, so the export may or may not have started. " +
    "List the exports before you start it again.");

/// <summary>Stands in on a host that runs no site browsers.</summary>
internal sealed class NoGoogleTakeoutCreatePage : IGoogleTakeoutCreatePage
{
    public bool Available => false;

    public Task<TakeoutExport> CreateAsync(string owner, string accountId, TakeoutExportRequest request, CancellationToken ct) =>
        throw new GoogleTakeoutNotStartedException("This server runs no browser, which Google Takeout needs to start an export.");
}
