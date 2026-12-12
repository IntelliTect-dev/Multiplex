namespace Multiplex.Sites.Pushover.Tests;

public sealed class PushoverClientTests
{
    private readonly FakePushover _site = new();
    private readonly CancellationToken _ct = CancellationToken.None;

    private PushoverClient Client() => new(_site.Client(), new Uri("https://pushover.test/"));

    private async Task<PushoverSession> SignedInAsync()
    {
        var result = await Client().SignInAsync(FakePushover.Email, FakePushover.Password, null, _ct);
        return Assert.IsType<PushoverSignInResult.SignedIn>(result).Session;
    }

    [Fact]
    public async Task SignIn_PostsTheFormWithItsTokenAndKeepsTheSessionCookies()
    {
        var session = await SignedInAsync();

        Assert.Equal(FakePushover.Email, session.Email);
        Assert.Equal(PushoverSession.AccountIdOf(FakePushover.UserKey), session.AccountId);
        Assert.Equal("signed-in-session", session.Cookies["ps7"]);
        // The stored session holds neither the password nor the user key.
        Assert.DoesNotContain(FakePushover.Password, session.ToJson());
        Assert.DoesNotContain(FakePushover.UserKey, session.ToJson());
        Assert.DoesNotContain("signed-in-session", session.ToString());
    }

    [Fact]
    public async Task SignIn_WrongPassword_IsAFailureInPushoversWords()
    {
        var result = await Client().SignInAsync(FakePushover.Email, "wrong", null, _ct);

        var failed = Assert.IsType<PushoverSignInResult.Failed>(result);
        Assert.Contains("Invalid e-mail address or password", failed.Message);
        Assert.DoesNotContain("wrong", failed.Message);
    }

    [Fact]
    public async Task SignIn_WithTwoFactor_AsksForTheCodeThenSignsInWithIt()
    {
        _site.TwoFactor = true;

        var asked = await Client().SignInAsync(FakePushover.Email, FakePushover.Password, null, _ct);
        Assert.IsType<PushoverSignInResult.NeedsTwoFactorCode>(asked);

        var signedIn = await Client().SignInAsync(FakePushover.Email, FakePushover.Password, FakePushover.TwoFactorCode, _ct);
        Assert.IsType<PushoverSignInResult.SignedIn>(signedIn);

        // A wrong code asks for the code again, in Pushover's words.
        var wrongCode = await Client().SignInAsync(FakePushover.Email, FakePushover.Password, "000000", _ct);
        Assert.Contains("Invalid code", Assert.IsType<PushoverSignInResult.NeedsTwoFactorCode>(wrongCode).Message);
    }

    [Fact]
    public async Task GetAccount_ListsDevicesAndApplicationsButNoKeys()
    {
        _site.Apps.Add(("Multiplex", "q7z2k9-multiplex"));
        var session = await SignedInAsync();

        var account = await Client().GetAccountAsync(session, _ct);

        var device = Assert.Single(account.Devices);
        Assert.Equal(new PushoverDevice("Pixel11", "Trial Period", "Pushover for Android 5.0.12", "6 days ago"), device);
        var app = Assert.Single(account.Applications);
        Assert.Equal("Multiplex", app.Name);
        Assert.Equal(new Uri("https://pushover.test/apps/q7z2k9-multiplex"), app.PageUrl);
    }

    [Fact]
    public async Task CreateApplication_WithoutAcceptingTheTerms_SendsNothing()
    {
        var session = await SignedInAsync();
        var before = _site.Requests.Count;

        var e = await Assert.ThrowsAsync<PushoverException>(() =>
            Client().CreateApplicationAsync(session, "Codi", null, null, acceptTerms: false, _ct));

        Assert.Equal(PushoverFailureKind.InvalidArgument, e.Kind);
        Assert.Contains("Terms of Service", e.Message);
        Assert.Equal(before, _site.Requests.Count);
    }

    [Fact]
    public async Task CreateApplication_PostsTheTickedTermsAndReturnsTheNewToken()
    {
        var session = await SignedInAsync();

        var app = await Client().CreateApplicationAsync(session, "Codi", "Notifications from Codi", null, acceptTerms: true, _ct);

        Assert.Equal("Codi", app.Name);
        Assert.Equal(FakePushover.NewToken, app.Token);
        Assert.Equal(new Uri("https://pushover.test/apps/abc123-codi"), app.PageUrl);
        var post = Assert.Single(_site.Requests, r => r.Path == "/apps/create");
        Assert.Contains("Notifications from Codi", post.Body);
    }

    [Fact]
    public async Task CreateApplication_EmailNotVerified_SaysHowToFixIt()
    {
        _site.EmailVerified = false;
        var session = await SignedInAsync();

        var e = await Assert.ThrowsAsync<PushoverException>(() =>
            Client().CreateApplicationAsync(session, "Codi", null, null, acceptTerms: true, _ct));

        Assert.Equal(PushoverFailureKind.EmailNotVerified, e.Kind);
        Assert.Contains("Spam", e.Message);
    }

