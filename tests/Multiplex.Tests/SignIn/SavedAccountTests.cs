using System.Net;
using Multiplex.Tests.Identity;
using Multiplex.Server.SignIn;
using Multiplex.Server.Sites;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// A person's own saved sessions are offered as "Continue as" when they add another connection (#259), so a
/// second MCP client needs no second sign-in to the site; another person's sessions are never offered or
/// accepted. The refresher is faked, and no browser can start (a live sign-in fails at launch, unobserved).
/// </summary>
public sealed class SavedAccountTests : IAsyncLifetime
{
    private static readonly SiteAccount s_account =
        new(StubSignInDefinition.SiteSlug, StubLoginSite.AccountId, [StubLoginSite.Email], StubLoginSite.DisplayName);

    private static readonly SiteAccount s_otherAccount =
        new(StubSignInDefinition.SiteSlug, StubLoginSite.OtherAccountId, [StubLoginSite.OtherEmail], StubLoginSite.OtherDisplayName);

    private readonly FakeRefresher _refresher = new();
    private SignInTestHost _host = null!;

    public Task InitializeAsync() => StartAsync();

    private async Task StartAsync(Dictionary<string, string>? settings = null)
    {
        if (_host is not null) await _host.DisposeAsync();
        var options = new SignInTestOptions
        {
            Refresher = _refresher,
            ExecutablePath = Path.Combine(Path.GetTempPath(), "no-such-chrome.exe"),
        };
        foreach (var (key, value) in settings ?? []) options.Settings[key] = value;
        _host = new SignInTestHost(options);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    /// <summary>The person signed in on the test's browser, whose earlier sign-ins are seeded.</summary>
    private static readonly string s_owner = TestPeople.OwnerOf();

    /// <summary>What a finished earlier sign-in leaves behind: index entry, stored session, kept profile.</summary>
    private async Task SeedSavedAccountAsync(SiteAccount account, string? owner = null)
    {
        owner ??= s_owner;
        await _host.Get<SiteAccountIndex>().UpsertAsync(owner, account, CancellationToken.None);
        await _host.Get<SiteSessionStore>().SetAsync(owner, account.Site, account.AccountId, """{"cookie":"old"}""", CancellationToken.None);
        Directory.CreateDirectory(_host.Get<SignInPaths>().AccountProfile(owner, account.Site, account.AccountId));
    }

    /// <summary>Another admitted person, whose saved sessions must never reach the owner's connect page.</summary>
    private static readonly string s_friend = TestPeople.OwnerOf(TestPeople.Friend);

    [Fact]
    public async Task The_person_is_offered_Continue_as_for_their_own_saved_accounts()
    {
        await SeedSavedAccountAsync(s_account);
        _host.Completer.Add("p1", "stub");
        var client = _host.NewClient();

        await client.SignInAsync();
        var (_, page) = await client.GetAsync("/connect/stub?p=p1");

        Assert.Contains($"Continue as {StubLoginSite.DisplayName}", page);
        Assert.Contains($"value=\"{StubLoginSite.AccountId}\"", page);
        Assert.Contains("/connect/stub/continue?p=p1", page);
        Assert.Contains("Sign in with a different account", page);
        Assert.Empty(_refresher.Calls);
    }

    [Fact]
    public async Task Another_persons_saved_accounts_are_never_offered()
    {
        // The friend holds a session for the other account; the owner holds nothing.
        await SeedSavedAccountAsync(s_otherAccount, s_friend);
        _host.Completer.Add("p1", "stub");
        var client = _host.NewClient();

        await client.SignInAsync();
        var (_, page) = await client.GetAsync("/connect/stub?p=p1");

        Assert.Contains("Sign in to Stub Site", page);
        Assert.DoesNotContain(s_otherAccount.AccountId, page);
        Assert.DoesNotContain(s_otherAccount.DisplayName, page);
        Assert.DoesNotContain(s_otherAccount.Emails[0], page);
        Assert.DoesNotContain("name=\"account\"", page);
    }

    [Fact]
    public async Task A_saved_account_without_a_kept_profile_is_not_offered()
    {
        await SeedSavedAccountAsync(s_account);
        Directory.Delete(_host.Get<SignInPaths>().AccountProfile(s_owner, s_account.Site, s_account.AccountId));
        _host.Completer.Add("p1", "stub");
        var client = _host.NewClient();

        await client.SignInAsync();
        var (_, page) = await client.GetAsync("/connect/stub?p=p1");

        Assert.DoesNotContain("Continue as", page);
        Assert.Contains("Sign in to Stub Site", page);
    }

    [Fact]
    public async Task Continue_as_a_saved_account_rechecks_it_and_binds_the_connection_to_it()
    {
        await SeedSavedAccountAsync(s_account);
        _host.Completer.Add("p1", "stub");
        var client = _host.NewClient();
        await client.SignInAsync();
        var (_, page) = await client.GetAsync("/connect/stub?p=p1");

        var (continued, _) = await client.PostAsync("/connect/stub/continue?p=p1", page, ("account", s_account.AccountId));

        Assert.Equal(HttpStatusCode.SeeOther, continued.StatusCode);
        Assert.StartsWith("https://client.example.test/callback?code=", continued.Headers.Location!.AbsoluteUri);
        Assert.Equal((s_owner, "stub", s_account.AccountId), Assert.Single(_refresher.Calls));
        Assert.Equal([SiteCaptureKind.ContinueAs], _refresher.Kinds); // the site may read more than at a renewal
        var completed = Assert.Single(_host.Completer.Completed);
        Assert.Equal(("p1", s_owner), (completed.PendingId, completed.Owner));
        Assert.Equal(s_account.AccountId, completed.Account!.AccountId);
    }

    [Fact]
    public async Task Continue_as_another_persons_account_is_refused_and_binds_nothing()
    {
        // The friend holds a session for the other account; the owner names it.
        await SeedSavedAccountAsync(s_otherAccount, s_friend);
        _host.Completer.Add("p1", "stub");
        var client = _host.NewClient();
        await client.SignInAsync();
        var (_, page) = await client.GetAsync("/connect/stub?p=p1");

        var (continued, _) = await client.PostAsync("/connect/stub/continue?p=p1", page, ("account", s_otherAccount.AccountId));

        Assert.Equal(HttpStatusCode.Forbidden, continued.StatusCode);
        Assert.Empty(_host.Completer.Completed);
        Assert.NotNull(await _host.Completer.FindAsync("p1", CancellationToken.None));
        Assert.Empty(_refresher.Calls);
        Assert.Equal("""{"cookie":"old"}""",
            await _host.Get<ISiteSessionStore>().GetAsync(s_friend, "stub", s_otherAccount.AccountId, CancellationToken.None));
    }

    [Fact]
    public async Task A_saved_session_that_has_ended_falls_back_to_a_live_sign_in()
    {
        await SeedSavedAccountAsync(s_account);
        _refresher.Result = null; // the site shows its login page: signed out
        _host.Completer.Add("p1", "stub");
        var client = _host.NewClient();
        await client.SignInAsync();
        var (_, page) = await client.GetAsync("/connect/stub?p=p1");

        var (continued, _) = await client.PostAsync("/connect/stub/continue?p=p1", page, ("account", s_account.AccountId));

        Assert.Equal(HttpStatusCode.SeeOther, continued.StatusCode);
        Assert.StartsWith("/connect/stub/live?a=", continued.Headers.Location!.OriginalString);
        var (_, live) = await client.GetAsync(continued.Headers.Location!.OriginalString);
        Assert.Contains("Your saved Stub Site session has ended. Please sign in again.", live);
        Assert.Empty(_host.Completer.Completed);
    }

    [Fact]
    public async Task A_saved_session_that_cannot_be_checked_falls_back_to_a_live_sign_in()
    {
        await SeedSavedAccountAsync(s_account);
        _refresher.Failure = new SiteRefreshException("blocked");
        _host.Completer.Add("p1", "stub");
        var client = _host.NewClient();
        await client.SignInAsync();
        var (_, page) = await client.GetAsync("/connect/stub?p=p1");

        var (continued, _) = await client.PostAsync("/connect/stub/continue?p=p1", page, ("account", s_account.AccountId));

        Assert.Equal(HttpStatusCode.SeeOther, continued.StatusCode);
        Assert.StartsWith("/connect/stub/live?a=", continued.Headers.Location!.OriginalString);
        Assert.Empty(_host.Completer.Completed);
        // The session was not found signed out, only not confirmed: the person is not told it has ended.
        var (_, live) = await client.GetAsync(continued.Headers.Location!.OriginalString);
        Assert.DoesNotContain("has ended", live);
        Assert.Contains("Could not confirm your saved Stub Site session", live);
    }

    [ChromiumFact]
    public async Task Continue_ends_a_live_sign_in_already_running_for_the_same_connection()
    {
        // A real browser, so the earlier live sign-in is really running (and holding a slot) when Continue comes.
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost(new SignInTestOptions { StubBaseUrl = site.BaseUrl, Refresher = _refresher });
        await host.Get<SiteAccountIndex>().UpsertAsync(s_owner, s_account, CancellationToken.None);
        await host.Get<SiteSessionStore>().SetAsync(s_owner, s_account.Site, s_account.AccountId, """{"cookie":"old"}""", CancellationToken.None);
        Directory.CreateDirectory(host.Get<SignInPaths>().AccountProfile(s_owner, s_account.Site, s_account.AccountId));
        host.Completer.Add("p1", "stub");
        var client = host.NewClient();
        await client.SignInAsync();

        // "Sign in with a different account", then Back, then "Continue as".
        var (started, _) = await client.StartSignInAsync("p1");
        var attempt = LiveMirrorTests.Attempt(host, started);
        await using (var mirror = await client.OpenMirrorAsync(attempt.Id))
            await mirror.WaitForStatusAsync("live", TimeSpan.FromSeconds(60));
        var (_, page) = await client.GetAsync("/connect/stub?p=p1");
        var (continued, _) = await client.PostAsync("/connect/stub/continue?p=p1", page, ("account", s_account.AccountId));

        Assert.StartsWith("https://client.example.test/callback?code=", continued.Headers.Location!.AbsoluteUri);
        Assert.Equal(AttemptState.Cancelled, attempt.State);
        Assert.Single(host.Completer.Completed);
        Assert.Empty(host.Completer.Failed);
    }

    [Fact]
    public async Task Continue_without_the_page_token_binds_nothing()
    {
        await SeedSavedAccountAsync(s_account);
        _host.Completer.Add("p1", "stub");
        var client = _host.NewClient();
        await client.SignInAsync();

        // No page was read, so the post carries no antiforgery token.
        var (continued, _) = await client.PostAsync("/connect/stub/continue?p=p1", "", ("account", s_account.AccountId));

        Assert.Equal(HttpStatusCode.BadRequest, continued.StatusCode);
        Assert.Empty(_host.Completer.Completed);
        Assert.Empty(_refresher.Calls);
    }

    [Fact]
    public async Task Continue_as_an_own_account_whose_profile_is_gone_is_refused()
    {
        await SeedSavedAccountAsync(s_account);
        _host.Completer.Add("p1", "stub");
        var client = _host.NewClient();
        await client.SignInAsync();
        var (_, page) = await client.GetAsync("/connect/stub?p=p1");
        Directory.Delete(_host.Get<SignInPaths>().AccountProfile(s_owner, s_account.Site, s_account.AccountId));

        var (continued, _) = await client.PostAsync("/connect/stub/continue?p=p1", page, ("account", s_account.AccountId));

        Assert.Equal(HttpStatusCode.Forbidden, continued.StatusCode);
        Assert.Empty(_host.Completer.Completed);
        Assert.Empty(_refresher.Calls);
    }

    [Fact]
    public async Task Two_saved_accounts_with_the_same_name_are_told_apart_by_email()
    {
        await SeedSavedAccountAsync(s_account);
        await SeedSavedAccountAsync(s_otherAccount with { DisplayName = s_account.DisplayName });
        _host.Completer.Add("p1", "stub");
        var client = _host.NewClient();
        await client.SignInAsync();

        var (_, page) = await client.GetAsync("/connect/stub?p=p1");

        Assert.Contains($"Continue as {s_account.DisplayName} ({s_account.Emails[0]})", page);
        Assert.Contains($"Continue as {s_account.DisplayName} ({s_otherAccount.Emails[0]})", page);
    }

    [Fact]
    public async Task A_saved_accounts_name_is_encoded_on_its_button()
    {
        await SeedSavedAccountAsync(s_account with { DisplayName = "<script>alert(1)</script>" });
        _host.Completer.Add("p1", "stub");
        var client = _host.NewClient();
        await client.SignInAsync();

        var (_, page) = await client.GetAsync("/connect/stub?p=p1");

        Assert.DoesNotContain("<script>alert(1)</script>", page);
        Assert.Contains("Continue as &lt;script&gt;alert(1)&lt;/script&gt;", page);
    }

    [Fact]
    public async Task Signing_in_with_a_different_account_still_starts_a_live_sign_in()
    {
        await SeedSavedAccountAsync(s_account);
        _host.Completer.Add("p1", "stub");
        var client = _host.NewClient();

        await client.SignInAsync();
        var (started, _) = await client.StartSignInAsync("p1");

        Assert.Equal(HttpStatusCode.SeeOther, started.StatusCode);
        Assert.StartsWith("/connect/stub/live?a=", started.Headers.Location!.OriginalString);
        Assert.Empty(_host.Completer.Completed);
        Assert.Empty(_refresher.Calls);
    }

    [Fact]
    public async Task An_old_account_list_in_configuration_is_ignored_with_one_log_line()
    {
        // Left by an earlier install: it names someone else, and must neither stop the server nor stop a sign-in.
        await StartAsync(new() { [$"Multiplex:Sites:{StubSignInDefinition.SiteSlug}:AllowedAccounts:0"] = "someone-else@example.test" });
        _host.Completer.Add("p1", "stub");

        var client = _host.NewClient();
        await client.SignInAsync();
        var (started, _) = await client.StartSignInAsync("p1");

        Assert.Equal(HttpStatusCode.SeeOther, started.StatusCode);
        Assert.StartsWith("/connect/stub/live?a=", started.Headers.Location!.OriginalString);
        var notice = Assert.Single(_host.Logs.Entries, e => e.AllText.Contains("AllowedAccounts", StringComparison.Ordinal));
        Assert.Contains("no longer used", notice.Message);
    }

    [Fact]
    public async Task Cancel_before_signing_in_fails_the_authorization_and_returns_to_the_client()
    {
        _host.Completer.Add("p1", "stub");
        var client = _host.NewClient();
        await client.SignInAsync();
        var (_, connectPage) = await client.GetAsync("/connect/stub?p=p1");

        var (response, _) = await client.PostAsync("/connect/stub/cancel?p=p1", connectPage);

        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Contains("error=access_denied", response.Headers.Location!.AbsoluteUri);
        var failed = Assert.Single(_host.Completer.Failed);
        Assert.Equal(("p1", "access_denied", "Sign-in cancelled"), failed);
    }
}
