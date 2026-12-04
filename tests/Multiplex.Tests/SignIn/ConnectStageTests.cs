using System.Net;
using Microsoft.Extensions.Configuration;
using Multiplex.Tests.Auth;
using Multiplex.Tests.Identity;
using Multiplex.Server.Auth;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// Connecting a Beta service (#172) shows its warning on the connect page, above the one button that goes on, so the
/// person reads it before their site account is touched: before the live sign-in starts, or before Allow. No browser
/// is involved.
/// </summary>
public sealed class ConnectStageTests
{
    // HTML-special characters, so the page is seen to encode it.
    private const string Warning = "Stub Site could <b>lock</b> your account & keep it locked.";
    private static readonly string NoBrowser = Path.Combine(Path.GetTempPath(), "no-such-chrome.exe");

    [Fact]
    public async Task A_Beta_sites_connect_page_warns_before_the_sign_in_can_start()
    {
        await using var host = new SignInTestHost(new SignInTestOptions
        {
            ExecutablePath = NoBrowser,
            Services = services => services.AddMultiplexAuth(new ConfigurationBuilder().Build())
                .RequireAuthFor("stub", "Stub Site", stage: ServiceStage.Beta, warning: Warning),
        });
        host.Completer.Add("p1", "stub");

        var (response, html) = await GetAsSignedInAsync(host, "/connect/stub?p=p1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertWarnsBefore(html, "action=\"/connect/stub/start?p=p1\"");
    }

    [Fact]
    public async Task A_Beta_service_with_no_site_account_warns_before_Allow()
    {
        await using var host = new SignInTestHost(new SignInTestOptions
        {
            ExecutablePath = NoBrowser,
            Services = services => services.MarkBeta("amazon", Warning),
        });
        host.Completer.Add("p2", "amazon", serviceName: "Amazon");

        var (response, html) = await GetAsSignedInAsync(host, "/connect/amazon?p=p2");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertWarnsBefore(html, "action=\"/connect/amazon/allow?p=p2\"");
    }

    [Fact]
    public async Task A_Production_services_connect_page_has_no_Beta_warning()
    {
        await using var host = new SignInTestHost(new SignInTestOptions { ExecutablePath = NoBrowser });
        host.Completer.Add("p3", "amazon", serviceName: "Amazon");

        var (response, html) = await GetAsSignedInAsync(host, "/connect/amazon?p=p3");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("Beta", html);
    }

    private static async Task<(HttpResponseMessage Response, string Html)> GetAsSignedInAsync(SignInTestHost host, string path)
    {
        var client = host.NewClient();
        await client.SignInAsync(TestPeople.Owner);
        return await client.GetAsync(path);
    }

    private static void AssertWarnsBefore(string html, string form)
    {
        var warning = html.IndexOf(
            """<p class="warning beta">This service is in Beta and may have problems. Stub Site could &lt;b&gt;lock&lt;/b&gt; your account &amp; keep it locked.</p>""",
            StringComparison.Ordinal);
        var button = html.IndexOf(form, StringComparison.Ordinal);
        Assert.True(warning >= 0, $"no Beta warning in:\n{html}");
        Assert.DoesNotContain("<b>", html);
        Assert.True(button > warning, "the Beta warning comes after the button that goes on");
    }
}
