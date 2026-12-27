using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Multiplex.Hosting;

namespace Multiplex.Sites.GoogleTakeout.Tests;

/// <summary>
/// A stand-in Google Takeout, answering in the shapes of the site's own page (capture of 2026-12): the page with its
/// product list, and the batchexecute calls. Every value is invented.
/// </summary>
public sealed class FakeGoogleTakeout : HttpMessageHandler
{
    public const string Email = "someone@example.test";
    public const string Cookie = "SID=fake-sid; SAPISID=fake-sapisid; HSID=fake-hsid";
    public const string AtToken = "fake-at-token:1798380000000";
    public const string ListId = "00000000-0000-4000-8000-000000000001";
    public const string Done = "0a1b2c3d-0000-4000-8000-000000000001";
    public const string Running = "0a1b2c3d-0000-4000-8000-000000000002";
    public const string Stopped = "0a1b2c3d-0000-4000-8000-000000000003";

    /// <summary>When the exports below were made: 2026-12-27 13:31:19 UTC.</summary>
    public static readonly DateTimeOffset Made = DateTimeOffset.FromUnixTimeMilliseconds(1_798_378_279_280);

    public sealed record Request(HttpMethod Method, Uri Url, string Body, IReadOnlyDictionary<string, string> Headers)
    {
        /// <summary>The call's id, or "page" for the page.</summary>
        public string Name => HttpUtility.ParseQueryString(Url.Query)["rpcids"] ?? "page";

        /// <summary>The call's arguments, as the JSON text inside the form.</summary>
        public string Arguments => JsonDocument.Parse(HttpUtility.ParseQueryString(Body)["f.req"]!).RootElement[0][0][1].GetString()!;
    }

    public ConcurrentQueue<Request> Sent { get; } = new();

    public List<Request> Calls(string name) => [.. Sent.Where(r => r.Name == name)];

    /// <summary>Who the page says is signed in with a cookie; null for no one.</summary>
    public Func<string, string?> SignedInAs { get; set; } = cookie => cookie.Contains("fake-sid") ? Email : null;

    /// <summary>What a request gets instead of its normal answer, or null for the normal one.</summary>
    public Func<Request, HttpResponseMessage?> Instead { get; set; } = _ => null;

    /// <summary>What a call answers instead of its normal payload, as JSON text.</summary>
    public Dictionary<string, Func<string>> Payloads { get; } = [];

    /// <summary>The exports, newest first, as a call for one export answers them.</summary>
    public Dictionary<string, object?[]> Exports { get; } = new()
    {
        [Running] = Export(Running, progress: 0, running: true, finished: null, bytes: 0, products: [("photos", "Google Photos", 0)]),
        [Stopped] = Export(Stopped, canceled: true, bytes: 0),
        [Done] = Export(Done, files: [("takeout-1-001.zip", 441, 1, 0), ("takeout-001.zip", 52628, 0, 1)]),
    };

    /// <summary>How many status answers after a cancellation still say in progress.</summary>
    public int SlowCancel { get; set; }

    public bool HasSchedule { get; set; }

    public static object?[] Export(string id, int progress = 100, bool running = false, bool canceled = false, long? finished = 1_798_378_284_147,
        long bytes = 53069, (string Id, string Name, long Bytes)[]? products = null, (string Name, long Bytes, int Downloads, int Report)[]? files = null)
    {
        var e = new object?[34];
        (e[0], e[1], e[2], e[4], e[6]) = ("ac.t.ta", id, "December 27, 2026", "January 3, 2027", bytes);
        e[7] = (products ?? [("tasks", "Tasks", 348)]).Select(p => new object?[] { p.Id, p.Name, "https://example.com/icon.png", null, p.Bytes, null, false, null, "https://example.com/icon.png" }).ToArray();
        e[8] = files?.Select(f => File(f.Name, f.Bytes, f.Downloads, f.Report)).ToArray();
        (e[9], e[11], e[18], e[21]) = (progress, false, 5, canceled);
        (e[22], e[23], e[24]) = (1_798_378_279_280, finished, 1_798_983_084_147);
        (e[29], e[31], e[32], e[33]) = (running, "100000000000000000001", 1_073_741_824, 0);
        return e;
    }

    public static object?[] File(string name, long bytes, int downloads, int report) => [name, bytes, downloads, null, null, 5, null, "", report];

    public GoogleTakeoutClient Client(TimeProvider time, SiteGate? gate = null) =>
        new(new HttpClient(this, disposeHandler: false), gate ?? Gate(time), time) { PollDelay = TimeSpan.Zero };

    /// <summary>A gate with no waits.</summary>
    public static SiteGate Gate(TimeProvider time) => new(new SiteGateOptions
    {
        Site = "Google Takeout", PageSpacing = TimeSpan.Zero, PageJitter = TimeSpan.Zero, ImageSpacing = TimeSpan.Zero, HourlyCap = 1000,
    }, time);

