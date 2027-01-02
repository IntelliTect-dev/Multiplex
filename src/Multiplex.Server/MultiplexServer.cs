using System.Reflection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Multiplex.Server.Auth;
using Multiplex.Server.HtmlSites;
using Multiplex.Server.Identity;
using Multiplex.Server.Mcp;
using Multiplex.Server.SignIn;

namespace Multiplex.Server;

/// <summary>
/// Hosts a Multiplex server in an ASP.NET Core app (#231): <see cref="AddMultiplexServer(WebApplicationBuilder)"/>
/// registers it, <see cref="MultiplexServerBuilder.AddService"/> adds each service, and
/// <see cref="MapMultiplexServer"/> puts its middleware and endpoints in the app.
/// </summary>
public static class MultiplexServerExtensions
{
    /// <summary>Where the server answers health checks, open to anyone.</summary>
    public const string HealthPath = "/healthz";

    /// <summary>
    /// Registers the server: the OAuth 2.1 authorization server for MCP clients, the sign-in to the server itself
    /// (Microsoft, the allowlist and the access gate), mirrored live site sign-in with its encrypted sessions and
    /// account index (<see cref="SiteAccountIndex"/>), stateless MCP over Streamable HTTP, health checks and the
    /// Data Protection key ring under <c>Multiplex:DataPath</c>. Configuration is read from the <c>Multiplex</c>
    /// and <c>SignIn</c> sections. Add each service with <see cref="MultiplexServerBuilder.AddService"/>.
    /// </summary>
    public static MultiplexServerBuilder AddMultiplexServer(this WebApplicationBuilder builder) =>
        builder.Services.AddMultiplexServer(builder.Configuration);

    /// <inheritdoc cref="AddMultiplexServer(WebApplicationBuilder)"/>
    public static MultiplexServerBuilder AddMultiplexServer(this IServiceCollection services, IConfiguration configuration)
    {
        if (services.Any(d => d.ServiceType == typeof(ServedServices)))
        {
            throw new InvalidOperationException("AddMultiplexServer was already called; call it once and add every service to the builder it returns.");
        }

        services.AddHealthChecks();
        // MapMultiplexServer adds UseAuthorization; an app without Razor Pages or controllers has not registered it.
        services.AddAuthorization();
        // What every service may take from the host (IMultiplexProvider.Register): one key ring, the clock and confirm tokens.
        services.TryAddSingleton(TimeProvider.System);
        services.AddMultiplexDataProtection();
        services.TryAddSingleton<ConfirmTokens>();

        // Every service needs sign-in (#80). The ones that act on a person's site account connect by signing in to that
        // site; the ones that act for no one connect through a consent page.
        var auth = services.AddMultiplexAuth(configuration);
        var signIn = services.AddSiteSignIn(configuration);
        // A renamed service's grants were issued for an address no longer served (MoveSiteData, #371).
        services.AddHostedService<MovedSiteGrantRevoker>();

        // Stateless Streamable HTTP: no Mcp-Session-Id, safe behind a load balancer without sticky sessions.
        var mcp = services
            .AddMcpServer()
            .WithHttpTransport(options =>
            {
                options.Stateless = true;
                options.ConfigureSessionOptions = McpEndpointRouting.ConfigureForEndpoint;
            })
            // The home page shows whether each connected agent's calls work (#506).
            // Inside it, a call on the combined connection becomes a call to the tool's own service (#580).
            .WithRequestFilters(filters => filters.AddCallToolFilter(McpEndpointRouting.NoteCall).AddCallToolFilter(CombinedConnection.RunAsItsService));

        var served = new ServedServices();
        services.AddSingleton(served);
        // Each service names the website it wraps, and shows that site's icon, in its serverInfo (#135).
        services.AddSingleton<ServiceIdentity>();
        // The tools page runs a service's tools for the person signed in on the web (#410).
        services.AddHttpContextAccessor();
        services.AddSingleton<WebToolRunner>();
        return new MultiplexServerBuilder(services, configuration, auth, signIn, mcp, served);
    }

