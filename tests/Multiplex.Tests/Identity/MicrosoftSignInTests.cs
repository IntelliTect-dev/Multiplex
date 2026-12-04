using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Tests.Auth;

namespace Multiplex.Tests.Identity;

/// <summary>
/// Signing in to Multiplex with Microsoft, end to end through the app's real OpenID Connect handler
/// against <see cref="FakeMicrosoft"/>: Claude starts connecting, the person is sent to Microsoft from
/// inside <c>/oauth/authorize</c>, comes back, and is let in only with a verified, allowlisted email.
/// </summary>
public sealed class MicrosoftSignInTests : IDisposable
{
    private MicrosoftTestApp _app = new();

    public void Dispose() => _app.Dispose();

    /// <summary>Registers a client and returns an authorize URL for TripIt, as Claude would build it.</summary>
    private async Task<string> AuthorizeUrlAsync()
    {
        var driver = new OAuthDriver(_app);
        var clientId = await driver.RegisterAsync();
        return QueryHelpers.AddQueryString("/oauth/authorize",
            OAuthDriver.AuthorizeParameters(clientId, OAuthDriver.NewPkce()).Where(p => p.Value is not null));
    }

    /// <summary>Starts connecting in <paramref name="browser"/>; returns Microsoft's sign-in request.</summary>
    private static async Task<(Uri SignIn, Dictionary<string, string> Query)> ChallengeAsync(HttpClient browser, string authorize)
    {
        var response = await browser.GetAsync(authorize);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var signIn = response.Headers.Location!;
        return (signIn, QueryHelpers.ParseQuery(signIn.Query).ToDictionary(kv => kv.Key, kv => kv.Value.ToString()));
    }

    /// <summary>Microsoft sends the browser back with a code, as after the person signed in there.</summary>
    private static Task<HttpResponseMessage> ReturnFromMicrosoftAsync(HttpClient browser, Dictionary<string, string> signIn) =>
        browser.GetAsync($"/signin-microsoft?code=microsoft-code&state={Uri.EscapeDataString(signIn["state"])}");

    /// <summary>Microsoft sends the browser back with an error, as when the person declined there.</summary>
    private static Task<HttpResponseMessage> ReturnErrorFromMicrosoftAsync(HttpClient browser, Dictionary<string, string> signIn, string error, string description) =>
        browser.GetAsync($"/signin-microsoft?error={Uri.EscapeDataString(error)}&error_description={Uri.EscapeDataString(description)}&state={Uri.EscapeDataString(signIn["state"])}");

    /// <summary>The link a failure page offers, as the browser would follow it.</summary>
    private static string Link(string html) =>
        WebUtility.HtmlDecode(Regex.Match(html, "<a class=\"button\" href=\"([^\"]*)\"").Groups[1].Value);

    [Fact]
    public async Task Connecting_without_a_sign_in_sends_the_person_to_Microsoft_from_authorize()
    {
        var (signIn, query) = await ChallengeAsync(_app.Browser(), await AuthorizeUrlAsync());

        Assert.StartsWith(FakeMicrosoft.AuthorizationEndpoint, signIn.AbsoluteUri);
        Assert.Equal(FakeMicrosoft.ClientId, query["client_id"]);
        // From the configured public address, never the request's own host or scheme.
        Assert.Equal(AuthTestApp.BaseUrl + "/signin-microsoft", query["redirect_uri"]);
        Assert.Equal("code", query["response_type"]);
        // Back as a top-level GET (query is the code flow's default), so the Lax correlation cookie comes along.
        Assert.True(!query.TryGetValue("response_mode", out var mode) || mode == "query", $"response_mode={mode}");
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("select_account", query["prompt"]);
        Assert.Contains("email", query["scope"].Split(' '));
    }

