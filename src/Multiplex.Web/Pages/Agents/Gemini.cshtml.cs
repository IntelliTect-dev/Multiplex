using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Multiplex.Secrets;
using Multiplex.Server.Identity;
using Multiplex.Server.SignIn;
using Multiplex.Web.Agents;

namespace Multiplex.Web.Pages.Agents;

/// <summary>
/// Where a person signs in to Google once for Add to Gemini (#316): on Google's own page in the mirrored live browser, or
/// with a Google account another Multiplex service already uses.
/// </summary>
public class GeminiModel(DirectSignIn signIn, GeminiAccounts accounts) : PageModel
{
    private const string Self = "/agents/gemini";
    private const string Site = GeminiSignInDefinition.SiteSlug;

    public bool SignedIn { get; private set; }

    /// <summary>The Google account in use for Gemini, or null.</summary>
    public string? Account { get; private set; }

    /// <summary>Whether the address may be a work or school account's: only gmail.com's are always personal.</summary>
    public static bool MayBeWorkAccount(string email) =>
        !email.EndsWith("@gmail.com", StringComparison.OrdinalIgnoreCase) && !email.EndsWith("@googlemail.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>Other Google accounts the person can use with no new sign-in.</summary>
    public IReadOnlyList<SiteAccount> Saved { get; private set; } = [];
    public string? Message { get; private set; }
    public bool MessageIsError { get; private set; }

    public Task OnGetAsync(CancellationToken ct) => LoadAsync(ct);

    public async Task<IActionResult> OnPostStartAsync(CancellationToken ct)
    {
        if (MultiplexIdentity.PersonOf(User) is not { } person) return Forbid();
        if (signIn.Start(person.Owner, Site, Self) is { } live) return Redirect(live);
        return await ShowAsync("This server is already helping other people sign in. Try again in a minute.", true, ct);
    }

    public async Task<IActionResult> OnPostContinueAsync([FromForm] string? account, CancellationToken ct)
    {
        if (MultiplexIdentity.PersonOf(User) is not { } person) return Forbid();
        try
        {
            return await signIn.ContinueAsync(person.Owner, Site, account ?? "", ct)
                ? await ShowAsync("Signed in. Add to Gemini on the home page now adds services for you.", false, ct)
                : await ShowAsync("Google has signed that account out. Sign in to Google again.", true, ct);
        }
        catch (SiteRefreshException)
        {
            return await ShowAsync($"Gemini did not open for {account}. If it is a work or school account, use a personal one: Google does not allow custom apps on it. Else try again in a minute, or choose Sign in to Google.", true, ct);
        }
        catch (SecretVaultException ex)
        {
            return await ShowAsync(ex.Message, true, ct);
        }
    }

    public async Task<IActionResult> OnPostForgetAsync(CancellationToken ct)
    {
        if (MultiplexIdentity.PersonOf(User) is not { } person) return Forbid();
        try
        {
            await signIn.ForgetAsync(person.Owner, Site, ct);
        }
        catch (SecretVaultException ex)
        {
            return await ShowAsync(ex.Message, true, ct);
        }
        return await ShowAsync("Multiplex no longer holds a Google sign-in for Gemini.", false, ct);
    }

    private async Task<IActionResult> ShowAsync(string message, bool isError, CancellationToken ct)
    {
        (Message, MessageIsError) = (message, isError);
        await LoadAsync(ct);
        return Page();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        if (MultiplexIdentity.PersonOf(User) is not { } person) return;
        SignedIn = true;
        try
        {
            Account = await accounts.AccountAsync(person.Owner, ct);
            Saved = [.. (await signIn.SavedAccountsAsync(person.Owner, Site, ct)).Where(a => a.AccountId != Account)];
        }
        catch (SecretVaultException ex)
        {
            // The person's Bitwarden did not answer; a message already set says what just failed.
            Message ??= ex.Message;
            MessageIsError = true;
        }
    }
}
