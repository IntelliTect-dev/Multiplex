namespace Multiplex.Server.Auth;

/// <summary>
/// Settings for the OAuth authorization server and MCP resource protection, bound from the
/// <c>Multiplex</c> configuration section (e.g. <c>Multiplex:PublicBaseUrl</c>,
/// <c>Multiplex:DataPath</c>, <c>Multiplex:Auth:TokenPermitLimit</c>).
/// </summary>
public sealed class MultiplexAuthOptions
{
    /// <summary>
    /// The public origin clients reach this server at, e.g. <c>https://pc.tailnet.ts.net</c>. It is the
    /// OAuth issuer and the prefix of every protected resource URL; never derived from a request.
    /// </summary>
    public string? PublicBaseUrl { get; set; }

    /// <summary>Folder for the encrypted stores and the Data Protection key ring (in <c>keys</c>).
    /// Defaults to <c>%LOCALAPPDATA%\Multiplex\data</c>.</summary>
    public string? DataPath { get; set; }

    public AuthLimits Auth { get; set; } = new();

    public string ResolveDataPath() =>
        string.IsNullOrWhiteSpace(DataPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Multiplex", "data")
            : DataPath;
}

/// <summary>Lifetimes and per-IP rate limits (<c>Multiplex:Auth:*</c>).</summary>
public sealed class AuthLimits
{
    public int RegisterPermitLimit { get; set; } = 20;
    public TimeSpan RegisterWindow { get; set; } = TimeSpan.FromHours(1);

    public int TokenPermitLimit { get; set; } = 60;
    public TimeSpan TokenWindow { get; set; } = TimeSpan.FromMinutes(1);

    public int AuthorizePermitLimit { get; set; } = 60;
    public TimeSpan AuthorizeWindow { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a connector's refresh token lasts (<c>Multiplex:Auth:RefreshTokenLifetime</c>, a TimeSpan such
    /// as <c>90.00:00:00</c>). Every refresh rotates the token and starts this again, so it is how long a
    /// connector may go unused before it has to reconnect.
    /// </summary>
    public TimeSpan RefreshTokenLifetime { get; set; } = TimeSpan.FromDays(90);
}

/// <summary>The slugs whose <c>/{slug}/mcp</c> endpoint requires a bearer token; filled by
/// <see cref="MultiplexAuthBuilder.RequireAuthFor"/>.</summary>
public sealed class AuthenticatedEndpointOptions
{
    internal List<Registration> Endpoints { get; } = [];

    /// <summary>One <see cref="MultiplexAuthBuilder.RequireAuthFor"/> call, as given.</summary>
    internal sealed record Registration(
        string Slug, string DisplayName, bool NeedsSiteAccount, string? WebsiteUrl, ServiceStage Stage, string? Warning,
        bool UsesOtherSites = false, bool SiteAccountOptional = false);
}

/// <summary>Fixed protocol lifetimes (not configurable: clients depend on them being short).</summary>
internal static class AuthLifetimes
{
    public static readonly TimeSpan PendingAuthorization = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan AuthorizationCode = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan AccessToken = TimeSpan.FromHours(1);
    public static readonly TimeSpan UnusedClient = TimeSpan.FromDays(90);

    /// <summary>How long a connection is remembered after its sign-in ran out or was revoked, so the home page can ask for a new sign-in (#506).</summary>
    public static readonly TimeSpan EndedConnection = TimeSpan.FromDays(90);

    /// <summary>A tool call that went like the one before is saved at most this often per connection, so busy agents don't rewrite the store.</summary>
    public static readonly TimeSpan CallNoteGranularity = TimeSpan.FromMinutes(5);

    /// <summary>Last-used stamps are written at most this often per client, so busy clients don't rewrite the store.</summary>
    public static readonly TimeSpan ClientTouchGranularity = TimeSpan.FromHours(1);
}

/// <summary>
/// Global caps on what callers who have not signed in can make the server store. When one is reached,
/// new entries are refused until old ones expire. Nothing that exists is evicted, except a registered client that was
/// never used: the oldest one makes room for a new registration, so strangers cannot block connecting (#577).
/// Sized so the whole store, rewritten on each change, stays a few megabytes at worst (a registration is at most 16 KB,
/// a pending authorization at most about 10 KB) while far exceeding what one person's clients need.
/// </summary>
internal static class AuthCapacity
{
    /// <summary>Registered clients, kept until unused for <see cref="AuthLifetimes.UnusedClient"/>.</summary>
    public const int RegisteredClients = 200;

    /// <summary>Pending authorizations, kept until 10 minutes after they expire.</summary>
    public const int PendingAuthorizations = 100;

    /// <summary>
    /// Pending authorizations one caller may hold (keyed as the rate limits are, IPv6 by /64), so a single
    /// address cannot take every slot and block sign-ins for everyone else.
    /// </summary>
    public const int PendingAuthorizationsPerCaller = 10;
}
