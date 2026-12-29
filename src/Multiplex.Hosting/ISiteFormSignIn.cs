using PuppeteerSharp;

namespace Multiplex.Hosting;

/// <summary>
/// A sign-in without a browser: the connect page shows a plain form (e-mail, password and, when the site asks, a code),
/// and the site's service posts it to the site over HTTPS itself. For a site whose sign-in is an ordinary web form, so
/// no browser ever runs for it, neither to sign in nor to renew the session (#406).
/// </summary>
/// <remarks>
/// It is an <see cref="ISiteSignInDefinition"/> so every service, check and registration that names a sign-in takes it
/// unchanged; the browser members have defaults here and are never called for it. What the person types passes through
/// this server on its way to the site, and the connect page says so next to any form with fields (#504).
/// </remarks>
public interface ISiteFormSignIn : ISiteSignInDefinition
{
    /// <summary>The fields the form asks for first, e.g. e-mail and password.</summary>
    IReadOnlyList<SiteFormField> Fields { get; }

    /// <summary>
    /// Signs in to the site with what the person typed, keyed by <see cref="SiteFormField.Name"/>. Never logs or returns
    /// the values. A wrong password is <see cref="SiteFormSignInResult.Failed"/>, not an exception.
    /// </summary>
    Task<SiteFormSignInResult> SignInAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct);

    /// <summary>
    /// Whether a stored session still works: true signed in, false signed out (its grants are then revoked), null when the
    /// site could not tell (blocked, timed out); nothing is changed then.
    /// </summary>
    Task<bool?> IsSessionValidAsync(string snapshotJson, CancellationToken ct);

    Uri ISiteSignInDefinition.SignInStartUrl => RefreshUrl;

    IReadOnlyCollection<string> ISiteSignInDefinition.AllowedNavigationHosts => [];

    Task<SiteAccount?> ISiteSignInDefinition.TryGetSignedInAccountAsync(IPage page, CancellationToken ct) =>
        throw new NotSupportedException($"{DisplayName} signs in with a form, not a browser.");

    Task<string> ISiteSignInDefinition.CaptureSnapshotAsync(IPage page, CancellationToken ct) =>
        throw new NotSupportedException($"{DisplayName} signs in with a form, not a browser.");

    Task<bool> ISiteSignInDefinition.IsSignedOutAsync(IPage page) =>
        throw new NotSupportedException($"{DisplayName} signs in with a form, not a browser.");
}

/// <summary>What a form field holds, which decides how the connect page shows it.</summary>
public enum SiteFormFieldKind
{
    Email,
    Password,

    /// <summary>A one-time code, e.g. a two-factor code.</summary>
    Code,
}

/// <param name="Name">The key its value is passed under.</param>
/// <param name="Label">What the page calls it, e.g. "E-mail".</param>
/// <param name="Kind">How the page shows it; only an e-mail is ever written back into the page.</param>
public sealed record SiteFormField(string Name, string Label, SiteFormFieldKind Kind);

/// <summary>How a form sign-in ended: signed in, the site wants more (a code), or refused.</summary>
public abstract record SiteFormSignInResult
{
    private SiteFormSignInResult() { }

    /// <summary>Signed in: the account and the opaque snapshot the site's service replays.</summary>
    public sealed record SignedIn(SiteAccount Account, string SnapshotJson) : SiteFormSignInResult;

    /// <summary>The site asks for more, e.g. a two-factor code: the form is shown again with <paramref name="Fields"/>.</summary>
    public sealed record NeedsMore(IReadOnlyList<SiteFormField> Fields, string Message) : SiteFormSignInResult;

    /// <summary>The site refused, in words the person can act on (never the values typed).</summary>
    public sealed record Failed(string Message) : SiteFormSignInResult;
}
