using System.Net;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Multiplex.Tests.Identity;
using Multiplex.Tests.SignIn;

namespace Multiplex.Tests.Auth;

/// <summary>
/// Every request to <c>/oauth/authorize</c> leaves one Information line (#407): which client, which service, and what
/// happened, including a sign-in that stops at the Microsoft redirect. Nothing secret is ever in it.
/// </summary>
public sealed class AuthorizeRequestLogTests : IDisposable
{
    private const string ClientName = "Claude Log Test";

    private readonly MicrosoftTestApp _app = new();

    public void Dispose() => _app.Dispose();

    private LogEntry[] AuthorizeEntries() =>
        [.. _app.Logs.Entries.Where(e => e.Message.StartsWith("Sign-in start page requested", StringComparison.Ordinal))];

    private static void AssertNoSecrets(LogEntry entry, OAuthDriver.Pkce pkce, IDictionary<string, string?> parameters)
    {
        Assert.DoesNotContain(pkce.Challenge, entry.AllText);
        Assert.DoesNotContain(pkce.Verifier, entry.AllText);
        Assert.DoesNotContain(parameters["state"]!, entry.AllText);
        Assert.DoesNotContain("code_challenge", entry.AllText);
    }

    private static string Url(IDictionary<string, string?> parameters) =>
        QueryHelpers.AddQueryString("/oauth/authorize", parameters.Where(p => p.Value is not null));

    [Fact]
    public async Task A_request_sent_on_to_the_Microsoft_sign_in_is_logged_with_the_client_and_service()
    {
        var driver = new OAuthDriver(_app);
        var clientId = await driver.RegisterAsync(name: ClientName);
        var pkce = OAuthDriver.NewPkce();
        var parameters = OAuthDriver.AuthorizeParameters(clientId, pkce);
        parameters["state"] = "state-that-must-not-be-logged";

        var response = await _app.Browser().GetAsync(Url(parameters));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith(FakeMicrosoft.AuthorizationEndpoint, response.Headers.Location!.AbsoluteUri);
        var entry = Assert.Single(AuthorizeEntries());
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains(clientId, entry.Message);
        Assert.Contains(ClientName, entry.Message);
        Assert.Contains(AuthTestApp.TripItResource, entry.Message);
        Assert.Contains("scope \"tripit\"", entry.Message);
        Assert.Contains("sent to the Microsoft sign-in", entry.Message);
        AssertNoSecrets(entry, pkce, parameters);
    }

    [Fact]
    public async Task A_signed_in_request_that_starts_an_authorization_is_logged_once()
    {
        var driver = new OAuthDriver(_app);
        var clientId = await driver.RegisterAsync(name: ClientName);
        var pkce = OAuthDriver.NewPkce();
        var parameters = OAuthDriver.AuthorizeParameters(clientId, pkce);

        await driver.StartAsync(parameters);

        var entry = Assert.Single(AuthorizeEntries());
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains(clientId, entry.Message);
        Assert.Contains(ClientName, entry.Message);
        Assert.Contains("authorization started", entry.Message);
        AssertNoSecrets(entry, pkce, parameters);
    }

    [Fact]
    public async Task A_signed_in_request_that_is_refused_is_logged_with_the_reason()
    {
        var driver = new OAuthDriver(_app);
        var clientId = await driver.RegisterAsync(name: ClientName);
        var pkce = OAuthDriver.NewPkce();
        var parameters = OAuthDriver.AuthorizeParameters(clientId, pkce, resource: AuthTestApp.BaseUrl + "/nothing/mcp");

        await driver.AuthorizeAsync(parameters);

        var entry = Assert.Single(AuthorizeEntries());
        Assert.Contains(clientId, entry.Message);
        Assert.Contains("refused: invalid_target", entry.Message);
        AssertNoSecrets(entry, pkce, parameters);
    }

    [Fact]
    public async Task A_request_from_an_unknown_client_is_logged_without_a_name()
    {
        var driver = new OAuthDriver(_app);
        var pkce = OAuthDriver.NewPkce();
        var parameters = OAuthDriver.AuthorizeParameters("no-such-client", pkce);

        await driver.AuthorizeAsync(parameters);

        var entry = Assert.Single(AuthorizeEntries());
        Assert.Contains("client \"no-such-client\" (unknown client)", entry.Message);
        Assert.Contains("refused: The client is not registered", entry.Message);
    }