    [Fact]
    public async Task RegisterDesktopDevice_ReturnsTheOneTimeLink()
    {
        var session = await SignedInAsync();

        var device = await Client().RegisterDesktopDeviceAsync(session, "Globetrotter", _ct);

        Assert.Equal("Globetrotter", device.Name);
        Assert.StartsWith("https://pushover.test/desktop_login/", device.DesktopLoginUrl.AbsoluteUri);
        Assert.Contains("Globetrotter", _site.Devices);
    }

    [Fact]
    public async Task RegisterDesktopDevice_NameTaken_IsRefusedInPushoversWords()
    {
        _site.TakenDeviceNames.Add("Globetrotter");
        var session = await SignedInAsync();

        var e = await Assert.ThrowsAsync<PushoverException>(() => Client().RegisterDesktopDeviceAsync(session, "Globetrotter", _ct));

        Assert.Equal(PushoverFailureKind.Refused, e.Kind);
        Assert.Contains("already been taken", e.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("abcdefghijklmnopqrstuvwxyz")]
    public async Task RegisterDesktopDevice_BadName_SendsNothing(string name)
    {
        var session = await SignedInAsync();
        var before = _site.Requests.Count;

        var e = await Assert.ThrowsAsync<PushoverException>(() => Client().RegisterDesktopDeviceAsync(session, name, _ct));

        Assert.Equal(PushoverFailureKind.InvalidArgument, e.Kind);
        Assert.Equal(before, _site.Requests.Count);
    }

    [Fact]
    public async Task EndedSession_IsSignedOut_AndNotValid()
    {
        var session = await SignedInAsync();
        Assert.True(await Client().IsSessionValidAsync(session, _ct));

        _site.SessionEnded = true;

        Assert.False(await Client().IsSessionValidAsync(session, _ct));
        var e = await Assert.ThrowsAsync<PushoverException>(() => Client().GetAccountAsync(session, _ct));
        Assert.Equal(PushoverFailureKind.SignedOut, e.Kind);
    }

    [Fact]
    public async Task AnotherUserKeyOnTheDashboard_IsUnknownNotSignedOut()
    {
        var session = await SignedInAsync();
        _site.ShownUserKey = "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzz";

        Assert.Null(await Client().IsSessionValidAsync(session, _ct));
    }

    [Fact]
    public async Task DashboardStillShowingTheKey_IsNotSignedOut_EvenWithoutALogoutLink()
    {
        var session = await SignedInAsync();
        _site.DashboardWithoutLogout = true;

        Assert.True(await Client().IsSessionValidAsync(session, _ct));
    }

    [Fact]
    public async Task EndedSession_ShownAsAPublicPage_IsSignedOutEverywhere()
    {
        var session = await SignedInAsync();
        _site.SessionEnded = true;

        var e = await Assert.ThrowsAsync<PushoverException>(() => Client().RegisterDesktopDeviceAsync(session, "Globetrotter", _ct));
        Assert.Equal(PushoverFailureKind.SignedOut, e.Kind);
        var e2 = await Assert.ThrowsAsync<PushoverException>(() => Client().GetAccountAsync(session, _ct));
        Assert.Equal(PushoverFailureKind.SignedOut, e2.Kind);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.Forbidden)]
    [InlineData(System.Net.HttpStatusCode.TooManyRequests)]
    public async Task ARefusal_StopsAtOnceWithoutRetrying(System.Net.HttpStatusCode status)
    {
        _site.Block = status;

        var e = await Assert.ThrowsAsync<PushoverException>(() => Client().SignInAsync(FakePushover.Email, FakePushover.Password, null, _ct));

        Assert.Equal(PushoverFailureKind.Blocked, e.Kind);
        Assert.Single(_site.Requests);
    }

    [Fact]
    public async Task EveryRequest_GoesThroughTheGate()
    {
        var gated = 0;
        using var client = new PushoverClient(_site.Client(), new Uri("https://pushover.test/"))
            .WithGate(async (send, ct) => { gated++; await send(ct); });

        await client.SignInAsync(FakePushover.Email, FakePushover.Password, null, _ct);

        Assert.Equal(_site.Requests.Count, gated);
        Assert.True(gated >= 3);
    }

    [Fact]
    public void Session_RoundTripsThroughJson()
    {
        var session = new PushoverSession(new Dictionary<string, string> { ["ps7"] = "x" }, "a@b.c", "id1");

        var back = PushoverSession.FromJson(session.ToJson());

        Assert.NotNull(back);
        Assert.Equal("x", back.Cookies["ps7"]);
        Assert.Equal("id1", back.AccountId);
        Assert.Null(PushoverSession.FromJson("{}"));
        Assert.Null(PushoverSession.FromJson("not json"));
    }
}
