using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Sites.GoogleRecorder;
using Multiplex.Sites.GoogleRecorder.Tests;
using Multiplex.Tests.Auth;
using Multiplex.Tests.Identity;
using Multiplex.Tests.Services.GoogleMaps;
using Multiplex.Tests.Services.TripIt;
using Multiplex.Web.Services.GoogleRecorder;

namespace Multiplex.Tests.Services.GoogleRecorder;

/// <summary>
/// Google Recorder through its MCP address, on the real host with its real OAuth protection, against the stand-in site its
/// client tests use. Every value is invented.
/// </summary>
public sealed class GoogleRecorderMcpTests : IDisposable
{
    private const string Email = FakeGoogleRecorder.Email;
    private const string Tool = GoogleRecorderServiceRegistration.Slug + "_";
    private const string Expired = "SID=old; SAPISID=old";

    private readonly GoogleRecorderTestApp _app = new();
    private readonly McpTestClient _mcp;

    public GoogleRecorderMcpTests()
    {
        _app.SignIn(Email, FakeGoogleRecorder.Cookie);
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

    private static List<string?> Titles(JsonElement answer) => [.. answer.GetProperty("recordings").EnumerateArray().Select(r => r.GetProperty("title").GetString())];

    [Fact]
    public async Task It_offers_three_read_only_tools()
    {
        var tools = await _mcp.ListToolsAsync();

        Assert.Equal(["googlerecorder_get_recording", "googlerecorder_get_transcript", "googlerecorder_list_recordings"],
            tools.Select(t => t.GetProperty("name").GetString()!).Order(StringComparer.Ordinal));
        Assert.All(tools, t => Assert.True(t.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean()));
        Assert.All(tools, t => Assert.False(t.GetProperty("annotations").GetProperty("destructiveHint").GetBoolean()));
    }

    [Fact]
    public async Task Without_a_token_the_address_is_challenged()
    {
        var response = await new OAuthDriver(_app).InitializeAsync("/googlerecorder/mcp", accessToken: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("scope=\"googlerecorder\"", response.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task Recordings_are_listed_with_what_a_person_would_ask_about()
    {
        var recording = (await GoodAsync("list_recordings", new { })).GetProperty("recordings")[0];

        Assert.Equal(FakeGoogleRecorder.Standup, recording.GetProperty("recordingId").GetString());
        Assert.Equal("Standup", recording.GetProperty("title").GetString());
        Assert.Equal("2026-02-02T02:45:00Z", recording.GetProperty("created").GetString());
        Assert.Equal("1:02:03", recording.GetProperty("duration").GetString());
        Assert.Equal("Spokane", recording.GetProperty("place").GetString());
        Assert.Equal(["Speaker 1", "Sam"], recording.GetProperty("speakers").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal("https://recorder.google.com/" + FakeGoogleRecorder.Standup, recording.GetProperty("url").GetString());
    }

    [Fact]
    public async Task A_list_is_filtered_by_title_and_goes_on_with_its_page_token()
    {
        var first = await GoodAsync("list_recordings", new { titleContains = "s", limit = 1 });
        var second = await GoodAsync("list_recordings", new { titleContains = "s", limit = 1, pageToken = first.GetProperty("nextPageToken").GetString() });

        Assert.Equal(["Standup"], Titles(first));
        Assert.Equal(["Silence"], Titles(second));
        Assert.False(second.TryGetProperty("nextPageToken", out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public async Task A_limit_out_of_range_is_refused(int limit)
    {
        Assert.Contains("1 to 50", await ErrorAsync("list_recordings", new { limit }));
        Assert.Empty(_app.Google.Sent);
    }

    [Fact]
    public async Task One_recording_is_read_by_its_id()
    {
        Assert.Equal("Interview: part 1/2", (await GoodAsync("get_recording", new { recordingId = FakeGoogleRecorder.Interview })).GetProperty("title").GetString());

        await ErrorAsync("get_recording", new { recordingId = "0a1b2c3d-0000-4000-8000-00000000dead" });
    }

    [Fact]
    public async Task A_transcript_has_a_line_for_each_turn()
    {
        var answer = await GoodAsync("get_transcript", new { recordingId = FakeGoogleRecorder.Standup });

        Assert.Equal("[0:00:00] Speaker 1: Good morning.\n[0:00:01] Sam: hi all.\n[1:02:03] Speaker 3: Bye.\n", answer.GetProperty("transcript").GetString());
        Assert.Equal(3, answer.GetProperty("totalTurns").GetInt32());
        Assert.False(answer.TryGetProperty("nextTurn", out _));
    }

    [Fact]
    public async Task A_recording_without_a_transcript_says_so_with_no_turns() =>
        Assert.Equal(0, (await GoodAsync("get_transcript", new { recordingId = FakeGoogleRecorder.Silence })).GetProperty("totalTurns").GetInt32());

    [Fact]
    public async Task A_long_transcript_comes_in_parts_that_hold_every_turn_once()
    {
        const int turns = 25;
        var words = new string('w', 5_000);
        var segments = Enumerable.Range(0, turns).Select(i => $"""[[["{words}","{i}-{words}","{i * 1000}","{i * 1000 + 500}",null,null,[1,{1 + i % 2}]]],0,"en-US"]""");
        _app.Google.Instead = r => r.Name == "GetTranscription" ? FakeGoogleRecorder.Json($"[[{string.Join(",", segments)}]]") : null;

        var all = "";
        int? next = 0;
        var parts = 0;
        while (next is { } start)
        {
            var answer = await GoodAsync("get_transcript", new { recordingId = FakeGoogleRecorder.Standup, startTurn = start });
            var part = answer.GetProperty("transcript").GetString()!;
            Assert.InRange(part.Length, 1, GoogleRecorderTools.MaxTranscriptLength + 1);
            all += part;
            parts++;
            next = answer.TryGetProperty("nextTurn", out var n) ? n.GetInt32() : null;
            Assert.True(next is null || next > start);
        }

        Assert.True(parts > 1);
        Assert.Equal(Enumerable.Range(0, turns), all.TrimEnd('\n').Split('\n').Select(l => int.Parse(l.Split(": ")[1].Split('-')[0])));
    }

    [Fact]
    public async Task A_turn_longer_than_a_part_is_still_returned()
    {
        var words = new string('w', GoogleRecorderTools.MaxTranscriptLength + 10);
        _app.Google.Instead = r => r.Name == "GetTranscription" ? FakeGoogleRecorder.Json($"""[[[[["w","{words}","0","1",null,null,[1,1]]],0,"en-US"]]]""") : null;

        Assert.Contains(words, (await GoodAsync("get_transcript", new { recordingId = FakeGoogleRecorder.Standup })).GetProperty("transcript").GetString());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    public async Task A_start_turn_outside_the_transcript_is_refused(int startTurn) =>
        Assert.Contains("startTurn", await ErrorAsync("get_transcript", new { recordingId = FakeGoogleRecorder.Standup, startTurn }));

    [Fact]
    public async Task Each_person_reads_only_their_own_account()
    {
        const string other = "other@example.test";
        const string otherCookie = "SID=other; SAPISID=other";
        _app.SignIn(other, otherCookie, TestPeople.Friend);
        _app.Google.SignedInAs = c => c == otherCookie ? other : c == FakeGoogleRecorder.Cookie ? Email : null;

        await GoodAsync("list_recordings", new { });
        var (isError, text) = await _app.McpFor(other, TestPeople.Friend).CallAsync(Tool + "list_recordings", new { });

        Assert.False(isError, text);
        Assert.Equal([FakeGoogleRecorder.Cookie, otherCookie], _app.Google.Calls("GetRecordingList").Select(r => r.Headers["Cookie"]));
    }

    [Fact]
    public async Task An_ended_session_is_renewed_once_and_the_call_answered()
    {
        _app.SignIn(Email, Expired);
        _app.Refresher.Next = () => FakeGoogleRecorder.Cookie;

        Assert.Equal(3, Titles(await GoodAsync("list_recordings", new { })).Count);
        Assert.Equal(1, _app.Refresher.Calls);

        await GoodAsync("list_recordings", new { });
        Assert.Equal(1, _app.Refresher.Calls);
    }

    [Fact]
    public async Task Calls_at_the_same_time_share_one_renewal()
    {
        _app.SignIn(Email, Expired);
        _app.Refresher.Next = () => FakeGoogleRecorder.Cookie;

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => GoodAsync("list_recordings", new { })));

        Assert.Equal(1, _app.Refresher.Calls);
    }

    [Fact]
    public async Task A_sign_in_that_has_ended_asks_the_person_to_reconnect()
    {
        _app.SignIn(Email, Expired);
        _app.Refresher.Next = () => null;

        Assert.Contains("Reconnect the Google Recorder connector", await ErrorAsync("list_recordings", new { }));
        Assert.Empty(_app.Google.Calls("GetRecordingList"));
    }

    [Fact]
    public async Task A_renewal_that_fails_is_not_tried_again_for_a_minute()
    {
        _app.SignIn(Email, Expired);
        _app.Refresher.Next = () => throw new InvalidOperationException("page content");

        var first = await ErrorAsync("list_recordings", new { });
        await ErrorAsync("list_recordings", new { });
        Assert.Contains("try again shortly", first);
        Assert.DoesNotContain("page content", first);
        Assert.Equal(1, _app.Refresher.Calls);

        _app.Clock.Advance(GoogleRecorderRenewals.Cooldown + TimeSpan.FromSeconds(1));
        _app.Refresher.Next = () => FakeGoogleRecorder.Cookie;
        await GoodAsync("list_recordings", new { });
    }

    [Fact]
    public async Task An_account_with_no_saved_session_is_told_to_sign_in()
    {
        _app.Store.Data.Clear();

        Assert.Contains("no Google sign-in", await ErrorAsync("list_recordings", new { }));
        Assert.Empty(_app.Google.Sent);
    }
}

/// <summary>The real app with its OAuth protection, the stand-in site, a session store and a scripted refresher.</summary>
internal sealed class GoogleRecorderTestApp : AuthTestApp
{
    private readonly ConcurrentDictionary<string, Task<string>> _tokens = new();

    public FakeGoogleRecorder Google { get; } = new();
    public GoogleMapsSignedInTestApp.SessionStore Store { get; } = new();
    public ScriptedRefresher Refresher { get; }

    public GoogleRecorderTestApp() => Refresher = new ScriptedRefresher(Store);

    public void SignIn(string email, string cookie, string person = TestPeople.Owner) =>
        Store.Data[(TestPeople.OwnerOf(person), GoogleRecorderServiceRegistration.Slug, email)] = new GoogleRecorderSession(email, cookie).ToJson();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<GoogleRecorderClient>();
            services.AddSingleton(sp => Google.Client(sp.GetRequiredService<TimeProvider>()));
            services.RemoveAll<ISiteSessionStore>();
            services.AddSingleton<ISiteSessionStore>(Store);
            services.RemoveAll<ISiteSessionRefresher>();
            services.AddSingleton<ISiteSessionRefresher>(Refresher);
        });
    }

    /// <summary>An MCP client connected by <paramref name="person"/> to the Google account <paramref name="email"/>.</summary>
    public McpTestClient McpFor(string email, string person = TestPeople.Owner) =>
        new(CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }),
            () => _tokens.GetOrAdd(person + "/" + email, async _ =>
                (await new OAuthDriver(this, person).ConnectAsync(OAuthDriver.Account(email, GoogleRecorderServiceRegistration.Slug),
                    BaseUrl + "/googlerecorder/mcp", GoogleRecorderServiceRegistration.Slug)).AccessToken),
            "/googlerecorder/mcp");

    /// <summary>The host's refresher as Google Recorder sees it: a new session stored and returned, null for signed out, or an error.</summary>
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
            var json = new GoogleRecorderSession(accountId, cookie).ToJson();
            await store.SetAsync(owner, site, accountId, json, ct);
            return json;
        }
    }
}