    [Fact]
    public async Task A_request_that_is_not_a_page_load_is_logged_as_refused()
    {
        var driver = new OAuthDriver(_app);
        var clientId = await driver.RegisterAsync(name: ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, Url(OAuthDriver.AuthorizeParameters(clientId, OAuthDriver.NewPkce())));
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "image");

        var response = await _app.Browser().SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var entry = Assert.Single(AuthorizeEntries());
        Assert.Contains("refused with 401", entry.Message);
    }

    [Fact]
    public async Task A_rate_limited_request_is_logged_as_refused()
    {
        using var app = new MicrosoftTestApp { ExtraSettings = { ["Multiplex:Auth:AuthorizePermitLimit"] = "1" } };
        var driver = new OAuthDriver(app);
        var clientId = await driver.RegisterAsync(name: ClientName);
        var url = Url(OAuthDriver.AuthorizeParameters(clientId, OAuthDriver.NewPkce()));
        var browser = app.Browser();

        await browser.GetAsync(url);
        var limited = await browser.GetAsync(url);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        var entries = app.Logs.Entries.Where(e => e.Message.StartsWith("Sign-in start page requested", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, entries.Length);
        Assert.Contains(clientId, entries[1].Message);
        Assert.Contains("refused with 429", entries[1].Message);
    }

    [Fact]
    public async Task A_request_when_the_Microsoft_sign_in_is_not_set_up_is_logged_as_refused()
    {
        using var app = new MicrosoftTestApp { ExtraSettings = { [Multiplex.Server.Identity.MultiplexIdentity.ClientIdKey] = "" } };
        var driver = new OAuthDriver(app);
        var clientId = await driver.RegisterAsync(name: ClientName);

        var response = await app.Browser().GetAsync(Url(OAuthDriver.AuthorizeParameters(clientId, OAuthDriver.NewPkce())));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var entry = Assert.Single(app.Logs.Entries.Where(e => e.Message.StartsWith("Sign-in start page requested", StringComparison.Ordinal)));
        Assert.Contains(ClientName, entry.Message);
        Assert.Contains("not configured", entry.Message);
    }

    [Theory]
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    [InlineData("\u202E")]
    public async Task Unicode_line_breaks_and_direction_marks_are_replaced(string mark)
    {
        var driver = new OAuthDriver(_app);
        var clientId = await driver.RegisterAsync(name: ClientName);
        var parameters = OAuthDriver.AuthorizeParameters(clientId, OAuthDriver.NewPkce());
        parameters["scope"] = $"tripit{mark}forged";

        await _app.Browser().GetAsync(Url(parameters));

        var entry = Assert.Single(AuthorizeEntries());
        Assert.DoesNotContain(mark, entry.Message, StringComparison.Ordinal);
        Assert.Contains("scope \"tripit?forged\"", entry.Message);
    }

    [Fact]
    public async Task A_value_that_imitates_an_outcome_stays_inside_its_quotes()
    {
        var driver = new OAuthDriver(_app);
        var clientId = await driver.RegisterAsync(name: ClientName);
        var parameters = OAuthDriver.AuthorizeParameters(clientId, OAuthDriver.NewPkce());
        parameters["scope"] = "x\": authorization started";

        await _app.Browser().GetAsync(Url(parameters));

        var entry = Assert.Single(AuthorizeEntries());
        Assert.Contains("scope \"x\\\": authorization started\"", entry.Message);
        Assert.EndsWith("sent to the Microsoft sign-in.", entry.Message);
    }

    [Fact]
    public async Task Values_a_caller_controls_cannot_forge_log_lines()
    {
        var driver = new OAuthDriver(_app);
        var clientId = await driver.RegisterAsync(name: ClientName);
        var parameters = OAuthDriver.AuthorizeParameters(clientId, OAuthDriver.NewPkce());
        parameters["scope"] = "tripit\nSign-in start page requested: forged" + new string('x', 500);

        await _app.Browser().GetAsync(Url(parameters));

        var entry = Assert.Single(AuthorizeEntries());
        Assert.DoesNotContain('\n', entry.Message);
        Assert.True(entry.Message.Length < 900, $"{entry.Message.Length} characters");
    }
}
