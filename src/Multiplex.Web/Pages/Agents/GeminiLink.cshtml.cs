using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Multiplex.Agents.Gemini;
using Multiplex.Secrets;
using Multiplex.Server.Auth;
using Multiplex.Server.Identity;
using Multiplex.Web.Agents;

namespace Multiplex.Web.Pages.Agents;

/// <summary>
/// Google's own notice about linking a service to Gemini, shown to the person before anything is linked (#316). Only their
/// "Agree and continue" here is passed on to Google as their agreement; they then sign in to the service.
/// </summary>
public class GeminiLinkModel(GeminiPendingLinks pending, GeminiAccounts accounts, AuthenticatedEndpoints endpoints) : PageModel
{
    /// <summary>The label of Google's own button.</summary>
    public const string AgreeLabel = "Agree and continue";

    public GeminiPendingLink? Pending { get; private set; }
    public string? Name { get; private set; }
    public string? Message { get; private set; }
    public bool Cancelled { get; private set; }

    public async Task<IActionResult> OnGetAsync(string? id, CancellationToken ct)
    {
        if (MultiplexIdentity.PersonOf(User) is not { } person) return Forbid();
        await LoadAsync(person.Owner, id, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostAgreeAsync(string? id, CancellationToken ct)
    {
        if (MultiplexIdentity.PersonOf(User) is not { } person) return Forbid();
        await LoadAsync(person.Owner, id, ct);
        if (Pending is not { } link) return Page();
        try
        {
            await accounts.RunAsync(person.Owner, async client =>
            {
                await client.AgreeAsync(link.Link, ct);
                return true;
            }, null, ct, onlyAs: link.Account);
            await pending.AgreedAsync(person.Owner, link.Id, ct);
        }
        catch (GeminiException ex)
        {
            Message = GeminiConnectorEndpoints.MessageOf(ex.Failure);
            return Page();
        }
        catch (SecretVaultException ex)
        {
            Message = ex.Message;
            return Page();
        }
        // Checked when the link was started: this Multiplex's own sign-in page.
        return Redirect(link.Link.AuthorizeUrl);
    }

    public async Task<IActionResult> OnPostCancelAsync(string? id, CancellationToken ct)
    {
        if (MultiplexIdentity.PersonOf(User) is not { } person) return Forbid();
        await pending.RemoveAsync(person.Owner, id ?? "", ct);
        (Cancelled, Message) = (true, "Nothing was added to Gemini. You can close this tab.");
        return Page();
    }

    private async Task LoadAsync(string owner, string? id, CancellationToken ct)
    {
        Pending = await pending.FindAsync(owner, id, ct);
        if (Pending is null)
        {
            Message = "Google keeps this open for only about 8 minutes, and this one is over. Click Add to Gemini again.";
            return;
        }
        Name = endpoints.All.FirstOrDefault(s => s.Slug == Pending.Slug) is { } service ? IndexModel.ConnectorName(service) : Pending.Slug;
    }
}
