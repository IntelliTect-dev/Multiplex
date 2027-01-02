using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Multiplex.Server.Identity;
using Multiplex.Server.SignIn;
using Multiplex.Web.Jobs;
using Multiplex.Web.Services.GoogleTakeout;
using Multiplex.Web.Services.TripIt;

namespace Multiplex.Web.Pages;

/// <summary>Where a person turns their hourly TripIt job (#568) on or off, and sees how its last run went.</summary>
public class TripItJobModel(TripItMisfiledJobStore store, SiteAccountIndex accounts, IServiceProvider services) : PageModel
{
    public bool SignedIn { get; private set; }

    /// <summary>The person's job; null when it is off.</summary>
    public TripItMisfiledJobState? Job { get; private set; }

    /// <summary>The TripIt accounts the person has connected.</summary>
    public IReadOnlyList<SiteAccount> Accounts { get; private set; } = [];

    /// <summary>Whether the server can tell its owner's phone; the job does not run without it.</summary>
    public bool CanNotify => services.GetService<OwnerNotice>()?.IsSetUp == true;

    /// <summary>Whether the server has the services the job is made of: TripIt, and Google Takeout, whose phone notice it uses.</summary>
    public bool IsServed => services.GetService<OwnerNotice>() is not null && services.GetService<TripItToolContext>() is not null;

    public Task OnGetAsync(CancellationToken ct) => LoadAsync(ct);

    public async Task<IActionResult> OnPostOnAsync([FromForm] string? account, CancellationToken ct)
    {
        if (MultiplexIdentity.PersonOf(User) is not { } person) return Forbid();
        // Only an account this person connected, and its job starts fresh.
        if (account is null || await accounts.FindAsync(person.Owner, TripItAccountSessions.Site, account, ct) is null) return NotFound();
        await store.UpdateAsync(person.Owner, s => s?.Account == account ? s : new TripItMisfiledJobState(account), ct);
        return Redirect(TripItMisfiledJob.Path);
    }

    public async Task<IActionResult> OnPostOffAsync(CancellationToken ct)
    {
        if (MultiplexIdentity.PersonOf(User) is not { } person) return Forbid();
        await store.UpdateAsync(person.Owner, _ => null, ct);
        return Redirect(TripItMisfiledJob.Path);
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        if (MultiplexIdentity.PersonOf(User) is not { } person) return;
        SignedIn = true;
        Job = await store.GetAsync(person.Owner, ct);
        Accounts = await accounts.ListAsync(person.Owner, TripItAccountSessions.Site, ct);
    }

    /// <summary>What an account is called on its button.</summary>
    public static string NameOf(SiteAccount account) => account.Emails.FirstOrDefault() ?? account.DisplayName;
}
