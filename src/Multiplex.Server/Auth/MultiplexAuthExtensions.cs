using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Multiplex.Server.Auth.Clients;
using Multiplex.Server.Auth.Store;
using Multiplex.Server.Identity;
using Multiplex.Server.Sites;

namespace Multiplex.Server.Auth;

/// <summary>Returned by <see cref="MultiplexAuthExtensions.AddMultiplexAuth"/> to name the endpoints that need sign-in.</summary>
public sealed partial class MultiplexAuthBuilder(IServiceCollection services)
{
    public IServiceCollection Services { get; } = services;

    /// <summary>
    /// Requires a bearer token for every request to <c>/{slug}/mcp</c>, and makes the slug an OAuth
    /// scope and resource (<c>&lt;PublicBaseUrl&gt;/{slug}/mcp</c>). The first slug added is the one the
    /// root protected resource metadata describes. Every MCP endpoint must be added; one that is not is
    /// refused (404).
    /// </summary>
    /// <param name="needsSiteAccount">True (the default) when the service's tools act on a person's site
    /// account, so connecting it signs in to the site and every call needs a token, even from this host.
    /// False for a service that acts for no one (e.g. <c>amazon</c>): connecting it is a consent page, and
    /// a call from this host may come without a token.</param>
    /// <param name="websiteUrl">The https address of the website the service wraps. The service names it, and
    /// shows the icon at <c>wwwroot/icons/{slug}.png</c>, in its <c>serverInfo</c> (#135).</param>
    /// <param name="stage"><see cref="ServiceStage.Beta"/> for a service that is not yet proven, which warns everyone
    /// who connects it (#172); Production (the default) for one that is.</param>
    /// <param name="warning">A Beta service's own warning, one line said after "This service is in Beta and may have
    /// problems.", e.g. that the site may lock the account. Only a Beta service has one.</param>
    /// <param name="usesOtherSites">True when its tools use the person's sign-ins to other services' sites
    /// (<see cref="MultiplexService.UsesSites"/>): every call needs a token, even from this host.</param>
    /// <param name="siteAccountOptional">True when it has a site sign-in but also works without one; only with
    /// <paramref name="needsSiteAccount"/> false.</param>
    public MultiplexAuthBuilder RequireAuthFor(string slug, string? displayName = null, bool needsSiteAccount = true, string? websiteUrl = null,
        ServiceStage stage = ServiceStage.Production, string? warning = null,
        bool usesOtherSites = false, bool siteAccountOptional = false)
    {
        if (!SlugPattern().IsMatch(slug))
        {
            throw new ArgumentException("A slug is lower-case letters, digits and hyphens, e.g. 'tripit'.", nameof(slug));
        }
        // /icons is open to anyone, so a service there would be served without a token.
        if (slug == Mcp.ServiceIdentity.IconsPath.TrimStart('/'))
        {
            throw new ArgumentException($"'{slug}' is where service icons are served, open to anyone; a service cannot use it.", nameof(slug));
        }
        if (websiteUrl is not null
            && !(Uri.TryCreate(websiteUrl, UriKind.Absolute, out var website) && website.Scheme == Uri.UriSchemeHttps))
        {
            throw new ArgumentException("A website is an absolute https URL, e.g. 'https://www.tripit.com/'.", nameof(websiteUrl));
        }
        if (warning is not null && stage != ServiceStage.Beta)
        {
            throw new ArgumentException("Only a Beta service has a warning; a Production one says nothing of the kind.", nameof(warning));
        }
        // Shown on pages, given to the assistant and printed in a terminal, so one line of plain text: no control
        // characters, no line breaks, and no invisible formatting (such as a right-to-left override) that could disguise it.
        if (warning is not null && (string.IsNullOrWhiteSpace(warning) || warning.Any(IsHiddenOrBreaking)))
        {
            throw new ArgumentException("A warning is one line of plain text.", nameof(warning));
        }
        var registration = new AuthenticatedEndpointOptions.Registration(slug, displayName ?? slug, needsSiteAccount, websiteUrl, stage, warning?.Trim(), usesOtherSites,
            siteAccountOptional);
        Services.Configure<AuthenticatedEndpointOptions>(o => o.Endpoints.Add(registration));
        return this;
    }

    private static bool IsHiddenOrBreaking(char c) => char.GetUnicodeCategory(c) is
        UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$")]
    private static partial Regex SlugPattern();
}

