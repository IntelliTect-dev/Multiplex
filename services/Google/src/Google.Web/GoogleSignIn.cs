namespace Multiplex.Sites.Google.Web;

/// <summary>
/// What every Google service's sign-in in Multiplex shares (#439). One Google sign-in covers every Google service, as in a
/// browser: a service's sign-in names <see cref="Group"/> as its sign-in group, so it uses the person's one Google browser
/// profile per account, and a person signed in on one Google service is offered "Continue as" that account on the others.
/// </summary>
public static class GoogleSignIn
{
    /// <summary>
    /// The sign-in group of every Google service. A service in it must name each account by <see cref="AccountId"/>, so
    /// the same Google account is the same account on every service.
    /// </summary>
    public const string Group = "google";

    /// <summary>How every Google service names a Google account: its email, trimmed and lower case.</summary>
    public static string AccountId(string email)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        return email.Trim().ToLowerInvariant();
    }

    /// <summary>Whether <paramref name="url"/> is one of Google's own sign-in pages, where a signed-out browser lands.</summary>
    public static bool IsSignInPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase)
        && (uri.AbsolutePath.StartsWith("/ServiceLogin", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.StartsWith("/signin", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.StartsWith("/v3/signin", StringComparison.OrdinalIgnoreCase));
}
