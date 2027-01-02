using Microsoft.AspNetCore.Http;
using ModelContextProtocol;
using Multiplex.Sites.WhatsApp;

namespace Multiplex.Web.Services.WhatsApp;

/// <summary>
/// The WhatsApp account one request acts for (scoped): that person's own page in the server's browser, and failures as
/// short tool errors.
/// </summary>
public sealed class WhatsAppAccount(IHttpContextAccessor httpContext, IServiceProvider services, IWhatsAppPages pages, ILogger<WhatsAppAccount> log)
{
    private const string Slug = WhatsAppServiceRegistration.Slug;

    public const string ReconnectMessage =
        "This server is no longer linked to your WhatsApp. Reconnect the WhatsApp connector (in Claude or ChatGPT, open the " +
        "connector and choose Connect) and scan the QR code with your phone, then retry.";

    public const string RetryShortlyMessage =
        "WhatsApp could not be opened just now; try again shortly. If this keeps happening, reconnect the WhatsApp connector.";

    /// <summary>What a confirm token is bound to: this person's use of this WhatsApp account.</summary>
    public string ConfirmKey => $"{Current.Owner}/{Current.AccountId}";

    private (string Owner, string AccountId) Current => SiteClaims.AccountOf(httpContext.HttpContext?.User) is { } a && a.Site == Slug
        ? (a.Owner, a.AccountId)
        // The access gate authenticates every request to this address before it gets here.
        : throw new McpException("This request is not signed in to a WhatsApp account. Reconnect the WhatsApp connector.");

    /// <summary>Runs <paramref name="call"/> on the account's page. It runs at most once: a page found signed out never ran it.</summary>
    public async Task<T> RunAsync<T>(Func<WhatsAppClient, Task<T>> call, CancellationToken ct)
    {
        var (owner, accountId) = Current;
        try
        {
            return await pages.UseAsync(owner, accountId, call, ct).ConfigureAwait(false);
        }
        catch (WhatsAppSignedOutException)
        {
            throw new McpException(await IsStillSignedInAsync(owner, accountId, ct).ConfigureAwait(false) ? RetryShortlyMessage : ReconnectMessage);
        }
        catch (SiteException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    /// <summary>Has the host look once more; it ends the account's grants when WhatsApp shows its QR code again.</summary>
    private async Task<bool> IsStillSignedInAsync(string owner, string accountId, CancellationToken ct)
    {
        if (services.GetService<ISiteSessionRefresher>() is not { } refresher) return false;
        try
        {
            return await refresher.RefreshAsync(owner, Slug, accountId, ct).ConfigureAwait(false) is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The type only: a message could carry page content.
            log.LogWarning("Checking a WhatsApp sign-in failed ({Error}).", ex.GetType().Name);
            return true;
        }
    }
}