    /// <summary>
    /// Adds the server's middleware and maps its endpoints. The middleware is WebSockets (the live sign-in mirror),
    /// routing, the sign-in cookie, rate limits, the access gate (<see cref="AccessGate"/>) and authorization. The
    /// endpoints are <see cref="HealthPath"/>, the OAuth endpoints and metadata, sign-out, each service's
    /// <c>/{slug}/mcp</c>, the service icons, the connect pages, the Bitwarden settings pages (#472) and the hand-over pages. Call it after the app's own
    /// exception handler and HTTPS redirection, and before mapping its own pages, which are then behind the access
    /// gate: a page needs a person signed in, except from this machine. A request counts as from this machine when it
    /// comes over loopback with no <c>X-Forwarded-For</c> or <c>Forwarded</c> header, so a reverse proxy on the same
    /// machine must add one. Fails at startup when a service is served without sign-in or its sign-in definition
    /// signs in to another site, a site it uses is not served, or, outside Development, when <c>Multiplex:PublicBaseUrl</c> is not set.
    /// </summary>
    public static WebApplication MapMultiplexServer(this WebApplication app)
    {
        var served = app.Services.GetService<ServedServices>()
            ?? throw new InvalidOperationException("Call builder.AddMultiplexServer() before app.MapMultiplexServer().");
        McpEndpointRouting.EnsureEveryEndpointRequiresSignIn(served.All,
            app.Services.GetRequiredService<IOptions<AuthenticatedEndpointOptions>>());
        EnsureEverySignInIsForItsService(served.All, app.Services.GetServices<ISiteSignInDefinition>());
        EnsureUsedSitesAreServed(served.All);
        EnsureSiteDataMovesFit(served.All, app.Services.GetServices<SiteDataMove>());

        app.UseWebSockets();
        app.UseRouting();
        app.UseMultiplexAuth();
        app.UseAuthorization();

        app.MapHealthChecks(HealthPath);
        app.MapMultiplexAuth();
        app.MapMultiplexSignOut();
        app.MapMcpEndpoints();
        app.MapServiceIcons();
        app.MapConnectPages();
        app.MapBitwardenPages();
        app.MapSiteHandOverPages();
        return app;
    }

    /// <summary>
    /// Fails when a move of sign-ins (<see cref="MultiplexServerBuilder.MoveSiteData"/>) goes to a slug no service has,
    /// comes from one still served, or chains or cycles with another.
    /// </summary>
    private static void EnsureSiteDataMovesFit(IEnumerable<MultiplexService> services, IEnumerable<SiteDataMove> moves)
    {
        var problems = SiteDataMover.ProblemsOf(moves, services.Select(s => s.Slug));
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"The server cannot start: {string.Join("; ", problems)}.");
        }
    }

    /// <summary>Fails when a service uses a site (<see cref="MultiplexService.UsesSites"/>) that no served service signs in to.</summary>
    private static void EnsureUsedSitesAreServed(IReadOnlyCollection<MultiplexService> services)
    {
        var problems = ServiceRules.UsedSiteProblemsOf(services).ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"The server cannot start: {string.Join("; ", problems)}.");
        }
    }

    /// <summary>
    /// Fails when a served service's own sign-in definition signs in to another site: connecting the service would
    /// find no sign-in for it. A definition the host put in place of the service's own is not checked.
    /// </summary>
    private static void EnsureEverySignInIsForItsService(IEnumerable<MultiplexService> services, IEnumerable<ISiteSignInDefinition> definitions)
    {
        var created = definitions.ToList();
        var problems = services
            .Where(s => s.SignIn is not null)
            .Select(s => (Service: s, Definition: created.FirstOrDefault(d => d.GetType() == s.SignIn)))
            .Where(p => p.Definition is not null && !string.Equals(p.Definition.Slug, p.Service.Slug, StringComparison.Ordinal))
            .Select(p => $"service '{p.Service.Slug}': its sign-in definition signs in to '{p.Definition!.Slug}', not '{p.Service.Slug}'")
            .ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"The server cannot start: {string.Join("; ", problems)}.");
        }
    }
}

/// <summary>
/// Returned by <see cref="MultiplexServerExtensions.AddMultiplexServer(WebApplicationBuilder)"/>: adds the services
/// the server serves.
/// </summary>
public sealed class MultiplexServerBuilder
{
    private readonly ServedServices _served;

    internal MultiplexServerBuilder(IServiceCollection services, IConfiguration configuration, MultiplexAuthBuilder auth,
        SiteSignInBuilder signIn, IMcpServerBuilder mcp, ServedServices served)
    {
        Services = services;
        Configuration = configuration;
        Auth = auth;
        SignIn = signIn;
        Mcp = mcp;
        _served = served;
    }

    public IServiceCollection Services { get; }

    public IConfiguration Configuration { get; }

    /// <summary>The OAuth registrations. <see cref="AddService"/> makes each service's; nothing else needs to.</summary>
    internal MultiplexAuthBuilder Auth { get; }

    /// <summary>The site sign-in definitions. <see cref="AddService"/> adds each service's; nothing else needs to.</summary>
    internal SiteSignInBuilder SignIn { get; }

