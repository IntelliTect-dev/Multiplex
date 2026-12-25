using System.Net;

namespace Multiplex.Sites.Pushover.Tests;

/// <summary>What creating an application and registering a device send, refuse and say when the outcome is unclear (#533).</summary>
public sealed class PushoverChangeTests
{
    private readonly FakePushover _site = new();
    private readonly CancellationToken _ct = CancellationToken.None;

    private PushoverClient Client() => new(_site.Client(), new Uri("https://pushover.test/"));

    private async Task<PushoverSession> SignedInAsync() =>
        Assert.IsType<PushoverSignInResult.SignedIn>(await Client().SignInAsync(FakePushover.Email, FakePushover.Password, null, _ct)).Session;

    private async Task<PushoverException> CreateFailsAsync(string? name = "Multiplex", string? url = null)
    {
        var session = await SignedInAsync();
        _site.Requests.Clear();
        return await Assert.ThrowsAsync<PushoverException>(() => Client().CreateApplicationAsync(session, name!, null, url, true, _ct));
    }

    [Fact]
    public async Task An_application_is_sent_as_the_browser_sends_it()
    {
        var session = await SignedInAsync();
        await Client().CreateApplicationAsync(session, " Multiplex ", " Alerts ", " https://example.com/a ", true, _ct);

        var body = Assert.Single(_site.Requests, r => r.Path == "/apps/create").Body;
        Assert.Contains("name=\"application[name]\"\r\n\r\nMultiplex\r\n", body);
        Assert.Contains("name=\"application[description]\"\r\n\r\nAlerts\r\n", body);
        Assert.Contains("name=\"application[url]\"\r\n\r\nhttps://example.com/a\r\n", body);
        Assert.Contains("name=\"application[icon]\"; filename=\"\"", body);
        Assert.Contains("name=\"application[terms_of_service]\"\r\n\r\n0\r\n", body);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    [InlineData("123456789012345678901234567890123456789012345678901")]
    public async Task A_name_that_does_not_fit_sends_nothing(string? name)
    {
        Assert.Equal(PushoverFailureKind.InvalidArgument, (await CreateFailsAsync(name)).Kind);
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public async Task A_name_of_fifty_characters_fits()
    {
        var name = new string('n', 50);
        Assert.Equal(name, (await Client().CreateApplicationAsync(await SignedInAsync(), name, null, null, true, _ct)).Name);
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("/pushover")] // an absolute file path on Linux
    [InlineData("file:///etc/hosts")]
    [InlineData("javascript:alert(1)")]
    public async Task A_url_that_is_no_web_address_sends_nothing(string url)
    {
        Assert.Equal(PushoverFailureKind.InvalidArgument, (await CreateFailsAsync(url: url)).Kind);
        Assert.Empty(_site.Requests);
    }

    public static TheoryData<Exception> Lost => [new HttpRequestException("reset"), new TaskCanceledException("timeout")];

    [Theory]
    [MemberData(nameof(Lost), DisableDiscoveryEnumeration = true)]
    public async Task A_create_with_no_answer_says_to_look_before_trying_again(Exception lost)
    {
        _site.Failure = ("/apps/create", lost);
        var e = await CreateFailsAsync();
        Assert.Equal(PushoverFailureKind.Unexpected, e.Kind);
        Assert.Contains("may have created the application \"Multiplex\"", e.Message);
        Assert.Contains("before you try again", e.Message);
        Assert.Single(_site.Requests, r => r.Path == "/apps/create");
    }

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    public async Task A_change_answered_with_a_server_error_may_have_been_made(int status)
    {
        _site.Refusal = ("/apps/create", (HttpStatusCode)status);
        var created = await CreateFailsAsync();
        Assert.Equal(PushoverFailureKind.Unexpected, created.Kind);
        Assert.Contains($"{status}. It may have created the application \"Multiplex\"", created.Message);

        var session = await SignedInAsync();
        _site.Refusal = ("/devices/register_browser", (HttpStatusCode)status);
        var registered = await Assert.ThrowsAsync<PushoverException>(() => Client().RegisterDesktopDeviceAsync(session, "Laptop", _ct));
        Assert.Contains($"{status}. It may have registered the device \"Laptop\"", registered.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task A_refused_create_does_not_claim_that_it_may_have_been_made(HttpStatusCode status)
    {
        _site.Refusal = ("/apps/create", status);
        var e = await CreateFailsAsync();
        Assert.Equal(PushoverFailureKind.Blocked, e.Kind);
        Assert.DoesNotContain("may have", e.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_created_application_whose_page_cannot_be_read_is_reported_as_created(bool refused)
    {
        if (refused) _site.Refusal = ("/apps/abc123", HttpStatusCode.TooManyRequests);
        else _site.Failure = ("/apps/abc123", new HttpRequestException("reset"));
        var e = await CreateFailsAsync();
        Assert.Contains("created the application \"Multiplex\"", e.Message);
        Assert.Contains("Do not create it again", e.Message);
        Assert.DoesNotContain("try again later", e.Message);
        Assert.Single(_site.Apps);
    }

    [Theory]
    [MemberData(nameof(Lost), DisableDiscoveryEnumeration = true)]
    public async Task A_registration_with_no_answer_says_to_look_before_trying_again(Exception lost)
    {
        var session = await SignedInAsync();
        _site.Failure = ("/devices/register_browser", lost);
        var e = await Assert.ThrowsAsync<PushoverException>(() => Client().RegisterDesktopDeviceAsync(session, "Laptop", _ct));
        Assert.Equal(PushoverFailureKind.Unexpected, e.Kind);
        Assert.Single(_site.Requests, r => r.Path == "/devices/register_browser");
        Assert.Contains("may have registered the device \"Laptop\"", e.Message);
        Assert.Contains("before you try again", e.Message);
    }

    [Theory]
    [MemberData(nameof(Lost), DisableDiscoveryEnumeration = true)]
    public async Task A_read_with_no_answer_claims_no_change(Exception lost)
    {
        var session = await SignedInAsync();
        _site.Failure = ("/", lost);
        var e = await Assert.ThrowsAsync<PushoverException>(() => Client().GetAccountAsync(session, _ct));
        Assert.Equal(PushoverFailureKind.Unexpected, e.Kind);
        Assert.DoesNotContain("may have", e.Message);
    }

    [Fact]
    public async Task A_blank_email_or_password_sends_nothing()
    {
        Assert.IsType<PushoverSignInResult.Failed>(await Client().SignInAsync(" ", FakePushover.Password, null, _ct));
        Assert.IsType<PushoverSignInResult.Failed>(await Client().SignInAsync(FakePushover.Email, "", null, _ct));
        Assert.Empty(_site.Requests);
    }

    [Fact]
    public async Task A_page_that_fails_is_not_read_as_an_empty_account()
    {
        var session = await SignedInAsync();
        _site.Block = HttpStatusCode.InternalServerError;
        var e = await Assert.ThrowsAsync<PushoverException>(() => Client().GetAccountAsync(session, _ct));
        Assert.Contains("500", e.Message);
    }
}
