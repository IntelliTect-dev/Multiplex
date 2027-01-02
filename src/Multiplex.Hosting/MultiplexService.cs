namespace Multiplex.Hosting;

/// <summary>One service a provider adds: an MCP server for one website at <c>/{slug}/mcp</c>.</summary>
/// <param name="Slug">Lower-case letters, digits and hyphens, e.g. <c>polarsteps</c>; also its OAuth scope.</param>
/// <param name="DisplayName">The website's name as people know it, e.g. "Polarsteps".</param>
/// <param name="WebsiteUrl">The https address of the website it wraps, which it names in its <c>serverInfo</c>.</param>
public sealed record MultiplexService(string Slug, string DisplayName, string WebsiteUrl)
{
    /// <summary>
    /// True (the default) when its tools act on a person's site account: connecting it signs in to the site with
    /// <see cref="SignIn"/>. False for a service that works without one. With no <see cref="SignIn"/> it acts for no one,
    /// and connecting it is a consent page. With one, the sign-in is optional (#579): connecting it offers the sign-in and
    /// "Use without signing in", and a connection outlives the site ending the sign-in. Its tools see no
    /// <see cref="SiteClaims.AccountId"/> until the person has signed in to the site, and then act as that account; a tool
    /// that needs one answers with the sign-in page, <c>{BaseUrl}/connect/{slug}?p=direct</c>. Optional since 1.6.
    /// </summary>
    public bool NeedsSiteAccount { get; init; } = true;

    /// <summary>
    /// Its <see cref="ISiteSignInDefinition"/> type, resolved from DI, so it may take configuration. Required when
    /// <see cref="NeedsSiteAccount"/>. Without that, the sign-in is optional; it is then one on the site's own page,
    /// not an <see cref="ISiteFormSignIn"/>.
    /// </summary>
    public Type? SignIn { get; init; }

    /// <summary>
    /// The slugs of other served services whose sign-ins this one uses (#367), for a service whose tools act on several
    /// sites at once for one person. Connecting it needs a sign-in to each of them, made on that site's own connect page,
    /// and its tools read those sessions through <see cref="IUsedSiteSessions"/>. Such a service has no site account of its
    /// own, so <see cref="NeedsSiteAccount"/> is false, but it does act for a person: every call needs a token. Since 1.5.
    /// </summary>
    public IReadOnlyList<string> UsesSites { get; init; } = [];

    /// <summary><see cref="ServiceStage.Beta"/> until it has proved itself; Beta warns everyone who connects it.</summary>
    public ServiceStage Stage { get; init; } = ServiceStage.Production;

    /// <summary>A Beta service's own one-line warning, e.g. that the site may lock the account. Null for none.</summary>
    public string? Warning { get; init; }

    /// <summary>
    /// The website's icon: a square PNG of at most 10 KB, best 256x256, as a path relative to the provider's folder,
    /// e.g. <c>icons/polarsteps.png</c>. Required for an installed provider. A built-in service leaves it null and
    /// ships its icon as <c>wwwroot/icons/{slug}.png</c>.
    /// </summary>
    public string? IconFile { get; init; }
}
