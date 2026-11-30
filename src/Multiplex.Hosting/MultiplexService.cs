namespace Multiplex.Hosting;

/// <summary>One service a provider adds: an MCP server for one website at <c>/{slug}/mcp</c>.</summary>
/// <param name="Slug">Lower-case letters, digits and hyphens, e.g. <c>polarsteps</c>; also its OAuth scope.</param>
/// <param name="DisplayName">The website's name as people know it, e.g. "Polarsteps".</param>
/// <param name="WebsiteUrl">The https address of the website it wraps, which it names in its <c>serverInfo</c>.</param>
public sealed record MultiplexService(string Slug, string DisplayName, string WebsiteUrl)
{
    /// <summary>
    /// True (the default) when its tools act on a person's site account: connecting it signs in to the site with
    /// <see cref="SignIn"/>. False for a service that acts for no one, where connecting it is a consent page.
    /// </summary>
    public bool NeedsSiteAccount { get; init; } = true;

    /// <summary>
    /// Its <see cref="ISiteSignInDefinition"/> type, resolved from DI, so it may take configuration. Required when
    /// <see cref="NeedsSiteAccount"/>; none otherwise.
    /// </summary>
    public Type? SignIn { get; init; }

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
