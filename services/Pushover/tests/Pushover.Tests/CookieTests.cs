namespace Multiplex.Sites.Pushover.Tests;

/// <summary>A cookie that pushover.net deletes leaves the saved session, as a browser drops it (#542).</summary>
public sealed class CookieTests
{
    [Theory]
    [InlineData("notice=; path=/", false)]
    [InlineData("notice=old; path=/; Max-Age=0", false)]
    [InlineData("notice=old; path=/; expires=Thu, 01 Jan 1970 00:00:00 GMT", false)]
    [InlineData("notice=new; path=/; expires=Fri, 31 Dec 2399 23:59:59 GMT", true)]
    [InlineData("notice=new; path=/", true)]
    public async Task A_cookie_the_site_deletes_leaves_the_session(string onDashboard, bool stays)
    {
        using var site = new SetsCookies(onDashboard) { InnerHandler = new FakePushover() };
        using var client = new PushoverClient(new HttpClient(site), new Uri("https://pushover.test/"));

        var result = await client.SignInAsync(FakePushover.Email, FakePushover.Password, null, CancellationToken.None);

        var cookies = Assert.IsType<PushoverSignInResult.SignedIn>(result).Session.Cookies;
        Assert.Equal(stays ? "new" : null, cookies.GetValueOrDefault("notice"));
        Assert.Equal("signed-in-session", cookies["ps7"]);
    }

    /// <summary>Sets the cookie on the sign-in page, and answers the dashboard with <paramref name="onDashboard"/>.</summary>
    private sealed class SetsCookies(string onDashboard) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/login") response.Headers.Add("Set-Cookie", "notice=old; path=/");
            if (path == "/") response.Headers.Add("Set-Cookie", onDashboard);
            return response;
        }
    }
}
