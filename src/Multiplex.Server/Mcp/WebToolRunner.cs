using System.IO.Pipelines;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Multiplex.Server.Auth;
using Multiplex.Server.Identity;
using Multiplex.Server.SignIn;
using Multiplex.Server.Sites;

namespace Multiplex.Server.Mcp;

/// <summary>What happened when the tools page asked to run a tool (#410).</summary>
public abstract record WebToolRun
{
    /// <summary>The tool ran. <paramref name="Account"/> is the site account it ran as; null for a service that uses none.</summary>
    public sealed record Ran(CallToolResult Result, SiteAccount? Account) : WebToolRun;

    /// <summary>The service acts on a site account and the person has none for it yet.</summary>
    public sealed record NeedsSiteSignIn(AuthenticatedEndpoint Service) : WebToolRun;

    /// <summary>No person is signed in to Multiplex on this web request.</summary>
    public sealed record NotSignedIn : WebToolRun;

    /// <summary>No served service has this slug, or it has no tool by this name.</summary>
    public sealed record NotFound : WebToolRun;
}

/// <summary>
/// Lists and runs a service's tools for the person signed in to Multiplex on a web request: the tools page (#410).
/// </summary>
/// <remarks>
/// <para>
/// The tools are the ones an MCP session for the service sees (<see cref="McpEndpointRouting.ToolsFor"/>), so the
/// page holds no code for any one service. A tool runs in this process, through an MCP server and client joined by
/// pipes, never over the HTTP endpoint: <see cref="AccessGate"/> never lets a web sign-in authorize <c>/{slug}/mcp</c>.
/// </para>
/// <para>
/// The tool sees what a token for the person would carry: <see cref="SiteClaims.Owner"/> is the web sign-in's own
/// person, and <see cref="SiteClaims.AccountId"/> is one of that person's own site accounts for the service
/// (<see cref="SiteAccountIndex"/>). Neither ever comes from the request's form. Tools read them through
/// <see cref="IHttpContextAccessor"/>, so the call runs with an HTTP context of its own that carries them; the page's
/// own context is never changed.
/// </para>
/// </remarks>
public sealed class WebToolRunner(
    IServiceProvider services,
    IOptions<McpServerOptions> mcpOptions,
    ServedServices served,
    AuthenticatedEndpoints endpoints,
    SiteAccountIndex accounts,
    OptionalSiteAccount optional,
    ServiceIdentity identity,
    ILoggerFactory loggers)
{
    /// <summary>The client id a tool sees for a run from the tools page (a token's <see cref="SiteClaims.ClientId"/>).</summary>
    public const string ClientId = "multiplex-tools-page";

    private readonly ILogger _log = loggers.CreateLogger<WebToolRunner>();

    /// <summary>Every served service, in the order added.</summary>
    public IReadOnlyList<AuthenticatedEndpoint> Services =>
        [.. served.All.Select(s => endpoints.FindBySlug(s.Slug)).OfType<AuthenticatedEndpoint>()];

    /// <summary>The served service at <paramref name="slug"/> (any case), or null.</summary>
    public AuthenticatedEndpoint? Service(string? slug) =>
        string.IsNullOrEmpty(slug) ? null : Services.FirstOrDefault(s => string.Equals(s.Slug, slug, StringComparison.OrdinalIgnoreCase));

    /// <summary>The tools of the service at <paramref name="slug"/>, as an MCP client lists them; none for an unknown slug.</summary>
    public IReadOnlyList<Tool> ToolsOf(string slug) =>
        Service(slug) is { } service ? [.. McpEndpointRouting.ToolsFor(mcpOptions.Value.ToolCollection, service.Slug).Select(t => t.ProtocolTool)] : [];

    /// <summary>
    /// The site account a run for <paramref name="webUser"/> on the service would use: the first of the person's own
    /// accounts for it, or the one an agent would use where the sign-in is optional. Null when the service uses none, nobody is signed in, or the person has none.
    /// </summary>
    public async Task<SiteAccount?> AccountForAsync(ClaimsPrincipal webUser, AuthenticatedEndpoint service, CancellationToken ct) =>
        MultiplexIdentity.PersonOf(webUser) is not { } person ? null
        : service.NeedsSiteAccount ? (await accounts.ListAsync(person.Owner, service.Slug, ct)).FirstOrDefault()
        : await optional.ForAsync(person.Owner, service, ct);

    /// <summary>Runs <paramref name="tool"/> of the service at <paramref name="slug"/> as the person signed in on <paramref name="webUser"/>.</summary>
    public async Task<WebToolRun> RunAsync(ClaimsPrincipal webUser, string slug, string tool,
        IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken ct)
    {
        if (MultiplexIdentity.PersonOf(webUser) is not { } person) return new WebToolRun.NotSignedIn();
        if (Service(slug) is not { } service) return new WebToolRun.NotFound();
        var tools = McpEndpointRouting.ToolsFor(mcpOptions.Value.ToolCollection, service.Slug);
        if (!tools.TryGetPrimitive(tool, out _)) return new WebToolRun.NotFound();

        var account = await AccountForAsync(webUser, service, ct);
        if (service.NeedsSiteAccount && account is null) return new WebToolRun.NeedsSiteSignIn(service);

        List<Claim> claims = [new(SiteClaims.Owner, person.Owner), new(SiteClaims.Site, service.Slug), new(SiteClaims.ClientId, ClientId)];
        if (account is not null) claims.Add(new Claim(SiteClaims.AccountId, account.AccountId));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "MultiplexToolsPage", nameType: SiteClaims.Owner, roleType: null));

        _log.LogInformation("The tools page runs {Tool} on {Site} for a signed-in person.", tool, service.Slug);
        var result = await InOwnContextAsync(principal, scope => CallAsync(scope, service, tools, principal, tool, arguments, ct), ct);
        return new WebToolRun.Ran(result, account);
    }

    /// <summary>
    /// Runs <paramref name="work"/> with an HTTP context of its own for <paramref name="principal"/>. The flow is not
    /// carried over from the page, so setting <see cref="IHttpContextAccessor.HttpContext"/> there leaves the page's
    /// context as it was.
    /// </summary>
    private async Task<T> InOwnContextAsync<T>(ClaimsPrincipal principal, Func<IServiceProvider, Task<T>> work, CancellationToken ct)
    {
        Task<T> task;
        using (ExecutionContext.SuppressFlow())
        {
            task = Task.Run(async () =>
            {
                await using var scope = services.CreateAsyncScope();
                var accessor = scope.ServiceProvider.GetService<IHttpContextAccessor>();
                if (accessor is not null)
                {
                    accessor.HttpContext = new DefaultHttpContext
                    {
                        User = principal,
                        RequestServices = scope.ServiceProvider,
                        RequestAborted = ct,
                    };
                }
                try
                {
                    return await work(scope.ServiceProvider);
                }
                finally
                {
                    if (accessor is not null) accessor.HttpContext = null;
                }
            }, ct);
        }
        return await task;
    }

    private async Task<CallToolResult> CallAsync(IServiceProvider scope, AuthenticatedEndpoint service,
        McpServerPrimitiveCollection<McpServerTool> tools, ClaimsPrincipal principal, string tool,
        IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken ct)
    {
        var toServer = new Pipe();
        var toClient = new Pipe();
        var options = new McpServerOptions
        {
            ServerInfo = identity.ServerInfo(service.Slug),
            ToolCollection = tools,
            // InOwnContextAsync already made one scope for this run, which the HTTP context carries too.
            ScopeRequests = false,
        };
        // A tool that takes the request's user, rather than reading the HTTP context, gets the same person.
        options.Filters.Message.IncomingFilters.Add(next => (context, token) =>
        {
            context.User = principal;
            return next(context, token);
        });

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var server = McpServer.Create(
            new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream(), loggerFactory: loggers),
            options, loggers, scope);
        var running = server.RunAsync(stop.Token);
        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream(), loggers),
                new McpClientOptions { ClientInfo = new Implementation { Name = ClientId, Version = "1.0" } }, loggers, ct);
            return await client.CallToolAsync(tool, arguments.ToDictionary(a => a.Key, a => (object?)a.Value), cancellationToken: ct);
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await running;
            }
            catch (OperationCanceledException)
            {
                // The server stops when the call is done.
            }
            catch (Exception e)
            {
                // The call's own outcome (or exception) is what the page reports.
                _log.LogWarning(e, "The in-process MCP server for {Site} stopped with an error.", service.Slug);
            }
        }
    }
}