    public static HttpResponseMessage Redirect(string to)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(to, UriKind.RelativeOrAbsolute);
        return response;
    }

    public static HttpResponseMessage Html(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/html") };

    /// <summary>The page, with another data block and a script around the product list, as the site has them.</summary>
    public static string Page(string? email) =>
        $$$"""
        <!doctype html><html><head><script nonce="x">window.WIZ_global_data = {"FdrFJe":"-123456789","SNlM0e":"{{{AtToken}}}","cfb2h":"boq_takeoutuiserver_20261220.00_p0"{{{(email is null ? "" : $",\"oPEP7c\":\"{email}\"")}}} };</script></head><body>
        <script nonce="x">AF_initDataCallback({key: 'ds:0', hash: '1', data:[["photos",[1,2]]], sideChannel: {}});</script>
        <script nonce="x">AF_initDataCallback({key: 'ds:2', hash: '2', data:[[[
          ["bond","Access Log Activity","https://example.com/icon.png",[["ac.t.c.ec",null,"","",[""],"Account Access Activity",[["CSV"]],"text",null,"111111111"]],null,["",""],null,null,"https://example.com/icon.png",null,1],
          ["photos","Google Photos","https://example.com/icon.png",[["ac.t.c.ec",null,"","",[""],"Photos \u0026 videos",[["JPG"]],"text",null,"-222222222"]],null,[""],null,null,"https://example.com/icon.png",null,0],
          ["tasks","Tasks","https://example.com/icon.png",[["ac.t.c.ec",null,"","",[""],"Task",[["JSON","text","text"]],"text",null,"-555555555"]],null,[""],null,null,"https://example.com/icon.png",5,0]
        ],null,[["{{{ListId}}}"]],null,null,[5,1,3,6],1,0,1,0,1,null,["plus_photos","photos","youtube"]],null,null,null,5], sideChannel: {}});</script>
        </body></html>
        """;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
    {
        var body = message.Content is null ? "" : await message.Content.ReadAsStringAsync(ct);
        var request = new Request(message.Method, message.RequestUri!, body,
            message.Headers.Concat(message.Content?.Headers.AsEnumerable() ?? []).ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase));
        Sent.Enqueue(request);
        if (Instead(request) is { } answer) return answer;

        Assert.Equal("https://takeout.google.com", request.Url.GetLeftPart(UriPartial.Authority));
        if (request.Name == "page")
        {
            return SignedInAs(request.Headers.GetValueOrDefault("Cookie", "")) is { } email
                ? Html(Page(email))
                : Redirect("https://accounts.google.com/ServiceLogin?continue=https://takeout.google.com/");
        }
        Assert.Equal("/_/TakeoutUi/data/batchexecute", request.Url.AbsolutePath);
        Assert.Equal(AtToken, HttpUtility.ParseQueryString(body)["at"]);
        return Answer(request.Name, Payloads.TryGetValue(request.Name, out var payload) ? payload() : Payload(request));
    }

    /// <summary>A batchexecute answer holding one call's payload, or refusing the call when it is null.</summary>
    public static HttpResponseMessage Answer(string rpcId, string? payload)
    {
        var frame = JsonSerializer.Serialize(new object?[] { new object?[] { "wrb.fr", rpcId, payload, null, null, payload is null ? new[] { 5 } : null, "generic" } });
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($")]}}'\n\n{frame.Length}\n{frame}\n", Encoding.UTF8, "application/json") };
    }

    private string? Payload(Request request)
    {
        var arguments = JsonDocument.Parse(request.Arguments).RootElement;
        switch (request.Name)
        {
            case "OIek4b":
                Assert.Equal(ListId, arguments[0][0].GetString());
                // Google prepares the choices while the page asks again.
                return Calls("OIek4b").Count switch
                {
                    1 => """["ac.t.lcr",null,false]""",
                    2 => $$"""["ac.t.lcr",[["{{ListId}}","bond",[["activities","Activities"],["devices","Devices"]]]],false]""",
                    _ => $$"""["ac.t.lcr",[["{{ListId}}","photos",[["EgUyAwjqDw","Photos from 2026"],["album-1","Lake trip"]]]],true]""",
                };
            case "fhjYTc":
                var list = Exports.Values.Select(Listed).ToArray();
                object? schedules = HasSchedule ? new object[] { new object[] { "00000000-0000-4000-8000-000000000004", 6, 5, 2, "February 27, 2027" } } : null;
                return JsonSerializer.Serialize(new object?[] { list.Length == 0 ? null : list, null, schedules, "100000000000000000001", false, list });
            case "jODH4c":
                Assert.Equal("ac.t.saq", arguments[0].GetString());
                if (!Exports.TryGetValue(arguments[1].GetString()!, out var export)) return "[]";
                if (Calls("PYuuZe").Count > 0 && SlowCancel-- <= 0 && export[29] is true)
                    (export[9], export[21], export[23], export[29]) = (100, true, 1_798_378_400_313, false);
                return JsonSerializer.Serialize(new object[] { export });
            case "PYuuZe":
                Assert.Equal("ac.t.ct", arguments[0].GetString());
                return """["ac.t.ctr",2]""";
            default:
                throw new InvalidOperationException("Unexpected call: " + request.Name);
        }
    }

    /// <summary>An export as the list has it: the report apart from the data files, and who asked for it.</summary>
    private static object?[] Listed(object?[] export)
    {
        var e = (object?[])export.Clone();
        e[14] = new[] { "December 27, 2026", "5:31 AM", "192.0.2.1" };
        if (e[8] is object?[][] files)
        {
            e[8] = files.Where(f => f[8] is 0).ToArray();
            e[27] = files.FirstOrDefault(f => f[8] is 1);
        }
        return [null, e];
    }
}
