using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Multiplex.Agents.Gemini;
using Multiplex.Agents.Gemini.Tests;
using Multiplex.Secrets;
using Multiplex.Server.Auth;
using Multiplex.Server.SignIn;
using Multiplex.Server.Sites;
using Multiplex.Tests.Identity;
using Multiplex.Tests.SignIn;
using Multiplex.Web.Agents;

namespace Multiplex.Tests.Agents;

/// <summary>
/// "Add to Gemini" done for the person (#316): the button starts the link and shows Google's notice; only after they agree
/// and sign in to the service does Multiplex save the app, named "&lt;Service&gt; (Multiplex)". Google is faked with the
/// recording's shapes.
/// </summary>
public sealed class GeminiAddTests : IAsyncDisposable
{
    private const string Slug = "amazon";
    private const string Name = "Amazon (Multiplex)";
    private readonly FakeGemini _google = new();
    private readonly FakeRefresher _refresher = new();
    private readonly BitwardenStoreTests.FakeVaults _vaults = new();
    private readonly SignInTestHost _host;

    public GeminiAddTests()
    {
        _host = new SignInTestHost(new SignInTestOptions
        {
            Refresher = _refresher,
            ExecutablePath = Path.Combine(Path.GetTempPath(), "no-such-chrome.exe"),
            Services = services =>
            {
                services.AddHttpClient(GeminiAccounts.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _google);
                services.Replace(ServiceDescriptor.Singleton<ISecretVaultFactory>(_vaults));
            },
        });
        _google.AuthorizeOrigin = new Uri(Resource).GetLeftPart(UriPartial.Authority);
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private string Resource => _host.Get<AuthenticatedEndpoints>().All.Single(e => e.Slug == Slug).Resource;

    private static CancellationToken Ct => CancellationToken.None;

    private static readonly SiteAccount Account = new(GeminiSignInDefinition.SiteSlug, FakeGemini.Email, [FakeGemini.Email], "");

    private async Task<(ConnectClient Client, string Owner)> SignedInAsync(string email = TestPeople.Owner, bool withGoogle = true)
    {
        var client = _host.NewClient();
        var person = await client.SignInAsync(email);
        if (withGoogle)
        {
            await _host.Get<SiteAccountIndex>().UpsertAsync(person.Owner, Account, Ct);
            await _host.Get<SiteSessionStore>().SetAsync(person.Owner, Account.Site, Account.AccountId, FakeGemini.Session.ToJson(), Ct);
            Directory.CreateDirectory(_host.Get<SignInPaths>().AccountProfile(person.Owner, Account.Site, Account.AccountId));
        }
        return (client, person.Owner);
    }

    private static string TokenOf(string html) => WebUtility.HtmlDecode(Regex.Match(
        Regex.Match(html, "<input[^>]*name=\"__RequestVerificationToken\"[^>]*>").Value, "value=\"([^\"]+)\"").Groups[1].Value);

    /// <summary>Gemini's sign-in here, as its registration makes it: named "Google", known by its return address.</summary>
    internal static async Task GrantGeminiAsync(SignInTestHost host, string owner, string slug)
    {
        var now = DateTimeOffset.UtcNow;
        await host.Get<Multiplex.Server.Auth.Store.IAuthStore>().WriteAsync(s =>
        {
            s.Clients["google-client"] = new("google-client", "Google", [GeminiAgentClient.RedirectPrefix + FakeGemini.ServiceId], now, now);
            return Multiplex.Server.Auth.Store.StoreWrite.Changed(0);
        }, CancellationToken.None);
        await ConnectedAgentsTests.GrantAsync(host, owner, slug, "Google", "google-client");
    }

    /// <summary>What the home page is told when it opens, from Gemini's own list.</summary>
    private static async Task<(bool Added, bool Connected)> ListedAsync(ConnectClient client)
    {
        var row = JsonDocument.Parse(await client.Http.GetStringAsync(GeminiConnectorEndpoints.Base)).RootElement.GetProperty("services").EnumerateArray()
            .Single(s => s.GetProperty("slug").GetString() == Slug);
        return (row.GetProperty("added").GetBoolean(), row.GetProperty("connected").GetBoolean());
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> AddAsync(ConnectClient client, bool withToken = true)
    {
        var (_, home) = await client.GetAsync("/");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{GeminiConnectorEndpoints.Base}/{Slug}");
        if (withToken) request.Headers.Add("RequestVerificationToken", TokenOf(home));
        var response = await client.Http.SendAsync(request);
        return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone());
    }

    /// <summary>What the row that follows an add is told.</summary>
    private static async Task<JsonElement> StatusAsync(ConnectClient client) =>
        JsonDocument.Parse(await (await client.Http.GetAsync($"{GeminiConnectorEndpoints.Base}/{Slug}")).Content.ReadAsStringAsync()).RootElement;

    private static async Task<HttpResponseMessage> PressAsync(ConnectClient client, string page, string handler, string html)
    {
        var separator = page.Contains('?') ? '&' : '?';
        return await client.Http.PostAsync($"{page}{separator}handler={handler}", new FormUrlEncodedContent([new("__RequestVerificationToken", TokenOf(html))]));
    }

    private sealed class Inner(Uri back) : IAuthorizationCompleter
    {
        public Task<PendingAuthorization?> FindAsync(string pendingId, CancellationToken ct) => Task.FromResult<PendingAuthorization?>(null);
        public Task<Uri> CompleteAsync(string pendingId, string owner, SiteAccount? account, CancellationToken ct) => Task.FromResult(back);
        public Task<Uri> FailAsync(string pendingId, string error, string description, CancellationToken ct) => Task.FromResult(back);
    }

    private static readonly Uri Back = new(GeminiAgentClient.RedirectPrefix + FakeGemini.ServiceId + "?code=secret-code&state=st-1");

    private Task<Uri> ComeBackAsync(string owner, Uri? back = null, CancellationToken ct = default) =>
        ActivatorUtilities.CreateInstance<GeminiSignInCompleter>(_host.Services, new Inner(back ?? Back), NullLogger<GeminiSignInCompleter>.Instance)
            .CompleteAsync("p1", owner, null, ct);

    private static string OutcomeOf(Uri landing) => QueryHelpers.ParseQuery(landing.Query)["outcome"].ToString();

    /// <summary>The click, the notice and the agreement; the person is then on the service's sign-in.</summary>
    private async Task<string> AgreeAsync(ConnectClient client)
    {
        var (status, body) = await AddAsync(client);
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        var page = body.GetProperty("authorizeUrl").GetString()!;
        var (_, html) = await client.GetAsync(page);
        var agreed = await PressAsync(client, page, "Agree", html);
        Assert.Equal(HttpStatusCode.Redirect, agreed.StatusCode);
        return agreed.Headers.Location!.AbsoluteUri;
    }

    [Fact]
    public async Task The_whole_add_ends_with_the_named_app_in_Gemini()
    {
        var (client, owner) = await SignedInAsync();

        var (_, body) = await AddAsync(client);
        var page = body.GetProperty("authorizeUrl").GetString()!;
        var (_, html) = await client.GetAsync(page);

        Assert.StartsWith(GeminiConnectorEndpoints.NoticePath + "?id=", page);
        Assert.Contains($"Add {Name} to Gemini", html);
        Assert.Contains("Link your Google Account and [Custom] Mx account", html);
        Assert.Contains("Trigger tools for you", html);
        Assert.Matches("<a href=\"https://policies.google.com/privacy\"[^>]*>Privacy Policy</a>", html);
        Assert.DoesNotContain("javascript:", html);
        Assert.DoesNotContain(FakeGemini.LinkToken, html);
        Assert.DoesNotContain(_google.Requests, r => r.Rpc == "DNLOOe"); // Google is told nothing before the person agrees

        var agreed = await PressAsync(client, page, "Agree", html);
        Assert.StartsWith(_google.AuthorizeOrigin + "/oauth/authorize", agreed.Headers.Location!.AbsoluteUri);
        Assert.Single(_google.Requests, r => r.Rpc == "DNLOOe");
        Assert.Empty(_google.Apps);

        var landing = await ComeBackAsync(owner);

        Assert.EndsWith(GeminiSignInCompleter.DonePath, landing.GetLeftPart(UriPartial.Path));
        Assert.Equal("connected", OutcomeOf(landing));
        Assert.DoesNotContain("secret-code", landing.Query);
        var app = Assert.Single(_google.Apps);
        Assert.Equal((Name, Resource), (app.Name, app.Url));
        var (_, done) = await client.GetAsync(landing.PathAndQuery);
        Assert.Contains($"{Name} is in your Gemini", done);
    }

    [Fact]
    public async Task A_sign_in_whose_notice_was_not_agreed_to_is_never_finished()
    {
        var (client, owner) = await SignedInAsync();
        await AddAsync(client);

        Assert.Equal(Back, await ComeBackAsync(owner));

        Assert.Empty(_google.Apps);
        Assert.DoesNotContain(_google.Requests, r => r.Url.AbsolutePath.EndsWith("/FinishOAuth", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Another_person_can_neither_see_nor_agree_to_nor_finish_the_link()
    {
        var (client, _) = await SignedInAsync();
        var (friend, friendOwner) = await SignedInAsync(TestPeople.Friend);
        var (_, body) = await AddAsync(client);
        var page = body.GetProperty("authorizeUrl").GetString()!;

        var (_, html) = await friend.GetAsync(page);
        var (_, home) = await friend.GetAsync("/");
        await PressAsync(friend, page, "Agree", home);

        Assert.Contains("this one is over", html);
        Assert.DoesNotContain(_google.Requests, r => r.Rpc == "DNLOOe");
        Assert.Equal(Back, await ComeBackAsync(friendOwner));
    }

    [Fact]
    public async Task Cancel_drops_the_link_and_tells_Google_nothing()
    {
        var (client, _) = await SignedInAsync();
        var (_, body) = await AddAsync(client);
        var page = body.GetProperty("authorizeUrl").GetString()!;
        var (_, html) = await client.GetAsync(page);

        await PressAsync(client, page, "Cancel", html);

        Assert.Contains("this one is over", (await client.GetAsync(page)).Html);
        Assert.DoesNotContain(_google.Requests, r => r.Rpc == "DNLOOe");
    }

    [Fact]
    public async Task Other_return_addresses_pass_through_unchanged()
    {
        var (client, owner) = await SignedInAsync();
        await AgreeAsync(client);
        var claude = new Uri("https://claude.ai/api/mcp/auth_callback?code=c&state=st-1");

        Assert.Equal(claude, await ComeBackAsync(owner, claude));
        Assert.Empty(_google.Apps);
    }

    [Fact]
    public async Task A_cancelled_request_after_the_grant_still_adds_the_app()
    {
        var (client, owner) = await SignedInAsync();
        await AgreeAsync(client);

        Assert.Equal("connected", OutcomeOf(await ComeBackAsync(owner, ct: new CancellationToken(canceled: true))));
        Assert.Single(_google.Apps);
    }

    [Fact]
    public async Task A_refusal_at_the_end_lands_on_a_page_that_says_so()
    {
        var (client, owner) = await SignedInAsync();
        await AgreeAsync(client);
        _google.Override = r => r.RequestUri!.Query.Contains("rpcids=wZoKRb") ? FakeGemini.Text("no", status: HttpStatusCode.Forbidden) : null;

        var landing = await ComeBackAsync(owner);

        Assert.Equal("refused", OutcomeOf(landing));
        Assert.Contains("personal Google account", (await client.GetAsync(landing.PathAndQuery)).Html);
    }

    [Fact]
    public async Task An_older_app_of_the_same_address_makes_way_for_the_new_link()
    {
        _google.Apps.Add(("old-app", Resource, "Amazon", "user_bound_custom-mcp-older0000000000000000000"));
        _google.Apps.Add(("other-app", "https://elsewhere.example.test/mcp", "Mine", "user_bound_custom-mcp-other0000000000000000000"));
        var (client, owner) = await SignedInAsync();
        await AgreeAsync(client);

        await ComeBackAsync(owner);

        Assert.Equal(["other-app", "app-1"], _google.Apps.Select(a => a.Id));
    }

    [Fact]
    public async Task The_status_comes_from_Geminis_own_list_and_the_sign_in_here()
    {
        var (client, owner) = await SignedInAsync();
        Assert.Equal((false, false), await ListedAsync(client));
        _google.Apps.Add(("app-9", Resource, "Renamed by the person", FakeGemini.ServiceId));
        Assert.Equal((true, false), await ListedAsync(client));
        await GrantGeminiAsync(_host, owner, Slug);

        Assert.Equal((true, true), await ListedAsync(client));
        Assert.True((await AddAsync(client)).Body.GetProperty("connected").GetBoolean());
        Assert.Contains("Connected: Gemini", (await client.GetAsync("/")).Html); // Google registers as "Google"; people know it as Gemini
    }

    [Fact]
    public async Task Another_client_named_Google_is_not_taken_for_Gemini()
    {
        var (client, owner) = await SignedInAsync();
        await ConnectedAgentsTests.GrantAsync(_host, owner, Slug, "Google", "another-client");

        Assert.Contains("Connected: Google", (await client.GetAsync("/")).Html);
        Assert.Equal((false, false), await ListedAsync(client));
    }

    [Fact]
    public async Task The_row_follows_the_add_from_Multiplexs_own_record_and_asks_Google_nothing()
    {
        var (client, owner) = await SignedInAsync();
        await AgreeAsync(client);
        var calls = _google.Requests.Count;

        Assert.False((await StatusAsync(client)).GetProperty("connected").GetBoolean());
        Assert.Equal(calls, _google.Requests.Count);
        await ComeBackAsync(owner);
        calls = _google.Requests.Count;

        Assert.True((await StatusAsync(client)).GetProperty("connected").GetBoolean());
        Assert.Equal(calls, _google.Requests.Count);
    }

    [Fact]
    public async Task The_row_learns_that_the_add_failed_and_why()
    {
        var (client, owner) = await SignedInAsync();
        await AgreeAsync(client);
        _google.Override = r => r.RequestUri!.Query.Contains("rpcids=wZoKRb") ? FakeGemini.Text("no", status: HttpStatusCode.Forbidden) : null;
        await ComeBackAsync(owner);

        var row = await StatusAsync(client);

        Assert.Equal("refused", row.GetProperty("reason").GetString());
        Assert.StartsWith("Not added.", row.GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_second_click_does_not_end_an_add_the_person_already_agreed_to()
    {
        var (client, owner) = await SignedInAsync();
        await AgreeAsync(client);
        await AddAsync(client);

        Assert.Equal("connected", OutcomeOf(await ComeBackAsync(owner)));
        Assert.Single(_google.Apps);
        Assert.Equal(Back, await ComeBackAsync(owner)); // and it is finished only once
    }

    [Fact]
    public async Task An_add_started_on_one_Google_account_is_not_finished_on_another()
    {
        var (client, owner) = await SignedInAsync();
        await AgreeAsync(client);
        var other = Account with { AccountId = "other@example.com", Emails = ["other@example.com"] };
        await _host.Get<SiteAccountIndex>().UpsertAsync(owner, other, Ct);
        await _host.Get<SiteSessionStore>().SetAsync(owner, other.Site, other.AccountId, (FakeGemini.Session with { Email = other.AccountId }).ToJson(), Ct);

        Assert.Equal("failed", OutcomeOf(await ComeBackAsync(owner)));
        Assert.Empty(_google.Apps);
    }

    [Fact]
    public async Task After_Google_asks_for_a_check_no_call_is_made_for_a_while()
    {
        var (client, _) = await SignedInAsync();
        _google.Override = _ => FakeGemini.Redirect("https://www.google.com/sorry/index");
        Assert.Equal("blocked", (await AddAsync(client)).Body.GetProperty("reason").GetString());
        var calls = _google.Requests.Count;

        Assert.Equal("blocked", (await AddAsync(client)).Body.GetProperty("reason").GetString());

        Assert.Equal(calls, _google.Requests.Count);
    }

    [Fact]
    public async Task Without_a_Google_sign_in_the_answer_asks_for_one_and_Google_is_not_called()
    {
        var (client, _) = await SignedInAsync(withGoogle: false);

        var (status, body) = await AddAsync(client);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("no-session", body.GetProperty("reason").GetString());
        Assert.Empty(_google.Requests);
    }

    [Fact]
    public async Task A_post_without_the_pages_token_is_refused_before_Google_is_called()
    {
        var (client, _) = await SignedInAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await AddAsync(client, withToken: false)).Status);
        Assert.Empty(_google.Requests);
    }

    [Fact]
    public async Task A_sign_in_address_that_is_not_this_Multiplex_is_never_opened()
    {
        _google.AuthorizeOrigin = "https://elsewhere.example.test";
        var (client, _) = await SignedInAsync();

        var (status, body) = await AddAsync(client);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("changed", body.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_session_Google_refuses_is_renewed_once_and_the_add_goes_on()
    {
        var (client, _) = await SignedInAsync();
        var renewed = FakeGemini.Session with { Cookie = FakeGemini.Session.Cookie.Replace("sid-1", "sid-2") };
        _refresher.Result = renewed.ToJson();
        _google.Override = r => r.RequestUri!.AbsolutePath == "/app" && !r.Headers.GetValues("Cookie").Single().Contains("sid-2")
            ? FakeGemini.Redirect("https://accounts.google.com/ServiceLogin") : null;

        Assert.Equal(HttpStatusCode.OK, (await AddAsync(client)).Status);
        Assert.Single(_refresher.Calls);
    }

    [Fact]
    public async Task A_session_that_cannot_be_renewed_asks_for_a_new_sign_in()
    {
        var (client, _) = await SignedInAsync();
        _refresher.Result = null;
        _google.Override = _ => FakeGemini.Redirect("https://accounts.google.com/ServiceLogin");

        Assert.Equal("signed-out", (await AddAsync(client)).Body.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task The_add_writes_one_log_line_without_secrets()
    {
        var (client, _) = await SignedInAsync();

        await AddAsync(client);

        var line = Assert.Single(_host.Logs.Entries, e => e.AllText.Contains($"Add to Gemini for {Slug}")).AllText;
        Assert.Contains("StartLinkingSession 200", line);
        Assert.Contains("ended notice opened", line);
        Assert.DoesNotContain(_host.Logs.Entries, e => e.AllText.Contains("sap-1") || e.AllText.Contains("st-1") || e.AllText.Contains(FakeGemini.LinkToken));
    }

    [Fact]
    public async Task The_page_names_the_account_and_forget_removes_the_sign_in()
    {
        var (client, owner) = await SignedInAsync();
        var profile = _host.Get<SignInPaths>().AccountProfile(owner, Account.Site, Account.AccountId);
        var (_, html) = await client.GetAsync("/agents/gemini");
        Assert.Contains(FakeGemini.Email, html);

        await PressAsync(client, "/agents/gemini", "Forget", html);

        Assert.Null(await _host.Get<GeminiAccounts>().AccountAsync(owner, Ct));
        Assert.False(Directory.Exists(profile));
    }

    [Fact]
    public async Task The_page_says_what_Google_allows_and_a_failed_Continue_says_what_to_do()
    {
        const string work = "someone@company.example";
        var (client, owner) = await SignedInAsync(withGoogle: false);
        await _host.Get<SiteAccountIndex>().UpsertAsync(owner, new SiteAccount("googlemaps", work, [work], ""), Ct);
        await _host.Get<SiteSessionStore>().SetAsync(owner, "googlemaps", work, "{}", Ct);
        Directory.CreateDirectory(_host.Get<SignInPaths>().AccountProfile(owner, "googlemaps", work));
        _refresher.Failure = new SiteRefreshException("neither");

        var (_, html) = await client.GetAsync("/agents/gemini");
        var failed = await client.Http.PostAsync("/agents/gemini?handler=Continue",
            new FormUrlEncodedContent([new("__RequestVerificationToken", TokenOf(html)), new("account", work)]));
        var message = WebUtility.HtmlDecode(await failed.Content.ReadAsStringAsync());

        Assert.Contains("not available on a work or school account", html);
        Assert.Contains("Only if this is a personal account", html);
        Assert.Contains($"Gemini did not open for {work}", message);
        Assert.Contains("use a personal one", message);
    }

    [Fact]
    public async Task Forget_keeps_the_Google_profile_another_service_still_uses()
    {
        var (client, owner) = await SignedInAsync();
        await _host.Get<SiteAccountIndex>().UpsertAsync(owner, Account with { Site = "googlemaps" }, Ct);
        var (_, html) = await client.GetAsync("/agents/gemini");

        await PressAsync(client, "/agents/gemini", "Forget", html);

        Assert.True(Directory.Exists(_host.Get<SignInPaths>().AccountProfile(owner, Account.Site, Account.AccountId)));
        Assert.Contains($"Continue as {FakeGemini.Email}", WebUtility.HtmlDecode((await SeedMapsAsync(client, owner)).Html));
    }

    private async Task<(HttpResponseMessage Response, string Html)> SeedMapsAsync(ConnectClient client, string owner)
    {
        await _host.Get<SiteSessionStore>().SetAsync(owner, "googlemaps", Account.AccountId, "{}", Ct);
        return await client.GetAsync("/agents/gemini");
    }

    [Fact]
    public async Task Starting_a_sign_in_opens_the_live_page_for_this_person_only()
    {
        var (client, _) = await SignedInAsync(withGoogle: false);
        var (friend, _) = await SignedInAsync(TestPeople.Friend, withGoogle: false);
        var (_, html) = await client.GetAsync("/agents/gemini");

        var started = await PressAsync(client, "/agents/gemini", "Start", html);

        var live = started.Headers.Location!.OriginalString;
        Assert.StartsWith("/connect/gemini/live?a=", live);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(live)).Response.StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await friend.GetAsync(live)).Response.StatusCode);
    }

    [Fact]
    public async Task A_linked_persons_Google_sign_in_for_Gemini_is_kept_in_their_Bitwarden()
    {
        var access = new BitwardenAccess("0.token.secret:key", Guid.NewGuid());
        var (client, owner) = await SignedInAsync();

        await _host.Get<BitwardenLinking>().LinkAsync(owner, access, Ct);

        Assert.NotNull(await _vaults.For(access).GetAsync(SecretKeys.Session("gemini", FakeGemini.Email), Ct));
        Assert.Equal((false, false), await ListedAsync(client));
        _vaults.For(access).Failure = new SecretVaultException("Bitwarden is down.");
        Assert.Equal("bitwarden", (await AddAsync(client)).Body.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("https://gemini.google.com/app", true)]
    [InlineData("https://gemini.google.com.example.test/app", false)]
    [InlineData("https://accounts.google.com/ServiceLogin", false)]
    public void Only_Geminis_own_page_says_who_is_signed_in(string url, bool expected) => Assert.Equal(expected, GeminiSignInDefinition.IsGeminiPage(url));

    [Fact]
    public void The_app_starts_with_the_Gemini_sign_in_in_the_Google_group()
    {
        using var app = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>();

        Assert.Contains("googlemaps", app.Services.GetRequiredService<SignInPaths>().SitesSharingSignIn("gemini"));
        Assert.IsType<ChatGptSignInCompleter>(app.Services.GetRequiredService<IAuthorizationCompleter>());
    }
}
