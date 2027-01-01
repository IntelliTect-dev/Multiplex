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

    /// <summary>
    /// Google's sign-in address, which then opens <paramref name="page"/>. It sends a browser that is already signed in
    /// straight on, with that site's own sign-in done. Some Google sites (Gemini, Google Recorder), opened directly in a
    /// browser that another Google service signed in, show a signed-out page instead and never ask Google (#555).
    /// </summary>
    public static Uri ThroughSignIn(string page) => new("https://accounts.google.com/ServiceLogin?hl=en&continue=" + Uri.EscapeDataString(page));

    /// <summary>Whether <paramref name="url"/> is one of Google's own sign-in pages, where a signed-out browser lands.</summary>
    public static bool IsSignInPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase)
        && (uri.AbsolutePath.StartsWith("/ServiceLogin", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.StartsWith("/signin", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.StartsWith("/v3/signin", StringComparison.OrdinalIgnoreCase));
}
