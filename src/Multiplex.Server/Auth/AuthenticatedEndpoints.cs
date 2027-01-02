using Microsoft.Extensions.Options;

namespace Multiplex.Server.Auth;

/// <summary>One <c>/{slug}/mcp</c> endpoint that requires a bearer token.</summary>
/// <param name="Slug">Lower-case endpoint slug, also the OAuth scope, e.g. <c>tripit</c>.</param>
/// <param name="DisplayName">Name shown in protected resource metadata.</param>
/// <param name="Resource">The canonical resource URL and token audience: <c>&lt;issuer&gt;/&lt;slug&gt;/mcp</c>.</param>
/// <param name="ResourceMetadataUrl">Where its RFC 9728 metadata is served.</param>
/// <param name="NeedsSiteAccount">Whether its tools act on a person's site account (see <see cref="MultiplexAuthBuilder.RequireAuthFor"/>).</param>
/// <param name="WebsiteUrl">The website the service wraps, which it names in its <c>serverInfo</c> (#135).</param>
/// <param name="Stage">Whether it is proven, or in Beta and warns everyone who connects it (#172).</param>
/// <param name="Warning">A Beta service's own warning, said after <see cref="BetaNotice"/>; null for none.</param>
/// <param name="UsesOtherSites">Whether its tools use the person's sign-ins to other services' sites (<see cref="MultiplexService.UsesSites"/>).</param>
/// <param name="SiteAccountOptional">Whether it has a site sign-in but also works without one (<see cref="MultiplexService.NeedsSiteAccount"/>).</param>
public sealed record AuthenticatedEndpoint(
    string Slug, string DisplayName, string Resource, string ResourceMetadataUrl, bool NeedsSiteAccount = true, string? WebsiteUrl = null,
    ServiceStage Stage = ServiceStage.Production, string? Warning = null, bool UsesOtherSites = false, bool SiteAccountOptional = false)
{
    /// <summary>Whether its tools act on any site account of a person's, so that no call may come without a token.</summary>
    public bool ActsForPerson => NeedsSiteAccount || UsesOtherSites;

    /// <summary>What every Beta service says first.</summary>
    public const string BetaNotice = "This service is in Beta and may have problems.";

    /// <summary>Its name as an assistant shows it: a Beta service's name ends in "(Beta)".</summary>
    public string Title => Stage == ServiceStage.Beta ? $"{DisplayName} (Beta)" : DisplayName;

    /// <summary>What to tell everyone who meets a Beta service, before they connect it; null for a Production one.</summary>
    public string? StageNotice => Stage != ServiceStage.Beta ? null : Warning is null ? BetaNotice : $"{BetaNotice} {Warning}";
}

/// <summary>The registry of authenticated slugs (see <see cref="MultiplexAuthBuilder.RequireAuthFor"/>).</summary>
public sealed class AuthenticatedEndpoints
{
    private readonly Lazy<IReadOnlyList<AuthenticatedEndpoint>> _all;

    public AuthenticatedEndpoints(IOptions<AuthenticatedEndpointOptions> options, AuthIssuer issuer)
    {
        _all = new Lazy<IReadOnlyList<AuthenticatedEndpoint>>(() => Distinct(options.Value.Endpoints)
            .Select(e => new AuthenticatedEndpoint(
                e.Slug,
                e.DisplayName,
                $"{issuer.Issuer}/{e.Slug}/mcp",
                $"{issuer.Issuer}/.well-known/oauth-protected-resource/{e.Slug}/mcp",
                e.NeedsSiteAccount,
                e.WebsiteUrl,
                e.Stage,
                e.Warning,
                e.UsesOtherSites,
                e.SiteAccountOptional))
            .ToList());
    }

    /// <summary>
    /// Each slug once. The same registration made twice is harmless, but two different ones would silently drop the
    /// second, and with it perhaps a Beta warning (#172), so they stop startup.
    /// </summary>
    internal static IEnumerable<AuthenticatedEndpointOptions.Registration> Distinct(
        IEnumerable<AuthenticatedEndpointOptions.Registration> registrations)
    {
        foreach (var group in registrations.GroupBy(e => e.Slug, StringComparer.Ordinal))
        {
            if (group.Distinct().Skip(1).Any())
            {
                throw new InvalidOperationException($"'{group.Key}' is registered twice, differently. Register each service once.");
            }
            yield return group.First();
        }
    }

    /// <summary>In registration order; the first is described by the root resource metadata.</summary>
    public IReadOnlyList<AuthenticatedEndpoint> All => _all.Value;

    /// <summary>Finds a slug, ignoring case (routing does, so protection must too).</summary>
    public AuthenticatedEndpoint? FindBySlug(string slug) =>
        All.FirstOrDefault(e => string.Equals(e.Slug, slug, StringComparison.OrdinalIgnoreCase));

    /// <summary>Finds the endpoint whose resource URL is exactly <paramref name="resource"/>.</summary>
    public AuthenticatedEndpoint? FindByResource(string resource) =>
        All.FirstOrDefault(e => string.Equals(e.Resource, resource, StringComparison.Ordinal));

    /// <summary>
    /// The endpoint a request path belongs to, when its first two segments are <c>{slug}/mcp</c> for an
    /// authenticated slug. Matching ignores case and empty segments, so no spelling that routing would
    /// send to the MCP endpoint slips past protection.
    /// </summary>
    public AuthenticatedEndpoint? FindByPath(PathString path)
    {
        if (!path.HasValue || All.Count == 0) return null;

        var segments = path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 2 && string.Equals(segments[1], "mcp", StringComparison.OrdinalIgnoreCase)
            ? FindBySlug(segments[0])
            : null;
    }
}
