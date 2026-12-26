using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Multiplex.Agents.ChatGpt;
using Multiplex.Secrets;
using Multiplex.Server.Identity;
using Multiplex.Web.Agents;

namespace Multiplex.Web.Pages.Agents;

/// <summary>
/// Where a person connects their ChatGPT account once (#316): they sign in to ChatGPT in their own browser and paste
/// what <see cref="ChatGptSession.SessionPage"/> shows. Multiplex never signs in to ChatGPT itself, so it never meets
/// ChatGPT's bot checks. Only the access token, account id and expiry are kept, encrypted per person.
/// </summary>
public class ChatGptModel(ChatGptSessions sessions) : PageModel
{
    public bool SignedIn { get; private set; }
    public ChatGptSession? Session { get; private set; }
    public string? Message { get; private set; }
    public bool MessageIsError { get; private set; }

    public async Task OnGetAsync(CancellationToken ct) => await LoadAsync(ct);

    public async Task<IActionResult> OnPostAsync([FromForm] string? session, CancellationToken ct)
    {
        if (MultiplexIdentity.PersonOf(User) is not { } person) return Forbid();
        try
        {
            var existing = await sessions.GetAsync(person.Owner, ct);
            await sessions.SetAsync(person.Owner, ChatGptSession.Parse(session ?? "", existing?.DeviceId), ct);
            Message = "ChatGPT is connected. Add to ChatGPT on the home page now adds services for you.";
        }
        catch (Exception ex) when (ex is FormatException or SecretVaultException)
        {
            Message = ex.Message;
            MessageIsError = true;
        }
        await LoadAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostForgetAsync(CancellationToken ct)
    {
        if (MultiplexIdentity.PersonOf(User) is not { } person) return Forbid();
        try
        {
            await sessions.RemoveAsync(person.Owner);
            Message = "Multiplex no longer holds your ChatGPT sign-in.";
        }
        catch (SecretVaultException ex)
        {
            Message = ex.Message;
            MessageIsError = true;
        }
        await LoadAsync(ct);
        return Page();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var person = MultiplexIdentity.PersonOf(User);
        SignedIn = person is not null;
        try
        {
            Session = person is null ? null : await sessions.GetAsync(person.Owner, ct);
        }
        catch (SecretVaultException ex)
        {
            // The person's Bitwarden did not answer (#550); a message already set says what just failed.
            Message ??= ex.Message;
            MessageIsError = true;
        }
    }
}
