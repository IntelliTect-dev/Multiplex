using Microsoft.AspNetCore.Antiforgery;
using Multiplex.Secrets;
using Multiplex.Server.Auth;
using Multiplex.Server.Sites;

namespace Multiplex.Server.SignIn;

/// <summary>
/// The connect pages, reached from <c>/oauth/authorize</c> as <c>/connect/{slug}?p={pendingId}</c>, after the
/// person signed in to Multiplex there. Each pending authorization is one connection being added by that
/// person, and only they may go on with it. For a service that acts on a site account: "Continue as" one of
/// that person's own saved accounts, re-checked before it is used (#259), or a live sign-in to the site; then
/// back to the client with a code bound to that account. Another person's saved accounts are never offered
/// or accepted (#52). For a service that uses no site account: one "Allow" and back to the client. For a service
/// that uses other services' sites (<see cref="MultiplexService.UsesSites"/>, #367): its page lists those sites, each
/// signed in to on that site's own connect page, reached with the same pending authorization and returning here; its
/// "Allow" needs a session on every one. A person may also sign in to a service's site with no connection being added
/// (<see cref="DirectSignIn.PathFor"/>, #580), and then returns to the home page.
/// </summary>
public static class ConnectEndpoints
{
    public static IEndpointRouteBuilder MapConnectPages(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/connect/{slug}").AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context);
            }
            catch (SecretVaultException ex) when (!context.HttpContext.Response.HasStarted)
            {
                // The person's sessions are in their Bitwarden, which did not answer (#476). The message is written for them.
                Logger(context.HttpContext).LogWarning("A connect page could not use the person's Bitwarden.");
                await WriteHtmlAsync(context.HttpContext, 502, nonce => ConnectHtml.Message(nonce, "Bitwarden did not answer",
                    ex.Message + " Your saved sign-ins are kept there. Try again in a minute, or check the link on the Bitwarden page.",
                    BitwardenEndpoints.Path, "Bitwarden settings"));
                return Results.Empty;
            }
        });
        group.MapGet("", ShowAsync);
        group.MapPost("/start", StartAsync);
        group.MapPost("/continue", ContinueAsync);
        group.MapPost("/form", FormAsync);
        group.MapPost("/allow", AllowAsync);
        group.MapGet("/live", LiveAsync);
        group.MapGet("/done", DoneAsync);
        group.MapPost("/cancel", CancelAsync);
        return endpoints;
    }

    // ---------------------------------------------------------------- GET /connect/{slug}?p=

    private static async Task ShowAsync(HttpContext context, string slug, string? p)
    {
        // A sign-in link made before a service moved leads to its page at the new slug (#589).
        if (p == DirectSignIn.Anyone && context.RequestServices.GetServices<SiteDataMove>()
                .FirstOrDefault(m => string.Equals(m.FromSlug, slug, StringComparison.OrdinalIgnoreCase)) is { } move)
        {
            context.Response.Redirect(DirectSignIn.PathFor(move.ToSlug));
            return;
        }
        if (await ResolveAsync(context, slug, p) is not ({ } pending, var site, { } person)) return;
        // A Beta service warns here, before the one button that goes on (#172). Every later page of the connection
        // (the live sign-in, a check that the person is human) is reached only through this one.
        var notice = StageNoticeOf(context, pending, site);
        if (site is null && UsedBy(context, pending) is { Count: > 0 })
        {
            var used = await UsedSitesAsync(context, pending, person.Owner);
            await WriteHtmlAsync(context, 200, nonce => ConnectHtml.UsedSites(nonce, pending, person.Email, Token(context), used, notice));
            return;
        }
        if (site is null && CombinedAt(context, pending.Site) is { } combined)
        {
            var on = (await combined.ServicesAsync(person.Owner, context.RequestAborted)).Where(s => s.On).Select(s => s.Service).ToList();
            await WriteHtmlAsync(context, 200, nonce => ConnectHtml.CombinedConsent(nonce, pending, person.Email, Token(context), on, notice));
            return;
        }
        var saved = site is null ? [] : await SavedAccountsAsync(context.RequestServices, person.Owner, site, context.RequestAborted);
        await WriteHtmlAsync(context, 200, nonce => site is null
            ? ConnectHtml.Consent(nonce, pending, person.Email, Token(context), notice)
            : site is ISiteFormSignIn form
                ? ConnectHtml.FormSignIn(nonce, form, pending, person.Email, Token(context), saved, form.Fields, stageNotice: notice, inBitwarden: InBitwarden(context, person))
                : ConnectHtml.SignIn(nonce, site, pending, person.Email, Token(context), saved, notice, InBitwarden(context, person),
                    IsOptional(context, site)));
    }

    // ---------------------------------------------------------------- POST /connect/{slug}/start?p=

    private static async Task StartAsync(HttpContext context, string slug, string? p)
    {
        // "Start again" on a sign-in a page of this server started (DirectSignIn): that page starts it, not a client's authorization.
        // A served service's own direct sign-in starts here instead, below.
        if (DirectSignIn.IsDirect(p) && context.RequestServices.GetRequiredService<ServedServices>().Find(slug) is null
            && context.RequestServices.GetRequiredService<LiveSignInRegistry>().FindForPending(p!) is { ReturnTo: { } page } ended
            && ended.Owner == PersonOf(context)?.Owner)
        {
            SeeOther(context, page);
            return;
        }
        if (await ResolveAsync(context, slug, p) is not ({ } pending, var site, { } person)) return;
        if (!await ValidAntiforgeryAsync(context)) return;
        if (site is null)
        {
            await WriteHtmlAsync(context, 404, nonce => ConnectHtml.Message(nonce, "Not found", "This service has no sign-in to start."));
            return;
        }
        if (site is ISiteFormSignIn)
        {
            // No browser to start: the form is on the connect page itself.
            SeeOther(context, $"/connect/{site.Slug}?p={Uri.EscapeDataString(pending.Id)}");
            return;
        }
        await StartLiveAsync(context, site, pending, person.Owner);
    }

    // ---------------------------------------------------------------- POST /connect/{slug}/form?p=

    /// <summary>
    /// A form sign-in (#406): the fields the person typed go to the site's own sign-in over HTTPS, with no browser.
    /// Signed in, the session is kept for the person and account and the connection is bound to it. The site asks for
    /// more (a code) or refuses: the form again, with what it said. No value typed is ever logged.
    /// </summary>
    private static async Task FormAsync(HttpContext context, string slug, string? p)
    {
        if (await ResolveAsync(context, slug, p) is not ({ } pending, var site, { } person)) return;
        if (!await ValidAntiforgeryAsync(context)) return;
        if (site is not ISiteFormSignIn form)
        {
            await WriteHtmlAsync(context, 404, nonce => ConnectHtml.Message(nonce, "Not found", "This service has no sign-in form."));
            return;
        }

        var services = context.RequestServices;
        var ct = context.RequestAborted;
        var posted = await context.Request.ReadFormAsync(ct);
        var antiforgeryField = services.GetRequiredService<IAntiforgery>().GetTokens(context).FormFieldName;
        var values = posted.Where(f => f.Key != antiforgeryField)
            .ToDictionary(f => f.Key, f => f.Value.ToString(), StringComparer.Ordinal);
        var notice = StageNoticeOf(context, pending, site);

        SiteFormSignInResult result;
        try
        {
            result = await form.SignInAsync(values, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The type only: a message could carry what was typed.
            Logger(context).LogWarning("The {Site} sign-in form failed ({Error}).", site.Slug, ex.GetType().Name);
            result = new SiteFormSignInResult.Failed($"{form.DisplayName} could not be reached just now. Try again in a minute.");
        }

        switch (result)
        {
            case SiteFormSignInResult.SignedIn signedIn:
                if (!string.Equals(signedIn.Account.Site, site.Slug, StringComparison.OrdinalIgnoreCase))
                {
                    Logger(context).LogWarning("The {Site} sign-in form returned an account for another site.", site.Slug);
                    await WriteHtmlAsync(context, 500, nonce => ConnectHtml.Message(nonce, "Sign-in failed", "The sign-in did not work. Go back and try again."));
                    return;
                }
                await services.GetRequiredService<SiteSessionStore>().SetAsync(person.Owner, site.Slug, signedIn.Account.AccountId, signedIn.SnapshotJson, ct);
                await services.GetRequiredService<SiteAccountIndex>().UpsertAsync(person.Owner, signedIn.Account, ct);
                if (await FinishAsync(context, pending, person, site, signedIn.Account) is not { } redirect) return;
                Logger(context).LogInformation("Connect for {Site} completed after a form sign-in.", site.Slug);
                SeeOther(context, redirect);
                return;
            case SiteFormSignInResult.NeedsMore more:
                await ShowFormAsync(context, form, pending, person, more.Fields, more.Message, values, notice);
                return;
            case SiteFormSignInResult.Failed failed:
                await ShowFormAsync(context, form, pending, person, form.Fields, failed.Message, values, notice);
                return;
        }
    }

    /// <summary>Whether the person's sessions go to their own Bitwarden Secrets Manager project (#472).</summary>
    private static bool InBitwarden(HttpContext context, Identity.MultiplexPerson person) =>
        context.RequestServices.GetRequiredService<BitwardenLinks>().IsLinked(person.Owner);

    /// <summary>The Beta warning of the service whose page is shown: the site's own, also when another service uses it.</summary>
    private static string? StageNoticeOf(HttpContext context, PendingAuthorization pending, ISiteSignInDefinition? site) =>
        context.RequestServices.GetRequiredService<AuthenticatedEndpoints>().FindBySlug(site?.Slug ?? pending.Site)?.StageNotice;

    private static async Task ShowFormAsync(HttpContext context, ISiteFormSignIn form, PendingAuthorization pending, Identity.MultiplexPerson person,
        IReadOnlyList<SiteFormField> fields, string message, IReadOnlyDictionary<string, string> values, string? notice)
    {
        var saved = await SavedAccountsAsync(context.RequestServices, person.Owner, form, context.RequestAborted);
        await WriteHtmlAsync(context, 200, nonce =>
            ConnectHtml.FormSignIn(nonce, form, pending, person.Email, Token(context), saved, fields, message, values, notice, InBitwarden(context, person)));
    }

    // ---------------------------------------------------------------- POST /connect/{slug}/continue?p=

    /// <summary>
    /// "Continue as" one of the person's own saved accounts: the account must be one this person holds a usable
    /// session for, and the session is re-checked on the site before the connection is bound to it. Signed out, or
    /// a check that cannot tell: a live sign-in instead.
    /// </summary>
    private static async Task ContinueAsync(HttpContext context, string slug, string? p)
    {
        if (await ResolveAsync(context, slug, p) is not ({ } pending, var site, { } person)) return;
        if (!await ValidAntiforgeryAsync(context)) return;
        if (site is null)
        {
            await WriteHtmlAsync(context, 404, nonce => ConnectHtml.Message(nonce, "Not found", "This service has no saved accounts."));
            return;
        }

        var services = context.RequestServices;
        var ct = context.RequestAborted;
        var logger = Logger(context);
        var accountId = (await context.Request.ReadFormAsync(ct))["account"].ToString();
        var account = (await SavedAccountsAsync(services, person.Owner, site, ct)).FirstOrDefault(a => a.AccountId == accountId);
        if (account is null)
        {
            logger.LogWarning("Continue refused for {Site}: the person holds no saved session for that account.", site.Slug);
            await WriteHtmlAsync(context, 403, nonce => ConnectHtml.Message(nonce, "Account not found",
                $"You have no saved {site.DisplayName} session for that account. Go back and sign in.",
                $"/connect/{site.Slug}?p={Uri.EscapeDataString(pending.Id)}", "Back"));
            return;
        }

        string? snapshot;
        try
        {
            snapshot = await services.GetRequiredService<ISiteSessionRefresher>().RefreshAsync(person.Owner, site.Slug, account.AccountId,
                SiteCaptureKind.ContinueAs, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Nothing was touched: the saved session may still be good, it just could not be confirmed now.
            logger.LogWarning("Could not confirm the saved {Site} session ({Error}); falling back to a sign-in.", site.Slug, ex.GetType().Name);
            if (site is ISiteFormSignIn unconfirmedForm)
            {
                await ShowFormAsync(context, unconfirmedForm, pending, person, unconfirmedForm.Fields,
                    $"Could not confirm your saved {site.DisplayName} session just now. Please sign in.", new Dictionary<string, string>(), StageNoticeOf(context, pending, site));
                return;
            }
            await StartLiveAsync(context, site, pending, person.Owner, LiveNotice.NotConfirmed);
            return;
        }

        if (snapshot is null)
        {
            if (site is ISiteFormSignIn signedOutForm)
            {
                await ShowFormAsync(context, signedOutForm, pending, person, signedOutForm.Fields,
                    $"Your saved {site.DisplayName} session has ended. Please sign in again.", new Dictionary<string, string>(), StageNoticeOf(context, pending, site));
                return;
            }
            await StartLiveAsync(context, site, pending, person.Owner, LiveNotice.SignedOut);
            return;
        }

        if (await FinishAsync(context, pending, person, site, account) is not { } redirect) return;
        // A live sign-in started earlier for this connection ("different account", then Back) is no longer needed.
        if (services.GetRequiredService<LiveSignInRegistry>().FindForPending(pending.Id) is { } running)
            await running.CancelAsync(null);
        logger.LogInformation("Connect for {Site} completed with a saved session.", site.Slug);
        SeeOther(context, redirect);
    }

    // ---------------------------------------------------------------- POST /connect/{slug}/allow?p=

    private static async Task AllowAsync(HttpContext context, string slug, string? p)
    {
        if (await ResolveAsync(context, slug, p) is not ({ } pending, var site, { } person)) return;
        if (!await ValidAntiforgeryAsync(context)) return;
        if (site is not null && !WorksWithoutSignIn(context, pending, site))
        {
            // A service that acts on a site account is connected only by signing in to the site.
            await WriteHtmlAsync(context, 400, nonce => ConnectHtml.Message(nonce, "Sign in first",
                $"Connecting {site.DisplayName} needs a sign-in to {site.DisplayName}.", $"/connect/{site.Slug}?p={Uri.EscapeDataString(pending.Id)}", "Back"));
            return;
        }

        // A service that uses other sites (#367) is of no use without them, so each needs its sign-in first.
        var missing = (await UsedSitesAsync(context, pending, person.Owner)).Where(u => u.Accounts.Count == 0).Select(u => u.DisplayName).ToList();
        if (missing.Count > 0)
        {
            await WriteHtmlAsync(context, 400, nonce => ConnectHtml.Message(nonce, "Sign in first",
                $"Connecting {pending.ServiceName} needs a sign-in to {string.Join(", ", missing)}.", ConnectPathOf(pending), "Back"));
            return;
        }

        if (await FinishAsync(context, pending, person, site: null, account: null) is not { } redirect) return;
        Logger(context).LogInformation("Connect for {Site} completed after consent.", pending.Site);
        SeeOther(context, redirect);
    }

    /// <summary>
    /// Where the person goes once signed in to <paramref name="site"/> (or, with none, once they allowed the service):
    /// back to the client with a code, or, when the site is one another service uses, back to that service's connect page
    /// with the authorization still open. Writes the page and returns null when the authorization is over.
    /// </summary>
    private static async Task<string?> FinishAsync(HttpContext context, PendingAuthorization pending, Identity.MultiplexPerson person,
        ISiteSignInDefinition? site, SiteAccount? account)
    {
        if (ReturnToOf(pending, site) is { } back)
        {
            if (DirectSignIn.IsDirect(pending.Id) && account is not null) await ChooseAsync(context, person.Owner, account);
            return back;
        }
        try
        {
            return LocationOf(await context.RequestServices.GetRequiredService<IAuthorizationCompleter>()
                .CompleteAsync(pending.Id, person.Owner, account, context.RequestAborted));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            Logger(context).LogWarning("Could not complete the connection to {Site}: {Error}", pending.Site, ex.GetType().Name);
            await LinkExpiredAsync(context);
            return null;
        }
    }

    // ---------------------------------------------------------------- GET /connect/{slug}/live?a=  (page or WebSocket)

    private static async Task LiveAsync(HttpContext context, string slug, string? a, string? n)
    {
        if (await FindAttemptAsync(context, slug, a) is not { } attempt) return;

        if (context.WebSockets.IsWebSocketRequest)
        {
            if (!SameOrigin(context))
            {
                // Logged loudly: behind a tunnel that rewrites Host this would otherwise look like an endless "Reconnecting…".
                Logger(context).LogWarning(
                    "Refused the live sign-in WebSocket: Origin {Origin} matches neither Host {Host}, X-Forwarded-Host nor Multiplex:PublicBaseUrl.",
                    context.Request.Headers.Origin.ToString(), context.Request.Host.Value);
                context.Response.StatusCode = 403;
                return;
            }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await attempt.ServeClientAsync(socket, context.RequestAborted);
            return;
        }

        var notice = n switch
        {
            LiveNotice.SignedOut => $"Your saved {attempt.Definition.DisplayName} session has ended. Please sign in again.",
            LiveNotice.NotConfirmed => $"Could not confirm your saved {attempt.Definition.DisplayName} session just now. Please sign in.",
            _ => null,
        };
        await WriteHtmlAsync(context, 200, nonce => ConnectHtml.Live(nonce, attempt, Token(context), notice));
    }

    // ---------------------------------------------------------------- GET /connect/{slug}/done?a=

    private static async Task DoneAsync(HttpContext context, string slug, string? a)
    {
        if (await FindAttemptAsync(context, slug, a) is not { } attempt) return;
        if (context.RequestServices.GetService<IAuthorizationCompleter>() is not { } completer)
        {
            await NoAuthorizationServerAsync(context);
            return;
        }

        var redirect = await attempt.CompleteAsync(completer, context.RequestAborted) ?? attempt.ReturnUrl;
        if (redirect is null)
        {
            context.Response.Redirect($"/connect/{attempt.Slug}/live?a={Uri.EscapeDataString(attempt.Id)}");
            return;
        }
        if (DirectSignIn.IsDirect(attempt.PendingId) && attempt.Account is { } signedIn) await ChooseAsync(context, attempt.Owner, signedIn);
        Logger(context).LogInformation("Connect for {Site} completed after a live sign-in.", attempt.Slug);
        context.Response.Redirect(LocationOf(redirect));
    }

    // ---------------------------------------------------------------- POST /connect/{slug}/cancel?a= | ?p=

    private static async Task CancelAsync(HttpContext context, string slug, string? a, string? p)
    {
        if (!await ValidAntiforgeryAsync(context)) return;
        var services = context.RequestServices;
        var completer = services.GetService<IAuthorizationCompleter>();
        var person = PersonOf(context);
        Uri? redirect = null;

        if (services.GetRequiredService<LiveSignInRegistry>().Find(a) is { } attempt
            && string.Equals(attempt.Slug, slug, StringComparison.OrdinalIgnoreCase))
        {
            if (person?.Owner != attempt.Owner)
            {
                await NotYoursAsync(context);
                return;
            }
            redirect = await attempt.CancelAsync(completer);
        }
        else if (person is not null && p == DirectSignIn.PendingId(person.Owner, slug))
        {
            if (services.GetRequiredService<LiveSignInRegistry>().FindForPending(p) is { } running) await running.CancelAsync(null);
            redirect = new Uri(DirectSignIn.ReturnPathFor(slug), UriKind.Relative);
        }
        else if (!string.IsNullOrEmpty(p) && completer is not null)
        {
            var pending = await completer.FindAsync(p, context.RequestAborted);
            if (pending is not null && string.Equals(pending.Site, slug, StringComparison.OrdinalIgnoreCase))
            {
                if (person?.Owner != pending.Owner)
                {
                    await NotYoursAsync(context);
                    return;
                }
                if (services.GetRequiredService<LiveSignInRegistry>().FindForPending(p) is { } running)
                    await running.CancelAsync(null);
                redirect = await completer.FailAsync(p, "access_denied", "Sign-in cancelled", context.RequestAborted);
            }
            else if (pending is not null && UsedBy(context, pending).Contains(slug, StringComparer.OrdinalIgnoreCase))
            {
                if (person?.Owner != pending.Owner)
                {
                    await NotYoursAsync(context);
                    return;
                }
                // Only this site's sign-in is given up; the connection goes on at the service that uses it.
                if (services.GetRequiredService<LiveSignInRegistry>().FindForPending(p) is { } running
                    && string.Equals(running.Slug, slug, StringComparison.OrdinalIgnoreCase))
                    await running.CancelAsync(null);
                redirect = new Uri(ConnectPathOf(pending), UriKind.Relative);
            }
        }

        if (redirect is not null)
        {
            SeeOther(context, LocationOf(redirect));
            return;
        }
        await WriteHtmlAsync(context, 200, nonce => ConnectHtml.Message(nonce, "Cancelled", "Sign-in cancelled. You can close this page."));
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>The person signed in to Multiplex on this request, by their sign-in cookie (the access gate admits no one else here).</summary>
    private static Identity.MultiplexPerson? PersonOf(HttpContext context) => Identity.MultiplexIdentity.PersonOf(context.User);

    /// <summary>
    /// Whether the service being connected is the one <paramref name="site"/> signs in to, and also works without that
    /// sign-in (#579). Not when another service uses the site: that one needs it.
    /// </summary>
    private static bool WorksWithoutSignIn(HttpContext context, PendingAuthorization pending, ISiteSignInDefinition site) =>
        ReturnToOf(pending, site) is null && IsOptional(context, site);

    /// <summary>Whether the service <paramref name="site"/> signs in to also works without that sign-in (#579).</summary>
    private static bool IsOptional(HttpContext context, ISiteSignInDefinition site) =>
        context.RequestServices.GetRequiredService<AuthenticatedEndpoints>().FindBySlug(site.Slug) is { SiteAccountOptional: true };

    private static string ConnectPathOf(PendingAuthorization pending) => $"/connect/{pending.Site}?p={Uri.EscapeDataString(pending.Id)}";

    /// <summary>
    /// The page to go back to after a sign-in to <paramref name="site"/>: the connect page of another service that uses it, or
    /// the home page for a direct one (#580); null otherwise.
    /// </summary>
    private static string? ReturnToOf(PendingAuthorization pending, ISiteSignInDefinition? site) =>
        DirectSignIn.IsDirect(pending.Id) ? DirectSignIn.ReturnPathFor(pending.Site)
        : site is null || string.Equals(site.Slug, pending.Site, StringComparison.OrdinalIgnoreCase) ? null : ConnectPathOf(pending);

    /// <summary>The combined connection (#580) when it is what <paramref name="slug"/> names.</summary>
    private static Mcp.CombinedConnection? CombinedAt(HttpContext context, string slug) =>
        context.RequestServices.GetService<Mcp.CombinedConnection>() is { } combined && combined.IsAt(slug) ? combined : null;

    /// <summary>The account a person signed in to directly is the one the service then acts on (<see cref="PersonSiteAccounts"/>).</summary>
    private static Task ChooseAsync(HttpContext context, string owner, SiteAccount account) =>
        context.RequestServices.GetRequiredService<PersonSiteAccounts>().ChooseAsync(owner, account, context.RequestAborted);

    /// <summary>A redirect's Location: a client's absolute URL, or a page on this server.</summary>
    internal static string LocationOf(Uri url) => url.IsAbsoluteUri ? url.AbsoluteUri : url.OriginalString;

    /// <summary>The sites the service being connected uses (#367); none for most.</summary>
    private static IReadOnlyList<string> UsedBy(HttpContext context, PendingAuthorization pending) =>
        context.RequestServices.GetRequiredService<ServedServices>().Find(pending.Site)?.UsesSites ?? [];

    /// <summary>Each site the service being connected uses, with the person's own accounts there that have a session.</summary>
    private static async Task<IReadOnlyList<UsedSite>> UsedSitesAsync(HttpContext context, PendingAuthorization pending, string owner)
    {
        var services = context.RequestServices;
        var used = new List<UsedSite>();
        foreach (var slug in UsedBy(context, pending))
        {
            used.Add(new UsedSite(slug, services.GetRequiredService<ServedServices>().Find(slug)?.DisplayName ?? slug,
                await UsedSiteSessions.WithSessionAsync(services.GetRequiredService<SiteSessionStore>(), services.GetRequiredService<SiteAccountIndex>(),
                    owner, slug, context.RequestAborted)));
        }
        return used;
    }

    /// <summary>Why a "Continue as" became a live sign-in, carried to the live page as <c>n=</c>.</summary>
    private static class LiveNotice
    {
        public const string SignedOut = "signed-out";
        public const string NotConfirmed = "not-confirmed";
    }

    private static async Task StartLiveAsync(HttpContext context, ISiteSignInDefinition site, PendingAuthorization pending, string owner, string? notice = null)
    {
        var registry = context.RequestServices.GetRequiredService<LiveSignInRegistry>();
        // One live browser per connection: a sign-in left running for another site the same service uses gives way (#367).
        if (registry.FindForPending(pending.Id) is { HasEnded: false } other && other.Slug != site.Slug)
        {
            await other.CancelAsync(null);
            await other.Completion;
        }
        var attempt = registry.StartOrResume(site, pending.Id, owner, ReturnToOf(pending, site));
        if (attempt is null)
        {
            await WriteHtmlAsync(context, 503, nonce => ConnectHtml.Busy(nonce, site, pending.Id, Token(context)));
            return;
        }
        SeeOther(context, $"/connect/{site.Slug}/live?a={Uri.EscapeDataString(attempt.Id)}" + (notice is null ? "" : "&n=" + notice));
    }

    /// <summary>
    /// The person's own accounts on the site with a usable saved session: a stored snapshot and a kept browser profile.
    /// A site in a sign-in group (#439) also offers the accounts the person signed in to on any other site of the group:
    /// they share the kept profile, so "Continue as" captures this site's session from it with no second sign-in.
    /// </summary>
    private static async Task<IReadOnlyList<SiteAccount>> SavedAccountsAsync(IServiceProvider services, string owner, ISiteSignInDefinition site, CancellationToken ct)
    {
        var store = services.GetRequiredService<SiteSessionStore>();
        var paths = services.GetRequiredService<SignInPaths>();
        var index = services.GetRequiredService<SiteAccountIndex>();
        // A form sign-in keeps no browser profile: its stored session is all it needs, and it shares no sign-in.
        if (site is ISiteFormSignIn)
        {
            var stored = new List<SiteAccount>();
            foreach (var account in await index.ListAsync(owner, site.Slug, ct))
                if (await store.ExistsAsync(owner, site.Slug, account.AccountId, ct)) stored.Add(account);
            return stored;
        }

        return await DirectSignIn.SavedAccountsAsync(store, index, paths, owner, site.Slug, ct);
    }

    /// <summary>
    /// Finds the pending authorization, the site's sign-in (null for a service that uses no site account) and
    /// the signed-in person, who must be the one that started it. <paramref name="slug"/> is the service being connected,
    /// or a site it uses (#367), whose own sign-in is then the one returned. On failure writes the page and returns null.
    /// </summary>
    private static async Task<(PendingAuthorization Pending, ISiteSignInDefinition? Site, Identity.MultiplexPerson Person)?> ResolveAsync(
        HttpContext context, string slug, string? pendingId)
    {
        var services = context.RequestServices;
        if (PersonOf(context) is not { } person)
        {
            await NotYoursAsync(context);
            return null;
        }

        if (DirectSignIn.IsDirect(pendingId))
        {
            var served = services.GetRequiredService<ServedServices>().Find(slug);
            var definition = services.GetServices<ISiteSignInDefinition>().FirstOrDefault(d => d.Slug == served?.Slug);
            if (served is null || definition is null)
            {
                await WriteHtmlAsync(context, 404, nonce => ConnectHtml.Message(nonce, "Not found", "No service here has a sign-in at this address."));
                return null;
            }
            var own = DirectSignIn.PendingId(person.Owner, served.Slug);
            if (pendingId != DirectSignIn.Anyone && pendingId != own)
            {
                await NotYoursAsync(context);
                return null;
            }
            return (new PendingAuthorization(own, served.Slug, "Multiplex", DateTimeOffset.MaxValue, null, person.Owner, served.DisplayName), definition, person);
        }

        if (services.GetService<IAuthorizationCompleter>() is not { } completer)
        {
            await NoAuthorizationServerAsync(context);
            return null;
        }

        if (string.IsNullOrEmpty(pendingId))
        {
            await WriteHtmlAsync(context, 400, nonce => ConnectHtml.Message(nonce, "Link incomplete",
                "This sign-in link is incomplete. Go back to the app and try connecting again."));
            return null;
        }

        var pending = await completer.FindAsync(pendingId, context.RequestAborted);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        if (pending is null || pending.ExpiresAt <= now
            || !(string.Equals(pending.Site, slug, StringComparison.OrdinalIgnoreCase)
                 || UsedBy(context, pending).Contains(slug, StringComparer.OrdinalIgnoreCase)))
        {
            await LinkExpiredAsync(context);
            return null;
        }
        if (!string.Equals(pending.Owner, person.Owner, StringComparison.Ordinal))
        {
            await NotYoursAsync(context);
            return null;
        }

        var site = services.GetServices<ISiteSignInDefinition>()
            .FirstOrDefault(d => string.Equals(d.Slug, slug, StringComparison.OrdinalIgnoreCase));
        return (pending, site, person);
    }

    /// <summary>The live sign-in, when it exists for this slug and belongs to the signed-in person; otherwise writes the page.</summary>
    private static async Task<LiveSignInAttempt?> FindAttemptAsync(HttpContext context, string slug, string? attemptId)
    {
        var attempt = context.RequestServices.GetRequiredService<LiveSignInRegistry>().Find(attemptId);
        if (attempt is null || !string.Equals(attempt.Slug, slug, StringComparison.OrdinalIgnoreCase))
        {
            await WriteHtmlAsync(context, 404, nonce => ConnectHtml.Message(nonce, "Sign-in ended",
                "This sign-in has ended. Go back to the app and connect again."));
            return null;
        }
        if (PersonOf(context)?.Owner != attempt.Owner)
        {
            await NotYoursAsync(context);
            return null;
        }
        return attempt;
    }

    internal static async Task<bool> ValidAntiforgeryAsync(HttpContext context)
    {
        try
        {
            await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
            return true;
        }
        catch (AntiforgeryValidationException)
        {
            await WriteHtmlAsync(context, 400, nonce => ConnectHtml.Message(nonce, "Page expired",
                "This page expired. Go back, reload it and try again."));
            return false;
        }
    }

    internal static FormToken Token(HttpContext context)
    {
        var tokens = context.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
        return new FormToken(tokens.FormFieldName, tokens.RequestToken ?? "");
    }

    private static Task LinkExpiredAsync(HttpContext context) =>
        WriteHtmlAsync(context, 404, nonce => ConnectHtml.Message(nonce, "Link expired",
            "This sign-in link has expired or is not valid. Go back to the app and try connecting again."));

    private static Task NotYoursAsync(HttpContext context) =>
        WriteHtmlAsync(context, 403, nonce => ConnectHtml.Message(nonce, "Not allowed",
            "This connection was started by a different sign-in to Multiplex. Go back to the app and connect again."));

    private static Task NoAuthorizationServerAsync(HttpContext context) =>
        WriteHtmlAsync(context, 503, nonce => ConnectHtml.Message(nonce, "Not available",
            "Connecting is not available on this server yet (its authorization server is not configured)."));

    /// <summary>The WebSocket must come from a page on this server (no cross-site WebSocket hijacking).</summary>
    private static bool SameOrigin(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin)) return true; // not a browser; the sign-in cookie and owner check still apply
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri)) return false;
        var originAuthority = originUri.Authority;

        var config = context.RequestServices.GetRequiredService<IConfiguration>();
        IEnumerable<string?> candidates =
        [
            context.Request.Host.Value,
            context.Request.Headers["X-Forwarded-Host"].ToString(),
            AuthorityOf(config["Multiplex:BaseUrl"]),
            AuthorityOf(config["Multiplex:PublicBaseUrl"]),
        ];
        return candidates.Any(c => !string.IsNullOrEmpty(c) && string.Equals(c, originAuthority, StringComparison.OrdinalIgnoreCase));
    }

    private static string? AuthorityOf(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Authority : null;

    private static ILogger Logger(HttpContext context) =>
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Multiplex.Server.SignIn.Connect");

    private static void SeeOther(HttpContext context, string location)
    {
        context.Response.StatusCode = StatusCodes.Status303SeeOther;
        context.Response.Headers.Location = location;
        context.Response.Headers.CacheControl = "no-store";
    }

    /// <summary>Writes one of the self-contained HTML pages with a per-response CSP nonce. Also used by Identity/.</summary>
    internal static async Task WriteHtmlAsync(HttpContext context, int status, Func<string, string> render)
    {
        var nonce = ConnectHtml.NewNonce();
        var headers = context.Response.Headers;
        // Set before the antiforgery token is generated, so it does not add its own SAMEORIGIN.
        headers.XFrameOptions = "DENY";
        headers.ContentSecurityPolicy =
            $"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'; img-src 'self' blob: data:; " +
            "connect-src 'self' wss: ws:; base-uri 'none'; frame-ancestors 'none'";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XContentTypeOptions = "nosniff";
        var html = render(nonce);
        headers.CacheControl = "no-store";
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(html, context.RequestAborted);
    }
}
