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

        // Stateless Streamable HTTP: no Mcp-Session-Id, safe behind a load balancer without sticky sessions.
        var mcp = services
            .AddMcpServer()
            .WithHttpTransport(options =>
            {
                options.Stateless = true;
                options.ConfigureSessionOptions = McpEndpointRouting.ConfigureForEndpoint;
            });

        var served = new ServedServices();
        services.AddSingleton(served);
        // Each service names the website it wraps, and shows that site's icon, in its serverInfo (#135).
        services.AddSingleton<ServiceIdentity>();
        return new MultiplexServerBuilder(services, configuration, auth, signIn, mcp, served);
    }

    /// <summary>
    /// Adds the server's middleware and maps its endpoints. The middleware is WebSockets (the live sign-in mirror),
    /// routing, the sign-in cookie, rate limits, the access gate (<see cref="AccessGate"/>) and authorization. The
    /// endpoints are <see cref="HealthPath"/>, the OAuth endpoints and metadata, sign-out, each service's
    /// <c>/{slug}/mcp</c>, the service icons, the connect pages and the hand-over pages. Call it after the app's own
    /// exception handler and HTTPS redirection, and before mapping its own pages; every page is then behind the
    /// sign-in. Fails at startup when a service is served without sign-in, or, outside Development, when
    /// <c>Multiplex:PublicBaseUrl</c> is not set.
    /// </summary>
    public static WebApplication MapMultiplexServer(this WebApplication app)
    {
        var served = app.Services.GetService<ServedServices>()
            ?? throw new InvalidOperationException("Call builder.AddMultiplexServer() before app.MapMultiplexServer().");
        McpEndpointRouting.EnsureEveryEndpointRequiresSignIn(served.All,
            app.Services.GetRequiredService<IOptions<AuthenticatedEndpointOptions>>());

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
        app.MapSiteHandOverPages();
        return app;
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
    public MultiplexAuthBuilder Auth { get; }

    /// <summary>The site sign-in definitions. <see cref="AddService"/> adds each service's; nothing else needs to.</summary>
    public SiteSignInBuilder SignIn { get; }

    /// <summary>The MCP server, for what <see cref="AddService"/> does not cover.</summary>
    public IMcpServerBuilder Mcp { get; }

    /// <summary>
    /// Serves <paramref name="service"/> at <c>/{slug}/mcp</c>: every call there needs a token for it, connecting it
    /// signs in to its site with its <see cref="MultiplexService.SignIn"/> definition (or shows a consent page, for a
    /// service that acts for no one), and its tools are <paramref name="toolTypes"/>. Each tool class carries
    /// <c>[McpServerToolType]</c> and <c>[McpEndpoint("&lt;slug&gt;")]</c> naming this service. Its icon is
    /// <c>wwwroot/icons/{slug}.png</c> unless <see cref="UseIconFile"/> names another file.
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
        Auth.RequireAuthFor(service.Slug, service.DisplayName, service.NeedsSiteAccount, service.WebsiteUrl, service.Stage, service.Warning);
        if (service.SignIn is { } definition) SignIn.AddSite(definition);
        if (tools.Count > 0) Mcp.WithTools(tools);
        return this;
    }

    /// <summary>
    /// Serves <paramref name="file"/> (a PNG, such as an installed provider's icon in its own folder) as the icon of the
    /// service at <paramref name="slug"/>, at <c>/icons/{slug}.png</c> and in its <c>serverInfo</c>, instead of
    /// <c>wwwroot/icons/{slug}.png</c>. Add the service first.
    /// </summary>
    public MultiplexServerBuilder UseIconFile(string slug, string file)
    {
        _served.AddIconFile(slug, Path.GetFullPath(file));
        return this;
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
        if (!service.NeedsSiteAccount && service.SignIn is not null)
            yield return $"service '{service.Slug}' acts for no one, so it takes no sign-in definition";
        if (service.SignIn is { } signIn && !(typeof(ISiteSignInDefinition).IsAssignableFrom(signIn) && signIn is { IsClass: true, IsAbstract: false }))
            yield return $"service '{service.Slug}': {signIn.FullName} is not an ISiteSignInDefinition class";
    }
}
