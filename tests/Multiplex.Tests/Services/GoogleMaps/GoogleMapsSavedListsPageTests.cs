using System.Net;
using Multiplex.Web.Services.GoogleMaps;
using Multiplex.Web.Services.GoogleMaps.SignIn;
using PuppeteerSharp;

namespace Multiplex.Tests.Services.GoogleMaps;

/// <summary>
/// Reading the saved lists in the browser (#370): Google refuses the plain-HTTP lists call, so the service lets Google's
/// own Maps page ask for them (its Saved button) and reads that answer. Here a fake www.google.com, served by request
/// interception, stands in for Google; every value is invented.
/// </summary>
public sealed class GoogleMapsSavedListsPageTests : IAsyncLifetime
{
    private const string Email = "someone@example.test";

    private IBrowser _browser = null!;
    private IPage _page = null!;
    private readonly List<string> _requested = [];

    /// <summary>What the fake answers the lists call with; the page's own script makes that call when Saved is clicked.</summary>
    private Func<ResponseData> _lists = () => new ResponseData { Status = HttpStatusCode.OK, Body = GoogleMapsFixture.Read("signedin-lists.json") };

    private string _mapsPage = MapsPage(withSavedButton: true);

    private static string MapsPage(bool withSavedButton) =>
        $$"""
        <html><body>
        <script>window.WIZ_global_data = { oPEP7c: '{{Email}}' };</script>
        {{(withSavedButton ? "<button jsaction=\"navigationrail.saved\" onclick=\"fetch('/locationhistory/preview/mas?pb=!2m3!1sfake').then(r => r.text())\">Saved</button>" : "")}}
        </body></html>
        """;

    public async Task InitializeAsync()
    {
        if (ChromiumLocator.Path is null) return;
        _browser = await Puppeteer.LaunchAsync(new LaunchOptions
        {
            HeadlessMode = HeadlessMode.True,
            ExecutablePath = ChromiumLocator.Path,
            Args = ["--no-first-run", "--no-default-browser-check"],
        });
        _page = (await _browser.PagesAsync()).First();
        await _page.SetRequestInterceptionAsync(true);
        _page.Request += async (_, e) =>
        {
            var url = new Uri(e.Request.Url);
            lock (_requested) _requested.Add(url.AbsolutePath);
            var answer = url switch
            {
                { Host: "www.google.com", AbsolutePath: "/maps" } => new ResponseData { Status = HttpStatusCode.OK, ContentType = "text/html", Body = _mapsPage },
                { Host: "www.google.com", AbsolutePath: GoogleMapsSavedListsPage.ListsPath } => _lists(),
                _ => new ResponseData { Status = HttpStatusCode.NotFound, Body = "" },
            };
            await e.Request.RespondAsync(answer);
        };
        await _page.SetCookieAsync(new CookieParam { Name = "SID", Value = "fake-sid", Url = "https://www.google.com/" });
    }

    public async Task DisposeAsync()
    {
        if (_browser is null) return;
        await _page.CloseAsync();
        await _browser.CloseAsync();
        await _browser.DisposeAsync();
    }

    private Task OpenMapsAsync() => _page.GoToAsync("https://www.google.com/maps?hl=en");

    [ChromiumFact]
    public async Task TheSavedButton_IsPressed_AndTheAnswerGooglesOwnPageGetsIsRead()
    {
        await OpenMapsAsync();

        var lists = await GoogleMapsSavedListsPage.ReadAsync(_page, TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.NotNull(lists);
        Assert.Equal(["Want to go", "Coffee Crawl", "Friends' picks"], lists.Select(l => l.Name));
        Assert.Single(_requested, p => p == GoogleMapsSavedListsPage.ListsPath);
    }

    [ChromiumFact]
    public async Task AnAnswerGoogleRefuses_GivesNoLists()
    {
        _lists = () => new ResponseData { Status = HttpStatusCode.BadRequest, Body = "400. That's an error." };
        await OpenMapsAsync();

        Assert.Null(await GoogleMapsSavedListsPage.ReadAsync(_page, TimeSpan.FromSeconds(10), CancellationToken.None));
    }

    [ChromiumFact]
    public async Task AnAnswerInAnotherLayout_GivesNoLists()
    {
        _lists = () => new ResponseData { Status = HttpStatusCode.OK, Body = ")]}'\n[null,null]" };
        await OpenMapsAsync();

        Assert.Null(await GoogleMapsSavedListsPage.ReadAsync(_page, TimeSpan.FromSeconds(10), CancellationToken.None));
    }

    [ChromiumFact]
    public async Task APageWithNoSavedButton_GivesNoLists_OnceTheTimeIsUp()
    {
        _mapsPage = MapsPage(withSavedButton: false);
        await OpenMapsAsync();

        Assert.Null(await GoogleMapsSavedListsPage.ReadAsync(_page, TimeSpan.FromSeconds(2), CancellationToken.None));
        Assert.DoesNotContain(GoogleMapsSavedListsPage.ListsPath, _requested);
    }

    [ChromiumFact]
    public async Task TheSessionCapturedAtSignIn_CarriesTheListsReadThen()
    {
        await OpenMapsAsync();

        var session = GoogleMapsSession.FromSnapshotJson(await new GoogleMapsSignInDefinition().CaptureSnapshotAsync(_page, CancellationToken.None))!;

        Assert.Equal(Email, session.Email);
        Assert.Contains("SID=fake-sid", session.Cookie);
        Assert.Equal(["Want to go", "Coffee Crawl", "Friends' picks"], session.Lists!.Lists!.Select(l => l.Name));
        Assert.NotNull(session.Lists.FetchedAt);
    }

    [ChromiumFact]
    public async Task ASignInWhoseListsCannotBeRead_StillCapturesTheSession_AndNotesTheAttempt()
    {
        _lists = () => new ResponseData { Status = HttpStatusCode.BadRequest, Body = "" };
        await OpenMapsAsync();

        var session = GoogleMapsSession.FromSnapshotJson(
            await new GoogleMapsSignInDefinition { ListsTimeout = TimeSpan.FromSeconds(5) }.CaptureSnapshotAsync(_page, CancellationToken.None))!;

        Assert.Equal(Email, session.Email);
        Assert.Null(session.Lists!.Lists);
        Assert.Null(session.Lists.FetchedAt);
        Assert.NotNull(session.Lists.AttemptedAt);
    }
}