    [Fact]
    public async Task An_allowlisted_verified_email_is_signed_in_and_goes_on_to_the_connect_page()
    {
        var browser = _app.Browser();
        var authorize = await AuthorizeUrlAsync();
        var (_, signIn) = await ChallengeAsync(browser, authorize);
        _app.Microsoft.NextIdToken = _app.Microsoft.IdToken(signIn["nonce"], TestPeople.Owner, verified: true);

        var back = await ReturnFromMicrosoftAsync(browser, signIn);

        Assert.True(back.StatusCode == HttpStatusCode.Redirect,
            $"HTTP {(int)back.StatusCode}; log:\n{string.Join("\n", _app.Logs.Entries.Where(e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Information && !e.Category.StartsWith("Microsoft.AspNetCore.Hosting")).Select(e => $"{e.Level} {e.Category}: {e.Message}"))}");
        Assert.Equal(authorize, back.Headers.Location!.OriginalString);
        var redemption = Assert.Single(_app.Microsoft.Redemptions);
        Assert.Equal(AuthTestApp.BaseUrl + "/signin-microsoft", redemption["redirect_uri"]);
        Assert.False(string.IsNullOrEmpty(redemption["code_verifier"]));

        // Signed in now: authorize goes on to the connect page instead of to Microsoft.
        var again = await browser.GetAsync(authorize);
        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        Assert.StartsWith("/connect/tripit?p=", again.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task A_personal_Microsoft_account_signs_in_the_same_way()
    {
        var browser = _app.Browser();
        var authorize = await AuthorizeUrlAsync();
        var (_, signIn) = await ChallengeAsync(browser, authorize);
        // As Microsoft sends it: xms_edov is for Entra ID only, so a personal account never carries it (#80, N2).
        _app.Microsoft.NextIdToken = _app.Microsoft.IdToken(signIn["nonce"], TestPeople.Owner, verified: null, tenant: FakeMicrosoft.PersonalTenant);

        var back = await ReturnFromMicrosoftAsync(browser, signIn);

        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        Assert.StartsWith("/connect/tripit?p=", (await browser.GetAsync(authorize)).Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task An_email_Microsoft_does_not_vouch_for_is_refused_even_on_the_list(bool? verified)
    {
        var browser = _app.Browser();
        var authorize = await AuthorizeUrlAsync();
        var (_, signIn) = await ChallengeAsync(browser, authorize);
        _app.Microsoft.NextIdToken = _app.Microsoft.IdToken(signIn["nonce"], TestPeople.Owner, verified);

        var back = await ReturnFromMicrosoftAsync(browser, signIn);

        Assert.Equal(HttpStatusCode.Forbidden, back.StatusCode);
        Assert.Contains("did not confirm", await back.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync(authorize)).StatusCode);
        Assert.StartsWith(FakeMicrosoft.AuthorizationEndpoint, (await browser.GetAsync(authorize)).Headers.Location!.AbsoluteUri);
    }

    [Fact]
    public async Task An_email_not_on_the_list_is_refused()
    {
        var browser = _app.Browser();
        var authorize = await AuthorizeUrlAsync();
        var (_, signIn) = await ChallengeAsync(browser, authorize);
        _app.Microsoft.NextIdToken = _app.Microsoft.IdToken(signIn["nonce"], "stranger@example.test", verified: true);

        var back = await ReturnFromMicrosoftAsync(browser, signIn);

        Assert.Equal(HttpStatusCode.Forbidden, back.StatusCode);
        var html = await back.Content.ReadAsStringAsync();
        Assert.Contains("not allowed", html);
        Assert.DoesNotContain(TestPeople.Owner, html);
    }

    [Fact]
    public async Task A_token_whose_issuer_is_not_its_own_tenant_is_refused()
    {
        var browser = _app.Browser();
        var authorize = await AuthorizeUrlAsync();
        var (_, signIn) = await ChallengeAsync(browser, authorize);
        _app.Microsoft.NextIdToken = _app.Microsoft.IdToken(signIn["nonce"], TestPeople.Owner, verified: true,
            issuerTenant: "11111111-1111-1111-1111-111111111111");

        var back = await ReturnFromMicrosoftAsync(browser, signIn);

        Assert.Equal(HttpStatusCode.BadRequest, back.StatusCode);
        Assert.StartsWith(FakeMicrosoft.AuthorizationEndpoint, (await browser.GetAsync(authorize)).Headers.Location!.AbsoluteUri);
    }

    [Fact]
    public async Task Once_bound_the_address_admits_only_the_account_that_first_signed_in_with_it()
    {
        var first = _app.Browser();
        var authorize = await AuthorizeUrlAsync();
        var (_, signIn) = await ChallengeAsync(first, authorize);
        _app.Microsoft.NextIdToken = _app.Microsoft.IdToken(signIn["nonce"], TestPeople.Owner, verified: true);
        Assert.Equal(HttpStatusCode.Redirect, (await ReturnFromMicrosoftAsync(first, signIn)).StatusCode);

        // The same address, verified, but from a different Microsoft account (it changed hands).
        var other = _app.Browser();
        var (_, otherSignIn) = await ChallengeAsync(other, authorize);
        _app.Microsoft.NextIdToken = _app.Microsoft.IdToken(otherSignIn["nonce"], TestPeople.Owner, verified: true,
            objectId: "00000000-0000-0000-0000-00000000beef");

        Assert.Equal(HttpStatusCode.Forbidden, (await ReturnFromMicrosoftAsync(other, otherSignIn)).StatusCode);
    }

    /// <summary>Signs <paramref name="email"/> in through Microsoft in <paramref name="browser"/>; returns the callback's response.</summary>
    private async Task<HttpResponseMessage> SignInAsync(HttpClient browser, string email = TestPeople.Owner)
    {
        var (_, signIn) = await ChallengeAsync(browser, await AuthorizeUrlAsync());
        _app.Microsoft.NextIdToken = _app.Microsoft.IdToken(signIn["nonce"], email, verified: true);
        var back = await ReturnFromMicrosoftAsync(browser, signIn);
        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        return back;
    }

    /// <summary>The home page as an internet request (through a tunnel), so only a sign-in lets it through.</summary>
    private static async Task<HttpResponseMessage> HomeThroughTunnelAsync(HttpClient browser)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("X-Forwarded-For", "203.0.113.7");
        return await browser.SendAsync(request);
    }

    [Fact]
    public async Task The_sign_in_cookie_is_httponly_lax_secure_and_lasts_seven_days()
    {
        var back = await SignInAsync(_app.Browser());

        var cookie = Assert.Single(back.Headers.GetValues("Set-Cookie"), c => c.StartsWith("multiplex_session=", StringComparison.Ordinal));
        var attributes = cookie.Split(';', StringSplitOptions.TrimEntries).Skip(1).ToList();
        Assert.Contains("httponly", attributes, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("secure", attributes, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", attributes, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("path=/", attributes, StringComparer.OrdinalIgnoreCase);
        var expires = DateTimeOffset.Parse(attributes.Single(a => a.StartsWith("expires=", StringComparison.OrdinalIgnoreCase))["expires=".Length..]);
        Assert.InRange(expires - _app.Clock.GetUtcNow(), TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1), TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task The_sign_in_lifetime_comes_from_configuration()
    {
        _app.Dispose();
        _app = new MicrosoftTestApp
        {
            ExtraSettings = { [Multiplex.Server.Identity.MultiplexIdentity.SignInLifetimeKey] = "1.00:00:00" },
        };
        var browser = _app.Browser();
        var back = await SignInAsync(browser);

        var cookie = Assert.Single(back.Headers.GetValues("Set-Cookie"), c => c.StartsWith("multiplex_session=", StringComparison.Ordinal));
        var expires = DateTimeOffset.Parse(cookie.Split(';', StringSplitOptions.TrimEntries)
            .Single(a => a.StartsWith("expires=", StringComparison.OrdinalIgnoreCase))["expires=".Length..]);
        Assert.InRange(expires - _app.Clock.GetUtcNow(), TimeSpan.FromDays(1) - TimeSpan.FromMinutes(1), TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1));

        _app.Clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.Redirect, (await HomeThroughTunnelAsync(browser)).StatusCode);
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-1.00:00:00")]
    [InlineData("seven days")]
    public void A_bad_sign_in_lifetime_stops_the_server_at_startup(string lifetime)
    {
        using var app = new MicrosoftTestApp { ExtraSettings = { [Multiplex.Server.Identity.MultiplexIdentity.SignInLifetimeKey] = lifetime } };

        var failure = Assert.ThrowsAny<Exception>(() => app.Browser());
        Assert.Contains("SignInLifetime", failure.ToString());
    }

    [Fact]
    public async Task A_sign_in_lasts_seven_days_however_much_it_is_used()
    {
        var browser = _app.Browser();
        await SignInAsync(browser);
        Assert.Equal(HttpStatusCode.OK, (await HomeThroughTunnelAsync(browser)).StatusCode);

        _app.Clock.Advance(TimeSpan.FromDays(6));
        Assert.Equal(HttpStatusCode.OK, (await HomeThroughTunnelAsync(browser)).StatusCode);
        _app.Clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1));

        var expired = await HomeThroughTunnelAsync(browser);
        Assert.Equal(HttpStatusCode.Redirect, expired.StatusCode);
        Assert.StartsWith(FakeMicrosoft.AuthorizationEndpoint, expired.Headers.Location!.AbsoluteUri);
    }

    [Fact]
    public async Task A_signed_in_browser_is_shut_out_as_soon_as_its_person_leaves_the_list()
    {
        var browser = _app.Browser();
        await SignInAsync(browser);
        Assert.Equal(HttpStatusCode.OK, (await HomeThroughTunnelAsync(browser)).StatusCode);
        var config = _app.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();

        config[Multiplex.Server.Identity.AllowedPeople.Key] = TestPeople.Friend;
        var after = await HomeThroughTunnelAsync(browser);

        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
        Assert.StartsWith(FakeMicrosoft.AuthorizationEndpoint, after.Headers.Location!.AbsoluteUri);
    }

    [Fact]
    public async Task Signing_out_forgets_the_sign_in_on_this_browser()
    {
        var browser = _app.Browser();
        await SignInAsync(browser);

        var signOut = await browser.PostAsync("/signout", null);

        Assert.Equal(HttpStatusCode.SeeOther, signOut.StatusCode);
        Assert.Equal("/", signOut.Headers.Location!.OriginalString);
        Assert.StartsWith(FakeMicrosoft.AuthorizationEndpoint, (await HomeThroughTunnelAsync(browser)).Headers.Location!.AbsoluteUri);
    }

    public enum BadToken { OtherAudience, UnknownKey, OtherTenantsKey, WrongNonce, PersonalTenantFromAnotherIssuer, PersonalTenantWithAnotherTenantsKey }

    [Theory]
    [InlineData(BadToken.OtherAudience)]
    [InlineData(BadToken.UnknownKey)]
    [InlineData(BadToken.OtherTenantsKey)]
    [InlineData(BadToken.WrongNonce)]
    [InlineData(BadToken.PersonalTenantFromAnotherIssuer)]
    [InlineData(BadToken.PersonalTenantWithAnotherTenantsKey)]
    public async Task An_ID_token_that_is_not_for_this_app_this_sign_in_or_signed_by_its_tenants_key_is_refused(BadToken bad)
    {
        var browser = _app.Browser();
        var (_, signIn) = await ChallengeAsync(browser, await AuthorizeUrlAsync());
        var microsoft = _app.Microsoft;
        microsoft.NextIdToken = bad switch
        {
            BadToken.OtherAudience => microsoft.IdToken(signIn["nonce"], TestPeople.Owner, true, audience: "some-other-app"),
            BadToken.UnknownKey => microsoft.IdToken(signIn["nonce"], TestPeople.Owner, true, signWith: microsoft.UnknownKey),
            BadToken.OtherTenantsKey => microsoft.IdToken(signIn["nonce"], TestPeople.Owner, true, signWith: microsoft.OtherTenantKey),
            // A work tenant claiming to be the personal-accounts tenant, to skip xms_edov.
            BadToken.PersonalTenantFromAnotherIssuer => microsoft.IdToken(signIn["nonce"], TestPeople.Owner, null,
                tenant: FakeMicrosoft.PersonalTenant, issuerTenant: FakeMicrosoft.OtherTenant),
            BadToken.PersonalTenantWithAnotherTenantsKey => microsoft.IdToken(signIn["nonce"], TestPeople.Owner, null,
                tenant: FakeMicrosoft.PersonalTenant, signWith: microsoft.OtherTenantKey),
            _ => microsoft.IdToken("not-the-nonce-sent", TestPeople.Owner, true),
        };

        var back = await ReturnFromMicrosoftAsync(browser, signIn);

        Assert.Equal(HttpStatusCode.BadRequest, back.StatusCode);
        Assert.Empty(await _app.Services.GetRequiredService<Multiplex.Server.Auth.Store.IAuthStore>()
            .ReadAsync(s => s.People.Keys.ToList(), CancellationToken.None));
        Assert.StartsWith(FakeMicrosoft.AuthorizationEndpoint, (await HomeThroughTunnelAsync(browser)).Headers.Location!.AbsoluteUri);
    }

    [Fact]
    public async Task When_Microsoft_refuses_to_redeem_the_code_the_log_says_why_and_the_person_is_told_to_try_again()
    {
        var browser = _app.Browser();
        var (_, signIn) = await ChallengeAsync(browser, await AuthorizeUrlAsync());
        _app.Microsoft.NextTokenError = ("invalid_client", "AADSTS7000215: Invalid client secret provided.");

        var back = await ReturnFromMicrosoftAsync(browser, signIn);

        Assert.Equal(HttpStatusCode.BadRequest, back.StatusCode);
        var html = await back.Content.ReadAsStringAsync();
        Assert.Contains("did not finish", html);
        Assert.DoesNotContain("declined", html);
        var logged = string.Join("\n", _app.Logs.Entries.Select(e => e.Message));
        Assert.Contains("invalid_client", logged);
        Assert.Contains("AADSTS7000215", logged);
        Assert.DoesNotContain("test-client-secret", logged);
    }

    [Theory]
    // A work or school account that cancels "Permissions requested", as on the owner's phone (#112).
    [InlineData("consent_required", "AADSTS65004: User declined to consent to access the app. Trace ID: 0 Correlation ID: 0 Timestamp: 2026-11-21 04:11:49Z")]
    // A personal account that answers No.
    [InlineData("access_denied", "The user has denied access to the scope requested by the client application.")]
    public async Task When_the_person_declines_Microsofts_permission_request_the_page_says_so_and_links_to_a_fresh_start(string error, string description)
    {
        var browser = _app.Browser();
        var authorize = await AuthorizeUrlAsync();
        var (_, signIn) = await ChallengeAsync(browser, authorize);

        var back = await ReturnErrorFromMicrosoftAsync(browser, signIn, error, description);

        Assert.Equal(HttpStatusCode.BadRequest, back.StatusCode);
        var html = await back.Content.ReadAsStringAsync();
        Assert.Contains("declined", html);
        Assert.Contains("Accept", html);
        Assert.Equal(authorize, Link(html));
        Assert.DoesNotContain("go back", html, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // Admin approval is needed: the person could not have chosen Accept (review of #112).
    [InlineData("access_denied", "AADSTS90094: An administrator of Contoso has set a policy that prevents you from granting Multiplex the permissions it is requesting.")]
    [InlineData("consent_required", "AADSTS65001: The user or administrator has not consented to use the application.")]
    public async Task A_refusal_the_person_could_not_have_accepted_is_not_called_declined(string error, string description)
    {
        var browser = _app.Browser();
        var (_, signIn) = await ChallengeAsync(browser, await AuthorizeUrlAsync());

        var back = await ReturnErrorFromMicrosoftAsync(browser, signIn, error, description);

        Assert.Equal(HttpStatusCode.BadRequest, back.StatusCode);
        var html = await back.Content.ReadAsStringAsync();
        Assert.Contains("did not finish", html);
        Assert.DoesNotContain("declined", html);
        Assert.DoesNotContain("Accept", html);
    }

    [Theory]
    // Paths a browser could read as another site: a tab or line break is stripped from a URL, and a
    // backslash read as a slash, leaving "//elsewhere.example/" (review of #112).
    [InlineData("/%09/elsewhere.example/")]
    [InlineData("/%0A/elsewhere.example/")]
    [InlineData("/%5C/elsewhere.example/")]
    public async Task A_sign_in_started_from_a_path_a_browser_could_read_as_another_site_never_returns_off_this_server(string path)
    {
        var browser = _app.Browser();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Forwarded-For", "203.0.113.7");
        var challenge = await browser.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        var signIn = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query).ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
        _app.Microsoft.NextIdToken = _app.Microsoft.IdToken(signIn["nonce"], TestPeople.Owner, verified: true);

        var back = await ReturnFromMicrosoftAsync(browser, signIn);

        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        var location = back.Headers.NonValidated["Location"].ToString();
        Assert.StartsWith("/", location);
        Assert.False(location.StartsWith("//", StringComparison.Ordinal), location);
        Assert.DoesNotContain(location, char.IsControl);
        Assert.DoesNotContain('\\', location);
    }

    [Fact]
    public async Task A_sign_in_reply_opened_again_links_to_a_fresh_sign_in_and_never_says_go_back()
    {
        // Back from a failure page reopens Microsoft's reply, whose one-time correlation cookie is spent (#112).
        var browser = _app.Browser();
        var authorize = await AuthorizeUrlAsync();
        var (_, signIn) = await ChallengeAsync(browser, authorize);
        await ReturnErrorFromMicrosoftAsync(browser, signIn, "consent_required", "AADSTS65004: User declined to consent to access the app.");

        var again = await ReturnFromMicrosoftAsync(browser, signIn);

        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        var html = await again.Content.ReadAsStringAsync();
        Assert.Contains("did not finish", html);
        Assert.DoesNotContain("declined", html);
        Assert.Contains("Back button", html);
        Assert.DoesNotContain("go back", html, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(authorize, Link(html));
    }

    [Theory]
    [InlineData("/oauth/authorize?client_id=a&state=b", "/oauth/authorize?client_id=a&state=b")]
    [InlineData("/", "/")]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("https://elsewhere.example/", "/")]
    [InlineData("//elsewhere.example/", "/")]
    [InlineData("/\\elsewhere.example/", "/")]
    [InlineData("oauth/authorize", "/")]
    // A browser strips tabs and line breaks from a URL and reads "\" as "/" (review of #112).
    [InlineData("/\t/elsewhere.example/", "/")]
    [InlineData("/\n/elsewhere.example/", "/")]
    [InlineData("/\r\\elsewhere.example/", "/")]
    [InlineData("/a\\b", "/")]
    [InlineData("/a\u007fb", "/")]
    public void The_fresh_start_link_is_only_ever_a_path_on_this_server(string? returnTo, string expected) =>
        Assert.Equal(expected, Multiplex.Server.Identity.MultiplexIdentity.StartAgainPath(returnTo));

    [Fact]
    public async Task Without_the_Microsoft_app_registration_nothing_outside_this_PC_can_sign_in()
    {
        using var app = new AuthTestApp();
        var driver = new OAuthDriver(app);
        var clientId = await driver.RegisterAsync();
        var browser = app.Client();

        var response = await browser.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize",
            OAuthDriver.AuthorizeParameters(clientId, OAuthDriver.NewPkce()).Where(p => p.Value is not null)));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("Sign-in is not set up", await response.Content.ReadAsStringAsync());
    }
}
