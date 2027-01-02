using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Multiplex.Secrets;

/// <summary>
/// The names Multiplex gives its secrets in a Bitwarden Secrets Manager project (#472). The server and every module use
/// these, so a session one holder writes is the one the others read.
/// </summary>
public static partial class SecretKeys
{
    /// <summary>Where every site session is kept: <c>multiplex/sessions/{site}/{account}</c>.</summary>
    public const string SessionsPrefix = "multiplex/sessions/";

    /// <summary>
    /// Where a person's sign-in to an assistant is kept, e.g. <c>multiplex/agents/chatgpt</c> (#550). It is apart from
    /// <see cref="SessionsPrefix"/>, so no module takes it for a site's session.
    /// </summary>
    public static string Agent(string agent) => "multiplex/agents/" + CheckSite(agent);

    /// <summary>
    /// Where the keys of the person's own API app for a site are kept, e.g. <c>multiplex/apps/trakt</c> (#550): what a
    /// module needs, besides the session, to renew it on another of the person's machines.
    /// </summary>
    public static string App(string site) => "multiplex/apps/" + CheckSite(site);

    /// <summary>
    /// Where a secret of the server itself is kept, e.g. <c>multiplex/server/pushover/PUSHOVER_APP_TOKEN</c> (#567):
    /// <paramref name="set"/> is the host's file it belongs to, <paramref name="name"/> its name there.
    /// </summary>
    public static string Server(string set, string name) => IsServerKey(set, name) ? $"multiplex/server/{set}/{name}"
        : throw new ArgumentException("Invalid set or name of a server secret.");

    /// <summary>Whether <see cref="Server"/> takes this set and name.</summary>
    public static bool IsServerKey(string set, string name) => ServerSet().IsMatch(set) && ServerName().IsMatch(name);

    /// <summary>
    /// The account part of a session a PowerShell module signed in to on its own, when it does not know the site's
    /// account id. The server never reads it; every module on the person's machines does.
    /// </summary>
    public const string LocalAccount = "local";

    /// <summary>
    /// The key of one site account's session. The account id is hashed (SHA-256, lower-case hex), the same name the
    /// server gives the account's session file, so the key never shows an email address or a site's account number.
    /// </summary>
    public static string Session(string site, string accountId)
    {
        ArgumentException.ThrowIfNullOrEmpty(accountId);
        return SessionForHash(site, HashOf(accountId));
    }

    /// <summary>The key of a session whose account part is already a hash (<see cref="HashOf"/>) or <see cref="LocalAccount"/>.</summary>
    public static string SessionForHash(string site, string accountHash)
    {
        if (!AccountPart().IsMatch(accountHash)) throw new ArgumentException("Invalid account hash.", nameof(accountHash));
        return SessionPrefix(site) + accountHash;
    }

    /// <summary>The prefix of every session of one site.</summary>
    public static string SessionPrefix(string site) => SessionsPrefix + CheckSite(site) + "/";

    /// <summary>The SHA-256 of an account id, lower-case hex.</summary>
    public static string HashOf(string accountId) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(accountId)));

    /// <summary>
    /// The site and account hash a session key names, or null for any other key (including a module's
    /// <see cref="LocalAccount"/> session, which belongs to no server account).
    /// </summary>
    public static (string Site, string AccountHash)? ParseServerSession(string key)
    {
        var match = ServerSessionKey().Match(key);
        return match.Success ? (match.Groups[1].Value, match.Groups[2].Value) : null;
    }

    private static string CheckSite(string site) =>
        site is not null && SitePart().IsMatch(site) ? site.ToLowerInvariant()
            : throw new ArgumentException("Invalid site slug.", nameof(site));

    [GeneratedRegex("^[A-Za-z0-9-]{1,40}$")]
    private static partial Regex SitePart();

    [GeneratedRegex(@"^[a-z0-9-]{1,40}\z")]
    private static partial Regex ServerSet();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,99}\z")]
    private static partial Regex ServerName();

    [GeneratedRegex("^(?:[0-9a-f]{64}|local)$")]
    private static partial Regex AccountPart();

    [GeneratedRegex("^multiplex/sessions/([a-z0-9-]{1,40})/([0-9a-f]{64})$")]
    private static partial Regex ServerSessionKey();
}