    /// <summary>The MCP server, for what <see cref="AddService"/> does not cover.</summary>
    public IMcpServerBuilder Mcp { get; }

    /// <summary>
    /// A service once served at <paramref name="fromSlug"/> is now served at <paramref name="toSlug"/>: when the server
    /// starts, each person's stored sign-ins move to the new slug (<see cref="SiteDataMover"/>; nothing is deleted).
    /// Grants and tokens issued for the old address are not moved: a client connects again at the new one. The old
    /// address is not served (404) unless a service is added there. <see cref="MovedSiteGrantRevoker"/> revokes the old
    /// address's grants when the server starts. <see cref="MultiplexServerExtensions.MapMultiplexServer"/> fails unless
    /// <paramref name="toSlug"/> is served, <paramref name="fromSlug"/> is not, and no move chains or cycles with another.
    /// </summary>
    public MultiplexServerBuilder MoveSiteData(string fromSlug, string toSlug)
    {
        var move = new SiteDataMove(SignInPaths.CheckSlug(fromSlug), SignInPaths.CheckSlug(toSlug));
        if (move.FromSlug == move.ToSlug) throw new ArgumentException("A slug cannot move to itself.", nameof(toSlug));
        Services.AddSingleton(move);
        return this;
    }

    /// <summary>
    /// Serves <paramref name="service"/> at <c>/{slug}/mcp</c>: every call there needs a token for it, connecting it
    /// signs in to its site with its <see cref="MultiplexService.SignIn"/> definition (or shows a consent page, for a
    /// service that acts for no one), and its tools are <paramref name="toolTypes"/>. Each tool class carries
    /// <c>[McpServerToolType]</c> and <c>[McpEndpoint("&lt;slug&gt;")]</c> naming this service. Its icon is
    /// <c>wwwroot/icons/{slug}.png</c> unless <see cref="UseIconFile"/> names another file;
    /// <see cref="MultiplexService.IconFile"/> is read only by Multiplex's provider loader, not here.
    /// </summary>
    /// <exception cref="ArgumentException">The service, or a tool class, does not fit; the message names every problem.</exception>
    /// <exception cref="InvalidOperationException">A service with this slug is already served.</exception>
    public MultiplexServerBuilder AddService(MultiplexService service, params IEnumerable<Type> toolTypes)
    {
        ArgumentNullException.ThrowIfNull(service);
        var tools = toolTypes.ToList();
        var problems = ServiceRules.ProblemsOf(service).Concat(tools.SelectMany(t => ToolProblems(service, t))).ToList();
        if (problems.Count > 0)
        {
            throw new ArgumentException($"Service '{service.Slug}' does not fit: {string.Join("; ", problems)}.", nameof(service));
        }

        _served.Add(service);
        Auth.RequireAuthFor(service.Slug, service.DisplayName, service.NeedsSiteAccount, service.WebsiteUrl, service.Stage, service.Warning,
            service.UsesSites.Count > 0, siteAccountOptional: !service.NeedsSiteAccount && service.SignIn is not null);
        if (service.SignIn is { } definition) SignIn.AddSite(definition);
        // As IEnumerable<Type>: a List<Type> would bind to the SDK's WithTools<T>(T target) and register the list itself,
        // which has no tools.
        if (tools.Count > 0) Mcp.WithTools((IEnumerable<Type>)tools);
        return this;
    }

    /// <summary>
    /// Also serves one connection that holds every service, at <c>/{slug}/mcp</c> (<see cref="CombinedConnection"/>, #580):
    /// an agent adds it once, and its tools are those of the services the person has on. Each service keeps its own
    /// address. The app shows the switches: <see cref="CombinedConnection.ServicesAsync"/> and
    /// <see cref="CombinedConnection.SwitchAsync"/>. Its icon is <c>wwwroot/icons/{slug}.png</c>.
    /// </summary>
    public MultiplexServerBuilder AddCombinedConnection(string slug = "all", string displayName = "All Services",
        ServiceStage stage = ServiceStage.Production)
    {
        // It acts for the person on every site they use, so no call may come without a token.
        Auth.RequireAuthFor(slug, displayName, needsSiteAccount: false, stage: stage, usesOtherSites: true);
        Services.AddSingleton(new CombinedConnectionOptions(slug, displayName));
        Services.AddSingleton<CombinedConnection>();
        return this;
    }

