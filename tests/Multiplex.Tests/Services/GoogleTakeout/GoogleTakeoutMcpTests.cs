using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Multiplex.Sites.GoogleTakeout;
using Multiplex.Sites.GoogleTakeout.Tests;
using Multiplex.Tests.Auth;
using Multiplex.Tests.Identity;
using Multiplex.Tests.Services.GoogleMaps;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Web.Services.GoogleTakeout;

namespace Multiplex.Tests.Services.GoogleTakeout;

/// <summary>
/// Google Takeout through its MCP address, on the real host with its real OAuth protection, against the stand-in site its
/// client tests use. Every value is invented.
/// </summary>
public sealed class GoogleTakeoutMcpTests : IDisposable
{
    private const string Email = FakeGoogleTakeout.Email;
    private const string Tool = GoogleTakeoutServiceRegistration.Slug + "_";
    private const string Expired = "SID=old; SAPISID=old";

    private readonly GoogleTakeoutTestApp _app = new();
    private readonly McpTestClient _mcp;

    public GoogleTakeoutMcpTests()
    {
        _app.SignIn(Email, FakeGoogleTakeout.Cookie);
        _mcp = _app.McpFor(Email);
    }

    public void Dispose() => _app.Dispose();

    private async Task<JsonElement> GoodAsync(string tool, object arguments)
    {
        var (isError, text) = await _mcp.CallAsync(Tool + tool, arguments);
        Assert.False(isError, text);
        return JsonDocument.Parse(text).RootElement;
    }

    private async Task<string> ErrorAsync(string tool, object arguments)
    {
        var (isError, text) = await _mcp.CallAsync(Tool + tool, arguments);
        Assert.True(isError, text);
        return text;
    }

    private static List<string?> Ids(JsonElement answer) => [.. answer.GetProperty("exports").EnumerateArray().Select(e => e.GetProperty("exportId").GetString())];

