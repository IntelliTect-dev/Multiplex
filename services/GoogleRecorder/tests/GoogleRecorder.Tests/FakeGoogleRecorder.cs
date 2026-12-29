using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Multiplex.Hosting;

namespace Multiplex.Sites.GoogleRecorder.Tests;

/// <summary>
/// A stand-in Google Recorder, answering in the shapes of the site's own page (capture of 2026-02): the client
/// configuration, the PlaybackService calls and the audio host. Every value is invented.
/// </summary>
public sealed class FakeGoogleRecorder : HttpMessageHandler
{
    public const string Email = "someone@example.test";
    public const string Cookie = "SID=fake-sid; SAPISID=fake-sapisid; HSID=fake-hsid";
    public const string ApiKey = "fake-api-key";
    public const string Standup = "0a1b2c3d-0000-4000-8000-000000000001";
    public const string Interview = "0a1b2c3d-0000-4000-8000-000000000002";
    public const string Silence = "0a1b2c3d-0000-4000-8000-000000000003";
    public static readonly byte[] Audio = [.. Enumerable.Range(0, 200_000).Select(i => (byte)i)];

    public sealed record Request(HttpMethod Method, Uri Url, string Body, IReadOnlyDictionary<string, string> Headers)
    {
        public string Name => Url.AbsolutePath.Split('/')[^1];
    }

    /// <summary>A recording as the site lists it: 28 values, most of them unused here.</summary>
    public static object?[] Recording(string id, string title, long created, object?[]? speakers = null, string location = "")
    {
        var r = new object?[28];
        (r[0], r[1], r[2], r[3]) = ("internal-" + id, title, new object[] { created.ToString(), 250_000_000 }, new object[] { "3723", 0 });
        (r[4], r[5], r[6], r[13]) = (47.5, -117.5, location, id);
        r[20] = new object[] { speakers ?? [new object[] { 1 }, new object[] { 2, "Sam" }] };
        r[22] = new object[] { new object[] { new object[] { "en-US", "52000" } }, new object[] { new object[] { "de-DE", "900" } } };
        return r;
    }

    public ConcurrentQueue<Request> Sent { get; } = new();

    public List<Request> Calls(string name) => [.. Sent.Where(r => r.Name == name)];

    /// <summary>Newest first, as the site lists them.</summary>
    public List<object?[]> Recordings { get; } =
    [
        Recording(Standup, "Standup", 1_770_000_300, location: "Spokane"),
        Recording(Interview, "Interview: part 1/2", 1_770_000_200),
        Recording(Silence, "Silence", 1_770_000_100, speakers: []),
    ];

    /// <summary>Who <c>/clientconfig</c> says is signed in with a cookie; null for no one, as the site answers signed out.</summary>
    public Func<string, string?> SignedInAs { get; set; } = cookie => cookie.Contains("fake-sid") ? Email : null;

    public string ApiUrl { get; set; } = "https://pixelrecorder-pa.clients6.google.com";

    /// <summary>What a request gets instead of its normal answer, or null for the normal one.</summary>
    public Func<Request, HttpResponseMessage?> Instead { get; set; } = _ => null;

    public GoogleRecorderClient Client(TimeProvider time, SiteGate? gate = null) => new(new HttpClient(this, disposeHandler: false), gate ?? Gate(time), time);

    /// <summary>A gate with no waits.</summary>
    public static SiteGate Gate(TimeProvider time) => new(new SiteGateOptions
    {
        Site = "Google Recorder", PageSpacing = TimeSpan.Zero, PageJitter = TimeSpan.Zero, ImageSpacing = TimeSpan.Zero, HourlyCap = 1000,
    }, time);

    public static HttpResponseMessage Json(string body, string type = "application/json+protobuf") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) };

    public static HttpResponseMessage Redirect(string to)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(to);
        return response;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
    {
        var body = message.Content is null ? "" : await message.Content.ReadAsStringAsync(ct);
        var request = new Request(message.Method, message.RequestUri!, body,
            message.Headers.Concat(message.Content?.Headers.AsEnumerable() ?? []).ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase));
        Sent.Enqueue(request);
        if (Instead(request) is { } answer) return answer;

        var url = request.Url.GetLeftPart(UriPartial.Path);
        if (url == "https://recorder.google.com/clientconfig")
        {
            var config = new Dictionary<string, string> { ["apiKey"] = ApiKey, ["firstPartyApiUrl"] = ApiUrl, ["fileDownloadUrl"] = "https://usercontent.recorder.google.com" };
            if (SignedInAs(request.Headers.GetValueOrDefault("Cookie", "")) is { } email) config["email"] = email;
            return Json(")]}'\n" + JsonSerializer.Serialize(config), "application/json");
        }
        if (url.StartsWith("https://usercontent.recorder.google.com/download/playback/", StringComparison.Ordinal))
        {
            var audio = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Audio) };
            audio.Content.Headers.ContentType = new("audio/mp4");
            return audio;
        }
        Assert.StartsWith("https://pixelrecorder-pa.clients6.google.com/$rpc/java.com.google.wireless.android.pixel.recorder.protos.PlaybackService/", url);
        var arguments = JsonDocument.Parse(body).RootElement;
        switch (request.Name)
        {
            case "GetRecordingList":
                var before = arguments[0][0].GetInt64() + arguments[0][1].GetInt64() / 1e9;
                var older = Recordings.Where(r => long.Parse((string)((object[])r[2]!)[0]) + 0.25 < before - 1e-7).ToList();
                var page = older.Take(arguments[1].GetInt32()).ToList();
                return Json(page.Count == 0 ? "[]" : JsonSerializer.Serialize(page.Count < older.Count ? new object[] { page, 1 } : [page]));
            case "GetRecordingInfo":
                var one = Recordings.FirstOrDefault(r => (string?)r[13] == arguments[0].GetString());
                return Json(one is null ? "[]" : JsonSerializer.Serialize(new object?[] { one, 1, null, "https://usercontent.recorder.google.com/x", 1 }));
            case "GetTranscription":
                return Json(arguments[0].GetString() == Silence ? "[]" : Transcript);
            default:
                throw new InvalidOperationException("Unexpected call: " + request.Name);
        }
    }

    /// <summary>Two segments; the first changes speaker in its middle.</summary>
    public const string Transcript =
        """
        [[
          [[["good","Good","0","300",null,null,[1,1]],["morning","morning.","300","900",null,null,[0,1]],["hi",null,"1000","1200",null,null,[1,2]],["all","all.","1200","1500",null,null,[0,2]]],0,"en-US"],
          [[["bye","Bye.","3723000","3723500",null,null,[1,3]]],0,"en-US"]
        ]]
        """;
}
