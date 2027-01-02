using Multiplex.Sites.WhatsApp;

namespace Multiplex.Web.Services.WhatsApp;

/// <summary>A browser on the person's own WhatsApp Web page, which the host gives: WhatsApp has no other way in (#594).</summary>
public interface IWhatsAppPages
{
    /// <summary>
    /// Runs <paramref name="call"/> on the account's page, signed in and caught up. One call at a time for each account.
    /// </summary>
    /// <exception cref="WhatsAppSignedOutException">The browser is linked to no account, or to another one; <paramref name="call"/> did not run.</exception>
    Task<T> UseAsync<T>(string owner, string accountId, Func<WhatsAppClient, Task<T>> call, CancellationToken ct);
}

/// <summary>For a host without site browsers.</summary>
internal sealed class NoWhatsAppPages : IWhatsAppPages
{
    public Task<T> UseAsync<T>(string owner, string accountId, Func<WhatsAppClient, Task<T>> call, CancellationToken ct) =>
        throw new SiteUnavailableException("This server runs no browser, so it cannot open WhatsApp.");
}
