using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Multiplex.Server.Mcp;
using Multiplex.Sites.Pushover;
using Docs = Multiplex.Sites.Pushover.PushoverDocs;

namespace Multiplex.Web.Services.Pushover;

/// <summary>
/// Pushover at <c>/pushover/mcp</c>: sets up the signed-in person's own Pushover account. No tool returns a secret
/// that would land in a chat: a new application's token stays on its pushover.net page, and the tools return that
/// page's address. A new device's one-time sign-in link is returned, because the person must open it on that device.
/// </summary>
[McpServerToolType]
[McpEndpoint(PushoverServiceRegistration.Slug)]
public static class PushoverTools
{
    /// <summary>Where the person reads an application's token: never a page address of its own, which starts with the token.</summary>
    private const string Dashboard = "https://pushover.net/";

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    [McpServerTool(Name = "pushover_get_account", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.GetAccount)]
    public static Task<string> GetAccount(PushoverClient client, IHttpContextAccessor http, IServiceProvider services, CancellationToken ct = default) =>
        RunAsync(http, services, async session =>
        {
            var account = await client.GetAccountAsync(session, ct).ConfigureAwait(false);
            return new
            {
                email = account.Email,
                devices = account.Devices,
                // Names only: an application's page address starts with its token.
                applications = account.Applications.Select(a => a.Name),
                tokens_shown_at = Dashboard,
            };
        }, ct);

    [McpServerTool(Name = "pushover_register_device", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description(Docs.RegisterDevice)]
    public static Task<string> RegisterDevice(PushoverClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.DeviceName)] string name,
        CancellationToken ct = default) =>
        RunAsync(http, services, async session =>
        {
            var device = await client.RegisterDesktopDeviceAsync(session, name, ct).ConfigureAwait(false);
            return new { device.Name, one_time_sign_in_link = device.DesktopLoginUrl.AbsoluteUri };
        }, ct);

    [McpServerTool(Name = "pushover_create_application", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description(Docs.CreateApplication)]
    public static Task<string> CreateApplication(PushoverClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.ApplicationName)] string name,
        [Description(Docs.AcceptTerms)] bool accept_terms,
        [Description(Docs.ApplicationDescription)] string? description = null,
        [Description(Docs.ApplicationUrl)] string? url = null,
        CancellationToken ct = default) =>
        RunAsync(http, services, async session =>
        {
            var app = await client.CreateApplicationAsync(session, name, description, url, accept_terms, ct).ConfigureAwait(false);
            return new { app.Name, created = true, token_shown_at = Dashboard, note = "Open the application on the dashboard to read its token; it is not returned here." };
        }, ct);

    private static async Task<string> RunAsync(IHttpContextAccessor http, IServiceProvider services,
        Func<PushoverSession, Task<object>> action, CancellationToken ct)
    {
        if (SiteClaims.AccountOf(http.HttpContext?.User) is not { } account || account.Site != PushoverServiceRegistration.Slug)
            throw new McpException("This request is not signed in to a Pushover account. Reconnect the Pushover connector.");
        var store = services.GetService<ISiteSessionStore>()
                    ?? throw new McpException("Pushover sign-in is not set up on this server.");
        var session = PushoverSession.FromJson(await store.GetAsync(account.Owner, account.Site, account.AccountId, ct).ConfigureAwait(false))
                      ?? throw new McpException("There is no saved Pushover session. Reconnect the Pushover connector.");
        try
        {
            return JsonSerializer.Serialize(await action(session).ConfigureAwait(false), Json);
        }
        catch (PushoverException e) when (e.Kind == PushoverFailureKind.SignedOut)
        {
            // Let the host confirm it and revoke the connection, so the next call asks to reconnect at once.
            if (services.GetService<ISiteSessionRefresher>() is { } refresher)
            {
                try { await refresher.RefreshAsync(account.Owner, account.Site, account.AccountId, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { }
            }
            throw new McpException("The Pushover session has ended. Reconnect the Pushover connector and sign in again.");
        }
        catch (PushoverException e)
        {
            throw new McpException(e.Message);
        }
        catch (SiteBusyException e)
        {
            throw new McpException(e.Message);
        }
    }
}
