using Multiplex.Sites.Pushover;

namespace Multiplex.Web.Services.Pushover;

/// <summary>
/// Pushover's sign-in as a form on the connect page (#406): the e-mail and password go to pushover.net's own sign-in
/// over HTTPS, then its two-factor code when the account has one. No browser. The stored session is the site's cookies;
/// the password is never kept. When Pushover ends the session, the person signs in again.
/// </summary>
public sealed class PushoverSignInDefinition(PushoverClient client) : ISiteFormSignIn
{
    internal const string EmailField = "email";
    internal const string PasswordField = "password";
    internal const string CodeField = "code";

    private static readonly SiteFormField Email = new(EmailField, "Pushover e-mail address", SiteFormFieldKind.Email);
    private static readonly SiteFormField Password = new(PasswordField, "Pushover password", SiteFormFieldKind.Password);
    private static readonly SiteFormField Code = new(CodeField, "Two-factor code", SiteFormFieldKind.Code);

    public string Slug => PushoverServiceRegistration.Slug;

    public string DisplayName => "Pushover";

    public Uri RefreshUrl => PushoverClient.DefaultBaseAddress;

    public string? SignInHint => "Sign in with your pushover.net account. Signing in with Google or another provider is not supported here.";

    public IReadOnlyList<SiteFormField> Fields { get; } = [Email, Password];

    public async Task<SiteFormSignInResult> SignInAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct)
    {
        var email = values.GetValueOrDefault(EmailField) ?? "";
        var password = values.GetValueOrDefault(PasswordField) ?? "";
        var code = values.GetValueOrDefault(CodeField);
        var result = await client.SignInAsync(email, password, code, ct).ConfigureAwait(false);
        return result switch
        {
            PushoverSignInResult.SignedIn s => new SiteFormSignInResult.SignedIn(
                new SiteAccount(Slug, s.Session.AccountId, [s.Session.Email], s.Session.Email), s.Session.ToJson()),
            PushoverSignInResult.NeedsTwoFactorCode n => new SiteFormSignInResult.NeedsMore(
                [Email, Password, Code], n.Message + " Enter the password again too: it is never kept."),
            PushoverSignInResult.Failed f => new SiteFormSignInResult.Failed(f.Message),
            _ => new SiteFormSignInResult.Failed("The sign-in did not work. Try again."),
        };
    }

    public async Task<bool?> IsSessionValidAsync(string snapshotJson, CancellationToken ct) =>
        PushoverSession.FromJson(snapshotJson) is { } session
            ? await client.IsSessionValidAsync(session, ct).ConfigureAwait(false)
            : null;
}