public static class MultiplexAuthExtensions
{
    /// <summary>
    /// Registers the OAuth 2.1 authorization server, the sign-in to Multiplex itself
    /// (<see cref="Identity.MultiplexIdentity"/>), the access gate and the encrypted auth store (under
    /// <c>Multiplex:DataPath</c>, key ring in its <c>keys</c> folder). Configuration is read lazily, so
    /// later configuration sources (tests, user secrets) apply.
    /// </summary>
    public static MultiplexAuthBuilder AddMultiplexAuth(this IServiceCollection services, IConfiguration configuration)
    {
        var builder = new MultiplexAuthBuilder(services);
        if (services.Any(d => d.ServiceType == typeof(AuthIssuer))) return builder;

        services.AddMultiplexIdentity();

        services.AddOptions<MultiplexAuthOptions>().Bind(configuration.GetSection("Multiplex"))
            .Validate(o => o.Auth.RefreshTokenLifetime > TimeSpan.Zero, "Multiplex:Auth:RefreshTokenLifetime must be longer than zero.")
            .ValidateOnStart();
        services.AddOptions<AuthenticatedEndpointOptions>();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<AuthIssuer>();
        services.AddSingleton<IMultiplexAddress>(sp => sp.GetRequiredService<AuthIssuer>());
        services.AddSingleton<AuthenticatedEndpoints>();
        services.TryAddSingleton<IAuthStore, FileAuthStore>();
        services.AddSingleton<ClientMetadataDocuments>();
        services.AddSingleton<OAuthClients>();
        services.AddSingleton<AuthorizationServer>();
        services.AddSingleton<IAuthorizationCompleter>(sp => sp.GetRequiredService<AuthorizationServer>());
        services.AddSingleton<TokenService>();
        services.AddSingleton<ConnectedAgents>();
        services.AddSingleton<AgentCallNotes>();
        services.AddSingleton<IGrantRevoker>(sp => sp.GetRequiredService<TokenService>());

        services.AddHttpClient(ClientMetadataDocuments.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                // A proxy would make the connection, so the public-address check would judge the proxy
                // rather than the document's host.
                UseProxy = false,
                AutomaticDecompression = DecompressionMethods.All,
                // Within the 15 s the whole fetch is allowed: a busy PC was slow to connect, not the host.
                ConnectTimeout = TimeSpan.FromSeconds(10),
                ConnectCallback = ClientMetadataDocuments.ConnectToPublicAddressAsync,
            });

        AddRateLimits(services);
        return builder;
    }

    /// <summary>
    /// Adds the sign-in cookie and Microsoft callback, the rate limiter and the access gate
    /// (<see cref="AccessGate"/>). Call after <c>UseRouting</c> and before <c>UseAuthorization</c> and the
    /// endpoints. Fails at startup outside Development when an endpoint requires sign-in and
    /// <c>Multiplex:PublicBaseUrl</c> is not set.
    /// </summary>
    public static IApplicationBuilder UseMultiplexAuth(this IApplicationBuilder app)
    {
        _ = app.ApplicationServices.GetRequiredService<AuthIssuer>().Issuer;
        app.UseAuthentication();
        app.UseRateLimiter();
        app.UseMiddleware<AccessGate>();
        return app;
    }

    private static void AddRateLimits(IServiceCollection services)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected ??= (context, _) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                {
                    context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
                }
                var request = context.HttpContext.Request;
                if (request.Path.StartsWithSegments("/oauth/authorize", StringComparison.OrdinalIgnoreCase, out var rest)
                    && (!rest.HasValue || rest == "/"))
                {
                    // Refused before the access gate, which would otherwise write this request's line (#407).
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AuthorizeRequestLog));
                    AuthorizeRequestLog.Write(logger, request.Query, null, "refused with 429: too many requests from this address");
                }
                return ValueTask.CompletedTask;
            };

            AddPerIpPolicy(options, OAuthEndpoints.RegisterPolicy, l => (l.RegisterPermitLimit, l.RegisterWindow));
            AddPerIpPolicy(options, OAuthEndpoints.AuthorizePolicy, l => (l.AuthorizePermitLimit, l.AuthorizeWindow));
            AddPerIpPolicy(options, OAuthEndpoints.TokenPolicy, l => (l.TokenPermitLimit, l.TokenWindow));
        });
    }

    private static void AddPerIpPolicy(RateLimiterOptions options, string name, Func<AuthLimits, (int Permits, TimeSpan Window)> select) =>
        options.AddPolicy(name, context =>
        {
            var (permits, window) = select(context.RequestServices.GetRequiredService<IOptions<MultiplexAuthOptions>>().Value.Auth);
            return RateLimitPartition.GetFixedWindowLimiter(ClientAddress(context), _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits,
                Window = window,
                QueueLimit = 0,
            });
        });

    /// <summary>
    /// The rate-limit key for the caller. Behind a local tunnel every request arrives from loopback, so
    /// the last <c>X-Forwarded-For</c> entry is used when it is an IP address: Tailscale Funnel and Serve
    /// overwrite that header with the real caller's address, and an appending proxy puts what it saw
    /// last. IPv6 callers are counted by /64. See <see cref="Sites.RequestOrigin.ClientAddress"/>.
    /// </summary>
    internal static string ClientAddress(HttpContext context) => Sites.RequestOrigin.ClientAddress(context);
}
