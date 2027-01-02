using System.Security.Claims;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Multiplex.Server.Auth;
using Multiplex.Server.Auth.Store;
using Multiplex.Server.SignIn;

namespace Multiplex.Server.Mcp;

/// <summary>Where the combined connection is served (<see cref="MultiplexServerBuilder.AddCombinedConnection"/>).</summary>
public sealed record CombinedConnectionOptions(string Slug, string DisplayName);

/// <summary>One served service as a person's combined connection sees it.</summary>
/// <param name="On">Whether its tools are in the person's combined connection.</param>
/// <param name="SwitchedOff">Whether the person turned it off themselves, rather than it being off for want of a sign-in.</param>
/// <param name="TakesAccount">Whether it signs in to a site, so the person may have accounts for it.</param>
/// <param name="Accounts">The person's accounts on its site.</param>
/// <param name="Account">The account its tools run as; null when it has none, or the person must choose.</param>
/// <param name="MissingSites">The sites it uses (<see cref="MultiplexService.UsesSites"/>) that the person has no account on.</param>
public sealed record CombinedService(MultiplexService Service, bool On, bool SwitchedOff, bool TakesAccount,
    IReadOnlyList<SiteAccount> Accounts, SiteAccount? Account, IReadOnlyList<string> MissingSites);

