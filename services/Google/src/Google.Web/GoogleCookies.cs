using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Multiplex.Sites.Google.Web;

/// <summary>Google's cookie-based authorization of its own web APIs (<c>*.clients6.google.com</c>), and the cookie it is computed from.</summary>
public static class GoogleCookies
{
    /// <summary>The cookie every signed-in Google page has, from which <see cref="Authorization"/> is computed.</summary>
    public const string Sapisid = "SAPISID";

    /// <summary>The value of the cookie <paramref name="name"/> in a Cookie header, or null.</summary>
    public static string? Value(string cookieHeader, string name) =>
        cookieHeader.Split(';', StringSplitOptions.TrimEntries)
            .Where(pair => pair.StartsWith(name + "=", StringComparison.Ordinal) && pair.Length > name.Length + 1)
            .Select(pair => pair[(name.Length + 1)..])
            .FirstOrDefault();

    /// <summary>
    /// The Authorization header a page on <paramref name="origin"/> sends: a hash of the time, the SAPISID cookie and the
    /// origin. Null when the header holds no such cookie, which means signed out.
    /// </summary>
    public static string? Authorization(string cookieHeader, string origin, DateTimeOffset now)
    {
        if (Value(cookieHeader, Sapisid) is not { } secret) return null;
        var time = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return $"SAPISIDHASH {time}_{Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"{time} {secret} {origin}")))}";
    }
}
