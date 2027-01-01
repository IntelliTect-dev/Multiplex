using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Server.SignIn;
using Multiplex.Tests.Identity;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// A site that signs in through a form on the connect page (#406): no browser, the values go to the site's own sign-in,
/// and the session is stored for the person and account. Its saved sessions are checked over HTTPS, not in a profile.
/// </summary>
public sealed class FormSignInTests : IAsyncLifetime
{
    private static readonly string Owner = TestPeople.OwnerOf();
    private readonly StubFormSignIn _form = new();
    private SignInTestHost _host = null!;

    public Task InitializeAsync()
    {
        _host = new SignInTestHost(new SignInTestOptions
        {
            ExecutablePath = Path.Combine(Path.GetTempPath(), "no-such-chrome.exe"),
            Services = s => s.AddSingleton<ISiteSignInDefinition>(_form),
        });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private async Task<(ConnectClient Client, string Page)> ConnectPageAsync(string pendingId = "p1")
    {
        _host.Completer.Add(pendingId, StubFormSignIn.SiteSlug);
        var client = _host.NewClient();
        await client.SignInAsync();
        var (response, page) = await client.GetAsync($"/connect/{StubFormSignIn.SiteSlug}?p={pendingId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (client, page);
    }

    [Fact]
    public async Task Connect_page_shows_the_sites_fields_and_the_warning_and_starts_no_browser()
    {
        var (_, page) = await ConnectPageAsync();

        Assert.Contains("action=\"/connect/stubform/form?p=p1\"", page);
        Assert.Contains("name=\"email\"", page);
        Assert.Contains("type=\"password\"", page);
        Assert.Contains("goes through this Multiplex server", page);
        Assert.DoesNotContain("/connect/stubform/start", page);
        Assert.Contains("keeps the saved session encrypted on this server", page);
        Assert.Contains($"href=\"{BitwardenEndpoints.Path}\" target=\"_blank\"", page);
        Assert.DoesNotContain("browser stays on this server", page);
    }

    [Fact]
    public async Task Connect_page_with_no_fields_shows_no_warning_that_a_password_goes_through_this_server()
    {
        // A device-flow sign-in (Trakt): nothing is typed here, so the page must not say a password passes through (#504).
        _form.Fields = [];

        var (_, page) = await ConnectPageAsync();

        Assert.DoesNotContain("goes through this Multiplex server", page);
        Assert.DoesNotContain("type=\"password\"", page);
    }

    [Fact]
    public async Task Connect_page_with_no_password_field_warns_without_naming_a_password()
    {
        _form.Fields = [new("code", "Code", SiteFormFieldKind.Code)];

        var (_, page) = await ConnectPageAsync();

        Assert.Contains("What you type here goes through this Multiplex server on its way to Stub Form Site.", page);
        Assert.DoesNotContain("including your password", page);
    }

    [Fact]
    public async Task Right_values_store_the_session_and_complete_the_connection()
    {
        var (client, page) = await ConnectPageAsync();

        var (response, _) = await client.PostAsync("/connect/stubform/form?p=p1", page,
            ("email", StubFormSignIn.Email), ("password", StubFormSignIn.Password));

        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.StartsWith("https://client.example.test/callback?code=code-for-p1", response.Headers.Location!.OriginalString);
        var completed = Assert.Single(_host.Completer.Completed);
        Assert.Equal(StubFormSignIn.AccountId, completed.Account!.AccountId);
        Assert.Equal(StubFormSignIn.Snapshot, await _host.Get<ISiteSessionStore>().GetAsync(Owner, StubFormSignIn.SiteSlug, StubFormSignIn.AccountId, CancellationToken.None));
        // The site got exactly the fields typed, never the antiforgery token.
        var sent = Assert.Single(_form.Received);
        Assert.Equal(["email", "password"], sent.Keys.Order());
    }

    [Fact]
    public async Task Wrong_password_shows_the_form_again_with_the_sites_words_and_never_the_password()
    {
        var (client, page) = await ConnectPageAsync();

        var (response, html) = await client.PostAsync("/connect/stubform/form?p=p1", page,
            ("email", StubFormSignIn.Email), ("password", "not-the-password-123"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Wrong password.", html);
        Assert.Contains($"value=\"{StubFormSignIn.Email}\"", html);
        Assert.DoesNotContain("not-the-password-123", html);
        Assert.Empty(_host.Completer.Completed);
        Assert.DoesNotContain("not-the-password-123", _host.Logs.AllText);
    }

    [Fact]
    public async Task A_code_request_shows_the_extra_field_then_signs_in()
    {
        _form.NeedsCode = true;
        var (client, page) = await ConnectPageAsync();

        var (_, asked) = await client.PostAsync("/connect/stubform/form?p=p1", page,
            ("email", StubFormSignIn.Email), ("password", StubFormSignIn.Password));
        Assert.Contains("Enter the code.", asked);
        Assert.Contains("name=\"code\"", asked);

        var (response, _) = await client.PostAsync("/connect/stubform/form?p=p1", asked,
            ("email", StubFormSignIn.Email), ("password", StubFormSignIn.Password), ("code", "123456"));
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Single(_host.Completer.Completed);
    }

    [Fact]
    public async Task Post_without_the_antiforgery_token_is_refused()
    {
        var (client, _) = await ConnectPageAsync();

        var (response, _) = await client.PostAsync("/connect/stubform/form?p=p1", "",
            ("email", StubFormSignIn.Email), ("password", StubFormSignIn.Password));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_form.Received);
    }

    private async Task<string> SavedSessionAsync()
    {
        var account = new SiteAccount(StubFormSignIn.SiteSlug, StubFormSignIn.AccountId, [StubFormSignIn.Email], StubFormSignIn.Email);
        await _host.Get<ISiteSessionStore>().SetAsync(Owner, StubFormSignIn.SiteSlug, account.AccountId, StubFormSignIn.Snapshot, CancellationToken.None);
        await _host.Get<SiteAccountIndex>().UpsertAsync(Owner, account, CancellationToken.None);
        return account.AccountId;
    }

    [Fact]
    public async Task Refresh_keeps_a_session_the_site_still_accepts()
    {
        var accountId = await SavedSessionAsync();

        Assert.Equal(StubFormSignIn.Snapshot, await _host.Get<ISiteSessionRefresher>().RefreshAsync(Owner, StubFormSignIn.SiteSlug, accountId, CancellationToken.None));
        Assert.Empty(_host.Revoker.Revoked);
    }

    [Fact]
    public async Task Refresh_that_cannot_tell_is_an_error_never_a_sign_out()
    {
        var accountId = await SavedSessionAsync();
        _form.SessionValid = null;

        await Assert.ThrowsAsync<SiteRefreshException>(() => _host.Get<ISiteSessionRefresher>().RefreshAsync(Owner, StubFormSignIn.SiteSlug, accountId, CancellationToken.None));
        Assert.Empty(_host.Revoker.Revoked);
        Assert.NotNull(await _host.Get<ISiteSessionStore>().GetAsync(Owner, StubFormSignIn.SiteSlug, accountId, CancellationToken.None));
    }

    [Fact]
    public async Task Refresh_whose_check_throws_is_an_error_never_a_sign_out()
    {
        var accountId = await SavedSessionAsync();
        _form.CheckFailure = new HttpRequestException("unreachable");

        await Assert.ThrowsAsync<SiteRefreshException>(() => _host.Get<ISiteSessionRefresher>().RefreshAsync(Owner, StubFormSignIn.SiteSlug, accountId, CancellationToken.None));
        Assert.Empty(_host.Revoker.Revoked);
        Assert.NotNull(await _host.Get<ISiteSessionStore>().GetAsync(Owner, StubFormSignIn.SiteSlug, accountId, CancellationToken.None));
    }

    [Fact]
    public async Task Form_post_on_another_persons_connection_is_refused_and_sends_nothing()
    {
        _host.Completer.Add("p-friend", StubFormSignIn.SiteSlug, owner: TestPeople.OwnerOf(TestPeople.Friend));
        var (client, page) = await ConnectPageAsync();

        var (response, _) = await client.PostAsync("/connect/stubform/form?p=p-friend", page,
            ("email", StubFormSignIn.Email), ("password", StubFormSignIn.Password));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_form.Received);
    }

    [Fact]
    public async Task Refresh_of_an_ended_session_signs_the_account_out()
    {
        var accountId = await SavedSessionAsync();
        _form.SessionValid = false;

        Assert.Null(await _host.Get<ISiteSessionRefresher>().RefreshAsync(Owner, StubFormSignIn.SiteSlug, accountId, CancellationToken.None));
        Assert.Equal([(Owner, StubFormSignIn.SiteSlug, accountId)], _host.Revoker.Revoked);
        Assert.Null(await _host.Get<ISiteSessionStore>().GetAsync(Owner, StubFormSignIn.SiteSlug, accountId, CancellationToken.None));
    }

    [Fact]
    public async Task Saved_account_is_offered_without_a_browser_profile()
    {
        await SavedSessionAsync();

        var (_, page) = await ConnectPageAsync();

        Assert.Contains("action=\"/connect/stubform/continue?p=p1\"", page);
    }

    [Fact]
    public async Task Continue_as_a_saved_account_checks_the_session_and_completes()
    {
        var accountId = await SavedSessionAsync();
        var (client, page) = await ConnectPageAsync();

        var (response, _) = await client.PostAsync("/connect/stubform/continue?p=p1", page, ("account", accountId));

        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.Equal(accountId, Assert.Single(_host.Completer.Completed).Account!.AccountId);
        Assert.Empty(_form.Received); // no password asked for
    }

    [Fact]
    public async Task Continue_with_an_ended_session_shows_the_form_again()
    {
        var accountId = await SavedSessionAsync();
        _form.SessionValid = false;
        var (client, page) = await ConnectPageAsync();

        var (response, html) = await client.PostAsync("/connect/stubform/continue?p=p1", page, ("account", accountId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("session has ended", html);
        Assert.Contains("action=\"/connect/stubform/form?p=p1\"", html);
        Assert.Empty(_host.Completer.Completed);
    }
}

/// <summary>A form sign-in whose site is a few fields in memory.</summary>
public sealed class StubFormSignIn : ISiteFormSignIn
{
    public const string SiteSlug = "stubform";
    public const string Email = "person@example.test";
    public const string Password = "right-password";
    public const string AccountId = "form-account-1";
    public const string Snapshot = """{"cookie":"form-session"}""";

    private static readonly SiteFormField EmailField = new("email", "E-mail", SiteFormFieldKind.Email);
    private static readonly SiteFormField PasswordField = new("password", "Password", SiteFormFieldKind.Password);

    public bool NeedsCode { get; set; }
    public bool? SessionValid { get; set; } = true;

    /// <summary>When set, the session check throws this (the site could not be reached).</summary>
    public Exception? CheckFailure { get; set; }
    public ConcurrentQueue<IReadOnlyDictionary<string, string>> Received { get; } = new();

    public string Slug => SiteSlug;
    public string DisplayName => "Stub Form Site";
    public Uri RefreshUrl => new("https://stubform.example.test/");
    public IReadOnlyList<SiteFormField> Fields { get; set; } = [EmailField, PasswordField];

    public Task<SiteFormSignInResult> SignInAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct)
    {
        Received.Enqueue(values);
        if (values.GetValueOrDefault("password") != Password)
            return Task.FromResult<SiteFormSignInResult>(new SiteFormSignInResult.Failed("Wrong password."));
        if (NeedsCode && string.IsNullOrEmpty(values.GetValueOrDefault("code")))
            return Task.FromResult<SiteFormSignInResult>(new SiteFormSignInResult.NeedsMore(
                [EmailField, PasswordField, new("code", "Code", SiteFormFieldKind.Code)], "Enter the code."));
        return Task.FromResult<SiteFormSignInResult>(new SiteFormSignInResult.SignedIn(
            new SiteAccount(SiteSlug, AccountId, [Email], Email), Snapshot));
    }

    public Task<bool?> IsSessionValidAsync(string snapshotJson, CancellationToken ct) =>
        CheckFailure is { } failure ? Task.FromException<bool?>(failure) : Task.FromResult(SessionValid);
}