    /// <summary>
    /// Serves <paramref name="file"/> (a PNG, such as an installed provider's icon in its own folder) as the icon of the
    /// service at <paramref name="slug"/>, at <c>/icons/{slug}.png</c> and in its <c>serverInfo</c>, instead of
    /// <c>wwwroot/icons/{slug}.png</c>. Add the service first.
    /// </summary>
    /// <exception cref="ArgumentException">The file does not exist or is not a PNG.</exception>
    /// <exception cref="InvalidOperationException">No service with this slug is served.</exception>
    public MultiplexServerBuilder UseIconFile(string slug, string file)
    {
        var path = Path.GetFullPath(file);
        if (!File.Exists(path)) throw new ArgumentException($"The icon '{path}' for '{slug}' does not exist.", nameof(file));
        if (!IsPng(path)) throw new ArgumentException($"The icon '{path}' for '{slug}' is not a PNG.", nameof(file));
        _served.AddIconFile(slug, path);
        return this;
    }

    private static bool IsPng(string file)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Span<byte> header = stackalloc byte[8];
        using var stream = File.OpenRead(file);
        return stream.ReadAtLeast(header, 8, throwOnEndOfStream: false) == 8 && header.SequenceEqual(signature);
    }

    private static IEnumerable<string> ToolProblems(MultiplexService service, Type type) =>
        type.GetCustomAttribute<McpEndpointAttribute>()?.Slug switch
        {
            null => [$"tool class {type.FullName} names no [McpEndpoint]"],
            var slug when slug != service.Slug => [$"tool class {type.FullName} serves '{slug}', not '{service.Slug}'"],
            _ => [],
        };
}

/// <summary>What every service must satisfy on its own, whoever adds it: a host or a provider.</summary>
public static class ServiceRules
{
    /// <summary>Every problem with <paramref name="service"/>, each starting with <c>service '&lt;slug&gt;'</c>; none when it fits.</summary>
    public static IEnumerable<string> ProblemsOf(MultiplexService service)
    {
        // The same rules a registration enforces, checked here so every problem is reported at once.
        string? registration = null;
        try
        {
            new MultiplexAuthBuilder(new ServiceCollection()).RequireAuthFor(service.Slug, service.DisplayName, service.NeedsSiteAccount,
                service.WebsiteUrl, service.Stage, service.Warning);
        }
        catch (ArgumentException e)
        {
            registration = $"service '{service.Slug}': {e.Message.Split(" (Parameter")[0]}";
        }
        if (registration is not null) yield return registration;
        if (string.IsNullOrWhiteSpace(service.WebsiteUrl)) yield return $"service '{service.Slug}' names no website";

        if (service.NeedsSiteAccount && service.SignIn is null)
            yield return $"service '{service.Slug}' acts on a site account but names no sign-in definition (SignIn)";
        if (!service.NeedsSiteAccount && service.SignIn is { } optional && typeof(ISiteFormSignIn).IsAssignableFrom(optional))
            yield return $"service '{service.Slug}' makes its sign-in optional, which a plain form sign-in cannot be yet";
        if (service.SignIn is { } signIn && !(typeof(ISiteSignInDefinition).IsAssignableFrom(signIn) && signIn is { IsClass: true, IsAbstract: false }))
            yield return $"service '{service.Slug}': {signIn.FullName} is not an ISiteSignInDefinition class";

        if ((service.NeedsSiteAccount || service.SignIn is not null) && service.UsesSites.Count > 0)
            yield return $"service '{service.Slug}' uses other sites' sign-ins, so it has none of its own (NeedsSiteAccount = false)";
        if (service.UsesSites.Contains(service.Slug, StringComparer.Ordinal))
            yield return $"service '{service.Slug}' names itself as a site it uses";
        foreach (var repeated in service.UsesSites.GroupBy(s => s, StringComparer.Ordinal).Where(g => g.Count() > 1))
            yield return $"service '{service.Slug}' names '{repeated.Key}' twice as a site it uses";
    }

    /// <summary>
    /// Every site one of <paramref name="services"/> uses (<see cref="MultiplexService.UsesSites"/>) that none of them
    /// signs in to. Needs them all, so it is checked once every service is known.
    /// </summary>
    public static IEnumerable<string> UsedSiteProblemsOf(IReadOnlyCollection<MultiplexService> services)
    {
        foreach (var service in services)
        {
            foreach (var site in service.UsesSites.Where(s => s != service.Slug).Distinct(StringComparer.Ordinal))
            {
                var used = services.FirstOrDefault(s => string.Equals(s.Slug, site, StringComparison.Ordinal));
                if (used is null) yield return $"service '{service.Slug}' uses the site '{site}', which no service serves";
                else if (!used.NeedsSiteAccount && used.SignIn is null) yield return $"service '{service.Slug}' uses the site '{site}', which has no sign-in";
            }
        }
    }
}