    [Fact]
    public async Task It_offers_five_tools_and_only_two_change_anything()
    {
        var tools = await _mcp.ListToolsAsync();

        Assert.Equal(["googletakeout_cancel_export", "googletakeout_create_export", "googletakeout_get_export", "googletakeout_list_exports", "googletakeout_list_products"],
            tools.Select(t => t.GetProperty("name").GetString()!).Order(StringComparer.Ordinal));
        Assert.All(tools, t =>
        {
            var cancels = t.GetProperty("name").GetString() == Tool + "cancel_export";
            var changes = cancels || t.GetProperty("name").GetString() == Tool + "create_export";
            Assert.Equal(!changes, t.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
            Assert.Equal(cancels, t.GetProperty("annotations").GetProperty("destructiveHint").GetBoolean());
        });
    }

    [Fact]
    public async Task Without_a_token_the_address_is_challenged()
    {
        var response = await new OAuthDriver(_app).InitializeAsync("/googletakeout/mcp", accessToken: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("scope=\"googletakeout\"", response.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task Products_are_listed_and_one_products_parts()
    {
        var products = (await GoodAsync("list_products", new { })).GetProperty("products");
        var photos = await GoodAsync("list_products", new { productId = "photos" });

        Assert.Equal(["bond", "photos", "tasks"], products.EnumerateArray().Select(p => p.GetProperty("productId").GetString()));
        Assert.False(products[0].GetProperty("selectedByDefault").GetBoolean());
        Assert.Equal("Google Photos", photos.GetProperty("name").GetString());
        Assert.True(photos.GetProperty("complete").GetBoolean());
        Assert.Equal(["Photos from 2026", "Lake trip"], photos.GetProperty("choices").EnumerateArray().Select(c => c.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Exports_are_listed_with_what_a_person_would_ask_about()
    {
        _app.Google.HasSchedule = true;
        // The host runs on the real clock, so the download's last day is far away.
        _app.Google.Exports[FakeGoogleTakeout.Done][24] = 4_102_444_800_000;
        var answer = await GoodAsync("list_exports", new { });

        Assert.Equal(["in_progress", "canceled", "ready"], answer.GetProperty("exports").EnumerateArray().Select(e => e.GetProperty("status").GetString()));
        var done = answer.GetProperty("exports")[2];
        Assert.Equal("2026-12-27T13:31:19Z", done.GetProperty("created").GetString());
        Assert.Equal("2100-01-01T00:00:00Z", done.GetProperty("expires").GetString());
        Assert.Equal("Tasks", done.GetProperty("products")[0].GetProperty("name").GetString());
        var file = done.GetProperty("files")[0];
        Assert.Equal((1, 5), (file.GetProperty("downloads").GetInt32(), file.GetProperty("maxDownloads").GetInt32()));
        Assert.Equal("February 27, 2027", answer.GetProperty("schedules")[0].GetProperty("date").GetString());
        Assert.Equal("https://takeout.google.com/manage", answer.GetProperty("manageUrl").GetString());
        // Google's answer also holds the person's network address and account number.
        Assert.DoesNotContain("192.0.2.1", answer.GetRawText());
        Assert.DoesNotContain("100000000000000000001", answer.GetRawText());
    }

    [Fact]
    public async Task One_export_is_read_by_its_id()
    {
        Assert.Equal(0, (await GoodAsync("get_export", new { exportId = FakeGoogleTakeout.Running })).GetProperty("export").GetProperty("progressPercent").GetInt32());

        await ErrorAsync("get_export", new { exportId = "0a1b2c3d-0000-4000-8000-00000000dead" });
    }

    [Fact]
    public async Task Canceling_shows_the_export_first_and_happens_once_confirmed()
    {
        var preview = await GoodAsync("cancel_export", new { exportId = FakeGoogleTakeout.Running });

        Assert.True(preview.GetProperty("nothing_changed").GetBoolean());
        Assert.Equal("Google Photos", preview.GetProperty("export").GetProperty("products")[0].GetProperty("name").GetString());
        Assert.Empty(_app.Google.Calls("PYuuZe"));

        var token = preview.GetProperty("confirm_token").GetString();
        var done = await GoodAsync("cancel_export", new { exportId = FakeGoogleTakeout.Running, confirm_token = token });
        Assert.True(done.GetProperty("canceled").GetBoolean());
        Assert.Equal("canceled", done.GetProperty("export").GetProperty("status").GetString());

        Assert.Contains("already been used", await ErrorAsync("cancel_export", new { exportId = FakeGoogleTakeout.Running, confirm_token = token }));
        Assert.Single(_app.Google.Calls("PYuuZe"));
    }

    [Fact]
    public async Task A_confirmation_is_only_for_the_export_that_was_shown()
    {
        _app.Google.Exports[FakeGoogleTakeout.Done] = FakeGoogleTakeout.Export(FakeGoogleTakeout.Done, progress: 0, running: true, finished: null);
        var token = (await GoodAsync("cancel_export", new { exportId = FakeGoogleTakeout.Running })).GetProperty("confirm_token").GetString();

        Assert.Contains("different request", await ErrorAsync("cancel_export", new { exportId = FakeGoogleTakeout.Done, confirm_token = token }));
        Assert.Empty(_app.Google.Calls("PYuuZe"));
    }

    [Fact]
    public async Task A_confirmation_holds_for_the_same_export_in_either_letter_case()
    {
        var preview = await GoodAsync("cancel_export", new { exportId = FakeGoogleTakeout.Running.ToUpperInvariant() });

        var done = await GoodAsync("cancel_export", new
        {
            exportId = preview.GetProperty("export").GetProperty("exportId").GetString(),
            confirm_token = preview.GetProperty("confirm_token").GetString(),
        });

        Assert.True(done.GetProperty("canceled").GetBoolean());
    }

    [Fact]
    public async Task An_export_that_has_ended_gets_no_confirmation()
    {
        Assert.Contains("nothing to cancel", await ErrorAsync("cancel_export", new { exportId = FakeGoogleTakeout.Done }));
    }

    [Fact]
    public async Task A_session_that_ends_after_the_cancellation_does_not_send_it_again()
    {
        var token = (await GoodAsync("cancel_export", new { exportId = FakeGoogleTakeout.Running })).GetProperty("confirm_token").GetString();
        _app.Refresher.Next = () => FakeGoogleTakeout.Cookie + "; renewed=1";
        _app.Google.SlowCancel = 100;
        _app.Google.Instead = r => r.Name == "jODH4c" && _app.Google.Calls("PYuuZe").Count > 0 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : null;

        Assert.Contains("Google accepted the cancellation", await ErrorAsync("cancel_export", new { exportId = FakeGoogleTakeout.Running, confirm_token = token }));
        Assert.Single(_app.Google.Calls("PYuuZe"));
    }

    [Fact]
    public async Task A_cancellation_Google_is_slow_to_apply_says_so()
    {
        _app.Google.SlowCancel = 100;
        var token = (await GoodAsync("cancel_export", new { exportId = FakeGoogleTakeout.Running })).GetProperty("confirm_token").GetString();

        var answer = await GoodAsync("cancel_export", new { exportId = FakeGoogleTakeout.Running, confirm_token = token });

        Assert.False(answer.GetProperty("canceled").GetBoolean());
        Assert.Contains("still shows the export in progress", answer.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Starting_an_export_shows_it_first_tells_the_owner_and_happens_once_confirmed()
    {
        var preview = await GoodAsync("create_export", new { productIds = new[] { "Tasks", "photos" } });
        Assert.True(preview.GetProperty("nothing_changed").GetBoolean());
        Assert.Equal(["Google Photos", "Tasks"], preview.GetProperty("products").EnumerateArray().Select(p => p.GetProperty("name").GetString()));
        Assert.Equal(50, preview.GetProperty("fileSizeGb").GetInt32());
        Assert.Empty(_app.CreatePage.Started);
        Assert.Empty(_app.Phone.Notices);

        var token = preview.GetProperty("confirm_token").GetString();
        var done = await GoodAsync("create_export", new { productIds = new[] { "photos", "tasks" }, confirm_token = token });

        Assert.Equal("in_progress", done.GetProperty("export").GetProperty("status").GetString());
        var (_, account, request) = Assert.Single(_app.CreatePage.Started);
        Assert.Equal((Email, "photos,tasks", 50), (account, string.Join(',', request.ProductIds), request.FileSizeGb));
        var notice = HttpUtility.ParseQueryString(Assert.Single(_app.Phone.Notices));
        Assert.Equal(("app-token", "user-key"), (notice["token"], notice["user"]));
        Assert.Contains("Google Photos, Tasks", notice["message"]);
        Assert.DoesNotContain(Email, notice.ToString());
        Assert.Contains("already been used", await ErrorAsync("create_export", new { productIds = new[] { "photos", "tasks" }, confirm_token = token }));
    }

    [Theory]
    [InlineData("photos", 50)]
    [InlineData("tasks", 2)]
    public async Task A_confirmation_is_only_for_the_export_that_was_described(string product, int size)
    {
        var token = (await GoodAsync("create_export", new { productIds = new[] { "tasks" } })).GetProperty("confirm_token").GetString();

        Assert.Contains("different request", await ErrorAsync("create_export", new { productIds = new[] { product }, fileSizeGb = size, confirm_token = token }));
        Assert.Empty(_app.CreatePage.Started);
        Assert.Empty(_app.Phone.Notices);
    }

    [Fact]
    public async Task Without_a_phone_notice_no_export_starts()
    {
        var token = (await GoodAsync("create_export", new { productIds = new[] { "tasks" } })).GetProperty("confirm_token").GetString();
        _app.Phone.Accepts = false;

        Assert.Contains("no export was started", await ErrorAsync("create_export", new { productIds = new[] { "tasks" }, confirm_token = token }));
        _app.NoticesSetUp = false;
        Assert.Contains("phone notices", await ErrorAsync("create_export", new { productIds = new[] { "tasks" } }));
        Assert.Empty(_app.CreatePage.Started);
    }

    [Fact]
    public async Task The_owner_is_told_before_the_export_starts()
    {
        var token = (await GoodAsync("create_export", new { productIds = new[] { "tasks" } })).GetProperty("confirm_token").GetString();
        _app.CreatePage.Fails = new GoogleTakeoutNotStartedException("Google's form did not send the request.");

        Assert.Contains("No export was started", await ErrorAsync("create_export", new { productIds = new[] { "tasks" }, confirm_token = token }));
        Assert.Single(_app.Phone.Notices);
    }

    [Fact]
    public void The_host_gives_it_a_browser_with_a_window()
    {
        using var host = new AuthTestApp();

        var page = Assert.IsType<GoogleTakeoutCreatePage>(host.Services.GetRequiredService<IGoogleTakeoutCreatePage>());
        Assert.True(page.Available);
    }

    [Fact]
    public async Task A_product_the_account_does_not_have_or_no_product_is_refused()
    {
        Assert.Contains("no product notaproduct", await ErrorAsync("create_export", new { productIds = new[] { "tasks", "notaproduct" } }));
        Assert.Contains("Name each product", await ErrorAsync("create_export", new { productIds = Array.Empty<string>() }));
    }

    [Fact]
    public async Task A_server_without_a_browser_window_starts_nothing()
    {
        _app.CreatePage.Available = false;

        Assert.Contains("runs no browser", await ErrorAsync("create_export", new { productIds = new[] { "tasks" } }));
    }

    [Fact]
    public async Task An_export_that_may_have_started_is_reported_as_such()
    {
        var token = (await GoodAsync("create_export", new { productIds = new[] { "tasks" } })).GetProperty("confirm_token").GetString();
        _app.CreatePage.Fails = new GoogleTakeoutStartUncheckedException();

        Assert.Contains("may or may not have started", await ErrorAsync("create_export", new { productIds = new[] { "tasks" }, confirm_token = token }));
    }

    [Fact]
    public async Task Each_person_reads_only_their_own_account()
    {
        const string other = "other@example.test";
        const string otherCookie = "SID=other; SAPISID=other";
        _app.SignIn(other, otherCookie, TestPeople.Friend);
        _app.Google.SignedInAs = c => c == otherCookie ? other : c == FakeGoogleTakeout.Cookie ? Email : null;

        await GoodAsync("list_exports", new { });
        var (isError, text) = await _app.McpFor(other, TestPeople.Friend).CallAsync(Tool + "list_exports", new { });

        Assert.False(isError, text);
        Assert.Equal([FakeGoogleTakeout.Cookie, otherCookie], _app.Google.Calls("fhjYTc").Select(r => r.Headers["Cookie"]));
    }

    [Fact]
    public async Task An_ended_session_is_renewed_once_and_the_call_answered()
    {
        _app.SignIn(Email, Expired);
        _app.Refresher.Next = () => FakeGoogleTakeout.Cookie;

        Assert.Equal(3, Ids(await GoodAsync("list_exports", new { })).Count);
        Assert.Equal(1, _app.Refresher.Calls);

        await GoodAsync("list_exports", new { });
        Assert.Equal(1, _app.Refresher.Calls);
    }

    [Fact]
    public async Task Calls_at_the_same_time_share_one_renewal()
    {
        _app.SignIn(Email, Expired);
        _app.Refresher.Next = () => FakeGoogleTakeout.Cookie;

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => GoodAsync("list_exports", new { })));

        Assert.Equal(1, _app.Refresher.Calls);
    }

    [Fact]
    public async Task A_sign_in_that_has_ended_asks_the_person_to_reconnect()
    {
        _app.SignIn(Email, Expired);
        _app.Refresher.Next = () => null;

        Assert.Contains("Reconnect the Google Takeout connector", await ErrorAsync("list_exports", new { }));
        Assert.Empty(_app.Google.Calls("fhjYTc"));
    }

    [Fact]
    public async Task A_renewal_that_fails_is_not_tried_again_for_a_minute()
    {
        _app.SignIn(Email, Expired);
        _app.Refresher.Next = () => throw new InvalidOperationException("page content");

        var first = await ErrorAsync("list_exports", new { });
        await ErrorAsync("list_exports", new { });
        Assert.Contains("try again shortly", first);
        Assert.DoesNotContain("page content", first);
        Assert.Equal(1, _app.Refresher.Calls);

        _app.Clock.Advance(GoogleTakeoutRenewals.Cooldown + TimeSpan.FromSeconds(1));
        _app.Refresher.Next = () => FakeGoogleTakeout.Cookie;
        await GoodAsync("list_exports", new { });
    }

    [Fact]
    public async Task An_account_with_no_saved_session_is_told_to_sign_in()
    {
        _app.Store.Data.Clear();

        Assert.Contains("no Google sign-in", await ErrorAsync("list_exports", new { }));
        Assert.Empty(_app.Google.Sent);
    }
}

/// <summary>The real app with its OAuth protection, the stand-in site, a session store and a scripted refresher.</summary>
internal sealed class GoogleTakeoutTestApp : AuthTestApp
{
    private readonly ConcurrentDictionary<string, Task<string>> _tokens = new();

    public FakeGoogleTakeout Google { get; } = new();
    public GoogleMapsSignedInTestApp.SessionStore Store { get; } = new();
    public ScriptedRefresher Refresher { get; }
    public ScriptedCreatePage CreatePage { get; } = new();
    public FakePhone Phone { get; } = new();

    /// <summary>Whether the server has the Pushover keys; read for each notice.</summary>
    public bool NoticesSetUp { get; set; } = true;

    public GoogleTakeoutTestApp() => Refresher = new ScriptedRefresher(Store);

    public void SignIn(string email, string cookie, string person = TestPeople.Owner) =>
        Store.Data[(TestPeople.OwnerOf(person), GoogleTakeoutServiceRegistration.Slug, email)] = new GoogleTakeoutSession(email, cookie).ToJson();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<GoogleTakeoutClient>();
            services.AddSingleton(sp => Google.Client(sp.GetRequiredService<TimeProvider>()));
            services.RemoveAll<ISiteSessionStore>();
            services.AddSingleton<ISiteSessionStore>(Store);
            services.RemoveAll<ISiteSessionRefresher>();
            services.AddSingleton<ISiteSessionRefresher>(Refresher);
            services.RemoveAll<IGoogleTakeoutCreatePage>();
            services.AddSingleton<IGoogleTakeoutCreatePage>(CreatePage);
            services.RemoveAll<OwnerNotice>();
            services.AddTransient(sp => new OwnerNotice(new HttpClient(Phone, disposeHandler: false), new ConfigurationBuilder()
                .AddInMemoryCollection(NoticesSetUp ? new Dictionary<string, string?> { ["PUSHOVER_APP_TOKEN"] = "app-token", ["PUSHOVER_USER_KEY"] = "user-key" } : [])
                .Build(), sp.GetRequiredService<ILogger<OwnerNotice>>()));
        });
    }

    /// <summary>An MCP client connected by <paramref name="person"/> to the Google account <paramref name="email"/>.</summary>
    public McpTestClient McpFor(string email, string person = TestPeople.Owner) =>
        new(CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }),
            () => _tokens.GetOrAdd(person + "/" + email, async _ =>
                (await new OAuthDriver(this, person).ConnectAsync(OAuthDriver.Account(email, GoogleTakeoutServiceRegistration.Slug),
                    BaseUrl + "/googletakeout/mcp", GoogleTakeoutServiceRegistration.Slug)).AccessToken),
            "/googletakeout/mcp");

    /// <summary>The server's browser on Google's form, as the tool sees it.</summary>
    public sealed class ScriptedCreatePage : IGoogleTakeoutCreatePage
    {
        public List<(string Owner, string AccountId, TakeoutExportRequest Request)> Started { get; } = [];
        public Exception? Fails { get; set; }
        public bool Available { get; set; } = true;

        public Task<TakeoutExport> CreateAsync(string owner, string accountId, TakeoutExportRequest request, CancellationToken ct)
        {
            if (Fails is not null) throw Fails;
            Started.Add((owner, accountId, request));
            return Task.FromResult(new TakeoutExport(FakeGoogleTakeout.Running, TakeoutExportStatus.InProgress, 0, FakeGoogleTakeout.Made, null, null, 0,
                request.FileBytes, true, [], []));
        }
    }

    /// <summary>Pushover: it keeps each notice's form.</summary>
    public sealed class FakePhone : HttpMessageHandler
    {
        public List<string> Notices { get; } = [];
        public bool Accepts { get; set; } = true;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(OwnerNotice.Messages, request.RequestUri);
            if (!Accepts) return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"status":0}""") };
            Notices.Add(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":1}""") };
        }
    }

    /// <summary>The host's refresher as Google Takeout sees it: a new session stored and returned, null for signed out, or an error.</summary>
    public sealed class ScriptedRefresher(ISiteSessionStore store) : ISiteSessionRefresher
    {
        private int _calls;

        /// <summary>The cookie the browser holds after the renewal.</summary>
        public Func<string?> Next { get; set; } = () => null;

        public int Calls => _calls;

        public async Task<string?> RefreshAsync(string owner, string site, string accountId, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            if (Next() is not { } cookie) return null;
            var json = new GoogleTakeoutSession(accountId, cookie).ToJson();
            await store.SetAsync(owner, site, accountId, json, ct);
            return json;
        }
    }
}