/// <summary>
/// One connection that holds every service (#580): an agent adds it once and signs in to Multiplex once. Its tools are
/// those of the services the person has on, and each runs as it does on the service's own connector: it sees the same
/// claims, for that one service and the person's own account there.
/// </summary>
/// <remarks>
/// Its grant belongs to the person and names no site account, so a site that ends a sign-in never ends the agent's
/// connection: the call answers with the page where the person signs in again.
/// </remarks>
public sealed class CombinedConnection(CombinedConnectionOptions options, ServedServices served, PersonSiteAccounts people, SiteAccountIndex accounts, SiteSessionStore sessions, IAuthStore store,
    AuthIssuer issuer, AuthenticatedEndpoints endpoints, IOptions<McpServerOptions> mcpOptions)
{
    public string Slug => options.Slug;

    public string DisplayName => options.DisplayName;

    public bool IsAt(string? slug) => string.Equals(slug, options.Slug, StringComparison.OrdinalIgnoreCase);

    /// <summary>Every served service, in the order added, as <paramref name="owner"/>'s combined connection sees it.</summary>
    public async Task<IReadOnlyList<CombinedService>> ServicesAsync(string owner, CancellationToken ct)
    {
        var switches = await store.ReadAsync(s => s.Choices.Values.Where(c => c.Owner == owner)
            .ToDictionary(c => c.Slug, c => c.On, StringComparer.Ordinal), ct);
        var services = new List<CombinedService>();
        foreach (var service in served.All) services.Add(await OfAsync(owner, service, switches.GetValueOrDefault(service.Slug), ct));
        return services;
    }

    private async Task<CombinedService> OfAsync(string owner, MultiplexService service, bool? switched, CancellationToken ct)
    {
        var takesAccount = service.NeedsSiteAccount || service.SignIn is not null;
        var own = takesAccount ? await people.OfAsync(owner, service.Slug, ct) : PersonSiteAccount.None;
        var missing = new List<string>();
        foreach (var site in service.UsesSites)
            if ((await accounts.ListAsync(owner, site, ct)).Count == 0) missing.Add(site);

        // Untouched, a service is on when it can work. One whose account the person chose stays listed after the site ends
        // the sign-in, so its tools can say so.
        var usable = missing.Count == 0 && (!service.NeedsSiteAccount || own.All.Count > 0 || own.Chosen);
        return new CombinedService(service, switched ?? usable, switched == false, takesAccount, own.All, own.Current, missing);
    }

    /// <summary>Turns a service on or off for the person. False when no service has this slug.</summary>
    public async Task<bool> SwitchAsync(string owner, string slug, bool on, CancellationToken ct)
    {
        if (served.Find(slug) is not { } service) return false;
        await PersonSiteAccounts.ChangeAsync(store, owner, service.Slug, c => c with { On = on }, ct);
        return true;
    }

    /// <summary>Makes a session on the combined endpoint: the tools of the services the caller has on, and what to know of them.</summary>
    internal async Task ConfigureAsync(HttpContext context, McpServerOptions session, CancellationToken ct)
    {
        var owner = context.User.FindFirst(SiteClaims.Owner)?.Value;
        var on = owner is null ? [] : (await ServicesAsync(owner, ct)).Where(s => s.On).Select(s => s.Service).ToList();
        var slugs = on.Select(s => s.Slug).ToHashSet(StringComparer.Ordinal);
        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        foreach (var tool in session.ToolCollection ?? [])
            if (McpEndpointRouting.SlugOf(tool) is { } slug && slugs.Contains(slug)) tools.Add(tool);
        session.ToolCollection = tools;
        session.ServerInstructions = Instructions(on);
    }

    private string Instructions(IReadOnlyList<MultiplexService> on)
    {
        var parts = new List<string>();
        if (endpoints.FindBySlug(Slug)?.StageNotice is { } notice) parts.Add(notice);
        parts.Add(on.Count == 0
            ? $"No service is on in this connection yet. The person turns services on at {issuer.Issuer}/."
            : $"This one connection holds these services: {string.Join(", ", on.Select(s => s.DisplayName))}. The person turns services on or off, and signs in to their sites, at {issuer.Issuer}/.");
        parts.Add($"If a tool says to reconnect a service's connector, do not reconnect this one: the person signs in to that site again at {issuer.Issuer}/.");
        parts.AddRange(on.Where(s => s.Warning is not null).Select(s => $"{s.DisplayName} (Beta): {s.Warning}"));
        return string.Join(" ", parts);
    }

    /// <summary>
    /// Runs a call that arrived on the combined endpoint as a call to the tool's own service; any other call is passed on
    /// as it is. Runs inside <see cref="McpEndpointRouting.NoteCall"/>, which notes the call for the combined connection.
    /// </summary>
    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> RunAsItsService(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        (request, ct) => request.Services?.GetService<CombinedConnection>() is { } combined
                         && request.User?.FindFirst(SiteClaims.Site)?.Value is { } site && combined.IsAt(site)
            ? combined.RunAsync(request, next, ct)
            : next(request, ct);

    private async ValueTask<CallToolResult> RunAsync(RequestContext<CallToolRequestParams> request,
        McpRequestHandler<CallToolRequestParams, CallToolResult> next, CancellationToken ct)
    {
        var caller = request.User!;
        var owner = caller.FindFirst(SiteClaims.Owner)?.Value ?? throw new InvalidOperationException("The call names no person.");
        var name = request.Params?.Name;
        var tool = (mcpOptions.Value.ToolCollection ?? []).FirstOrDefault(t => t.ProtocolTool.Name == name);
        // No such tool anywhere: the server's own answer says so.
        if (tool is null || McpEndpointRouting.SlugOf(tool) is not { } slug || served.Find(slug) is null) return await next(request, ct);

        var service = (await ServicesAsync(owner, ct)).Single(s => s.Service.Slug == slug);
        if (Refusal(service) is { } refusal) return Error(refusal);

        List<Claim> claims =
        [
            new(SiteClaims.Owner, owner),
            new(SiteClaims.Site, slug),
            new(SiteClaims.ClientId, caller.FindFirst(SiteClaims.ClientId)?.Value ?? ""),
            new("scope", slug),
        ];
        if (service.Account is { } account) claims.Add(new Claim(SiteClaims.AccountId, account.AccountId));
        var asService = new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "Bearer", nameType: SiteClaims.Owner, roleType: null));

        // Tools read whom they run for from the HTTP context, or take the request's user. The server is stateless, so this
        // request carries this one call.
        var http = request.Services!.GetRequiredService<IHttpContextAccessor>().HttpContext
            ?? throw new InvalidOperationException("The combined connection is served over HTTP only.");
        var httpUser = http.User;
        (http.User, request.User) = (asService, asService);
        try
        {
            var result = await next(request, ct);
            return result.IsError is true && await HasEndedAsync(owner, service, ct) ? Error(SignInMessage(service.Service)) : result;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            if (await HasEndedAsync(owner, service, ct)) return Error(SignInMessage(service.Service));
            throw;
        }
        finally
        {
            (http.User, request.User) = (httpUser, caller);
        }
    }

    /// <summary>Why a call to <paramref name="service"/> must not run; null when it may.</summary>
    private string? Refusal(CombinedService service)
    {
        var name = service.Service.DisplayName;
        if (service.SwitchedOff) return $"{name} is turned off in this connection. Nothing was done. The person can turn it on at {RowUrl(service.Service.Slug)}.";
        if (service.MissingSites is [var missing, ..])
            return $"{name} needs a sign-in to {served.Find(missing)?.DisplayName ?? missing}. Nothing was done. The person signs in at {SignInUrl(missing)}, and then this works with no reconnecting.";
        // A service with an optional sign-in (#579) runs without an account; a tool of it that needs one says so itself.
        if (service is { Service.NeedsSiteAccount: true, Account: null, Accounts.Count: > 0 })
            return $"Multiplex cannot tell which {name} account to use. Nothing was done. The person chooses it at {SignInUrl(service.Service.Slug)}.";
        if (service.Service.NeedsSiteAccount && service.Account is null) return SignInMessage(service.Service);
        return service.On ? null : $"{name} is not on in this connection. Nothing was done. The person can turn it on at {RowUrl(service.Service.Slug)}.";
    }

    /// <summary>
    /// Whether the sign-in a failed call ran with is over: the site ended it, and the host removed the account
    /// (<see cref="SiteSessionRefresher"/>), or its stored session is gone. Asked only after a failure, because the session
    /// may be in the person's Bitwarden; one that does not answer says nothing. Never for a service with an optional sign-in
    /// (#579): its tools that need the sign-in say so themselves, and the others fail for another reason.
    /// </summary>
    private async Task<bool> HasEndedAsync(string owner, CombinedService service, CancellationToken ct)
    {
        if (!service.Service.NeedsSiteAccount || service.Account is not { } account) return false;
        if (await accounts.FindAsync(owner, service.Service.Slug, account.AccountId, ct) is null) return true;
        try
        {
            return !await sessions.ExistsAsync(owner, service.Service.Slug, account.AccountId, ct);
        }
        catch (Multiplex.Secrets.SecretVaultException)
        {
            return false;
        }
    }

    private string SignInMessage(MultiplexService service) =>
        $"{service.DisplayName} needs the person to sign in. They sign in at {SignInUrl(service.Slug)}, and then this works with no reconnecting.";

    private string SignInUrl(string slug) => issuer.Issuer + DirectSignIn.PathFor(slug);

    private string RowUrl(string slug) => issuer.Issuer + DirectSignIn.ReturnPathFor(slug);

    private static CallToolResult Error(string message) => new() { IsError = true, Content = [new TextContentBlock { Text = message }] };
}
