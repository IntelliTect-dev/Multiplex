using Multiplex.Server.SignIn;
using Multiplex.Sites.GoogleFlights.Browser;
using Multiplex.Web.Services.GoogleFlights;
using PuppeteerSharp;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// The sign-in browser runs on this server, not on the person's device, so a passkey or
/// security key can never be reached from it: a site that asks for one waits forever (#340).
/// Every page the sign-in browser opens has WebAuthn switched off, so sites offer their other
/// ways (password, phone prompt, authenticator code) instead.
/// </summary>
[Collection(SignInBrowserCollection.Name)]
public sealed class PasskeyTests
{
    /// <summary>What the page sees: is WebAuthn there, and does a passkey request fail at once?</summary>
    private const string Probe = """
        (async () => {
          const result = {
            secure: window.isSecureContext,
            hasCredentials: typeof navigator.credentials === 'object' && navigator.credentials !== null,
            publicKeyCredential: typeof window.PublicKeyCredential,
            inWindow: 'PublicKeyCredential' in window,
          };
          const attempt = async (call) => {
            try {
              await Promise.race([call(), new Promise((_, reject) => setTimeout(() => reject(new Error('hung')), 3000))]);
              return 'resolved';
            } catch (e) { return e.name === 'Error' ? e.message : e.name; }
          };
          const challenge = new Uint8Array(32);
          result.get = await attempt(() => navigator.credentials.get({ publicKey: { challenge } }));
          result.create = await attempt(() => navigator.credentials.create({ publicKey: {
            challenge, rp: { name: 'Stub' }, user: { id: new Uint8Array(8), name: 'u', displayName: 'u' },
            pubKeyCredParams: [{ type: 'public-key', alg: -7 }] } }));
          result.passwordGet = await attempt(() => navigator.credentials.get({ password: true, mediation: 'silent' }));
          return JSON.stringify(result);
        })()
        """;

    private sealed record ProbeResult(bool Secure, bool HasCredentials, string PublicKeyCredential, bool InWindow, string Get, string Create, string PasswordGet);

    private static async Task<ProbeResult> ProbeAsync(IPage page)
    {
        var json = await page.EvaluateExpressionAsync<string>(Probe);
        return System.Text.Json.JsonSerializer.Deserialize<ProbeResult>(json, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
    }

    private static void AssertNoPasskeys(ProbeResult r, string which)
    {
        // A secure page with the credentials API: where Chrome would normally offer passkeys.
        Assert.True(r.Secure, $"{which}: the page must be a secure context for the check to mean anything.");
        Assert.True(r.HasCredentials, $"{which}: navigator.credentials stays.");
        Assert.Equal("undefined", r.PublicKeyCredential);
        Assert.False(r.InWindow, $"{which}: PublicKeyCredential must not be in window.");
        Assert.Equal("NotAllowedError", r.Get);
        Assert.Equal("NotAllowedError", r.Create);
        // Other kinds of credential are left alone.
        Assert.Equal("resolved", r.PasswordGet);
    }

    [ChromiumFact]
    public async Task Pages_of_the_sign_in_browser_have_no_passkeys()
    {
        await using var site = await StubLoginSite.StartAsync();
        await using var host = new SignInTestHost();
        var manager = host.Get<SiteBrowserManager>();
        var browser = await manager.LaunchAsync(StubSignInDefinition.SiteSlug, Path.Combine(host.DataPath, "passkey test"), CancellationToken.None);
        try
        {
            var login = new Uri(site.BaseUrl, "/login").ToString();

            // The page the browser starts with: the live sign-in and the refresher both use it.
            var first = (await browser.PagesAsync()).First();
            await first.GoToAsync(login);
            AssertNoPasskeys(await ProbeAsync(first), "first page");

            // A page opened later.
            var second = await browser.NewPageAsync();
            await second.GoToAsync(login);
            AssertNoPasskeys(await ProbeAsync(second), "new page");

            // A page the site opens itself (a sign-in popup).
            var popupTask = new TaskCompletionSource<IPage>(TaskCreationOptions.RunContinuationsAsynchronously);
            first.Popup += (_, e) => popupTask.TrySetResult(e.PopupPage);
            await first.EvaluateExpressionAsync($"window.open({System.Text.Json.JsonSerializer.Serialize(new Uri(site.BaseUrl, "/help").ToString())}, '_blank')");
            var popup = await popupTask.Task.WaitAsync(TimeSpan.FromSeconds(30));
            // Its first document too, which Chrome starts loading before the page is reported.
            // The catch-up runs from an event handler, so wait for it rather than race it.
            await popup.WaitForSelectorAsync("#help");
            await popup.WaitForExpressionAsync("typeof window.PublicKeyCredential === 'undefined'", new WaitForFunctionOptions { Timeout = 10_000 });
            await popup.GoToAsync(login);
            AssertNoPasskeys(await ProbeAsync(popup), "popup");
        }
        finally
        {
            await manager.CloseAsync(browser);
        }
    }

    /// <summary>
    /// #469: no one signs in with the browser that reads Google Flights' Date grid and Price graph, so its pages keep
    /// Chrome's own credential functions, and it is made for a desktop page, not the sign-in browsers' phone size.
    /// </summary>
    [ChromiumFact]
    public async Task The_Google_Flights_reader_keeps_passkeys_and_has_a_desktop_page()
    {
        await using var site = await StubLoginSite.StartAsync();
        // Headless here only: the shipped setting is a window, and CI has no display.
        await using var host = new SignInTestHost(new SignInTestOptions { Settings = { ["Multiplex:Sites:google-flights:Headless"] = "true" } });
        var manager = host.Get<SiteBrowserManager>();
        Assert.True(manager.IsHeadless(GoogleFlightsServiceRegistration.Site));
        var open = await GoogleFlightsServiceRegistration.OpenBrowserAsync(manager, CancellationToken.None);
        try
        {
            var page = await open.Browser.NewPageAsync();
            await page.GoToAsync(new Uri(site.BaseUrl, "/login").ToString());

            Assert.Equal(1366, await page.EvaluateExpressionAsync<int>("window.innerWidth"));
            Assert.Equal("function", await page.EvaluateExpressionAsync<string>("typeof window.PublicKeyCredential"));
            foreach (var name in new[] { "get", "create" })
                Assert.Contains("[native code]", await page.EvaluateExpressionAsync<string>($"CredentialsContainer.prototype.{name}.toString()"));
        }
        finally
        {
            await open.CloseAsync();
        }
    }

    [Fact]
    public void A_browsers_window_is_made_for_its_page_size()
    {
        var args = SiteBrowserManager.LaunchArguments(Path.GetTempPath(), headless: false, new SignInOptions(), BrowserCalendarPage.Viewport);

        Assert.Contains("--window-size=1406,1040", args);
    }
}
