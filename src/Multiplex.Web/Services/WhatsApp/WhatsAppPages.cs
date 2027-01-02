using System.Collections.Concurrent;
using Multiplex.Server.SignIn;
using Multiplex.Sites.WhatsApp;
using PuppeteerSharp;

namespace Multiplex.Web.Services.WhatsApp;

/// <summary>
/// WhatsApp Web in the server's Chrome, on the person's saved profile (#594). While a page is open it holds the account's
/// lock: the sign-in machinery uses the same profile, and Chrome allows one process on it. It gives both back when asked.
/// </summary>
public sealed class WhatsAppPages(SiteBrowserManager browsers, TimeProvider time, ILogger<WhatsAppPages> log) : IWhatsAppPages, IAsyncDisposable, IDisposable
{
    private const string Slug = WhatsAppServiceRegistration.Slug;

    private readonly ConcurrentDictionary<(string Owner, string AccountId), WhatsAppPageKeeper> _accounts = new();

    /// <summary>Accounts whose page closes after its call; one close each, so that a late one never hits the next page.</summary>
    private readonly ConcurrentDictionary<(string Owner, string AccountId), bool> _givingBack = new();

    public Task<T> UseAsync<T>(string owner, string accountId, Func<WhatsAppClient, Task<T>> call, CancellationToken ct) =>
        _accounts.GetOrAdd((owner, accountId), key => new WhatsAppPageKeeper(c => OpenAsync(key.Owner, key.AccountId, c), s => WhatsAppSignInDefinition.IsAccount(s, key.AccountId), time))
            .UseAsync(call, ct);

    private async Task<OpenWhatsAppPage> OpenAsync(string owner, string accountId, CancellationToken ct)
    {
        var held = await browsers.LockAccountAsync(owner, Slug, accountId, ct, wanted: () => _ = GiveBackAsync(owner, accountId)).ConfigureAwait(false);
        IBrowser? browser = null;
        try
        {
            var profile = browsers.Paths.AccountProfile(owner, Slug, accountId);
            if (!Directory.Exists(profile))
                throw new SiteUnavailableException("This server keeps no WhatsApp sign-in for this account. Reconnect the WhatsApp connector.");
            try
            {
                browser = await browsers.LaunchWithoutSignInAsync(Slug, profile, WhatsAppPage.Viewport, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("WhatsApp: the browser could not be started ({Error}).", ex.GetType().Name);
                throw new SiteUnavailableException("The server's browser could not be started. Try again in a minute.");
            }
            var (client, state) = await WhatsAppBrowser.OpenAsync(browser, time, ct).ConfigureAwait(false);
            return WhatsAppSignInDefinition.IsAccount(state, accountId)
                ? new OpenWhatsAppPage(client, CloseAsync)
                : throw new WhatsAppSignedOutException("The browser is linked to another WhatsApp account.");
        }
        catch
        {
            await CloseAsync().ConfigureAwait(false);
            throw;
        }

        // Waits for Chrome to exit, which also saves the profile.
        async Task CloseAsync()
        {
            try
            {
                await browsers.CloseAsync(browser).ConfigureAwait(false);
            }
            finally
            {
                held.Dispose();
            }
        }
    }

    /// <summary>Closes the account's page after the call that runs now, so that a sign-in or sign-out can use the profile.</summary>
    private async Task GiveBackAsync(string owner, string accountId)
    {
        if (!_givingBack.TryAdd((owner, accountId), true)) return;
        try
        {
            if (_accounts.TryGetValue((owner, accountId), out var keeper)) await keeper.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning("WhatsApp: closing the page for a sign-in failed ({Error}).", ex.GetType().Name);
        }
        finally
        {
            _givingBack.TryRemove((owner, accountId), out _);
        }
    }

    public async ValueTask DisposeAsync() =>
        await Task.WhenAll(_accounts.Values.Select(a => a.DisposeAsync().AsTask())).ConfigureAwait(false);

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}

public static class WhatsAppPagesRegistration
{
    /// <summary>Gives WhatsApp the host's browser; call it before the providers register, whose stand-in it replaces.</summary>
    public static IServiceCollection AddWhatsAppPages(this IServiceCollection services) =>
        services.AddSingleton<IWhatsAppPages, WhatsAppPages>();
}
