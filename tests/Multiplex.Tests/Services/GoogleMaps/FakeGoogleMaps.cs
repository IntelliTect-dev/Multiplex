using System.Net;
using System.Text;

namespace Multiplex.Tests.Services.GoogleMaps;

// The stand-in Google these tests and the PowerShell module's tests (#473) share; one copy, kept here.

internal static class GoogleMapsFixture
{
    public static string Read(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Services", "GoogleMaps", "Fixtures", name));

    /// <summary>The same answer with every hotel's prices taken out: the lowest price and the offers.</summary>
    public static string StripPrices(string fixture)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(fixture[4..])!.AsArray();
        var places = root[64] is { } list ? list.AsArray().Select(r => r![1]!) : root[0]![1]!.AsArray().Select(r => r![14]!);
        foreach (var place in places)
            if (place[35] is System.Text.Json.Nodes.JsonArray hotel)
            {
                hotel[9] = null;
                hotel[44] = new System.Text.Json.Nodes.JsonArray();
            }
        return ")]}'\n" + root.ToJsonString();
    }
}

/// <summary>
/// A fake www.google.com for the Maps endpoints: it serves the saved answers by path. <see cref="Next"/>, when set,
/// answers every request instead.
/// </summary>
internal sealed class FakeGoogleMaps : HttpMessageHandler
{
    public sealed record Request(HttpMethod Method, Uri Url, IReadOnlyDictionary<string, string> Headers, string Body);

    private readonly Lock _lock = new();
    private readonly List<Request> _requests = [];

    public Func<HttpResponseMessage>? Next { get; set; }

    /// <summary>Answers a request it recognises (by path, say) instead of the saved answer; null passes it on.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? When { get; set; }

    public IReadOnlyList<Request> Requests { get { lock (_lock) return [.. _requests]; } }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(" ", h.Value), StringComparer.OrdinalIgnoreCase);
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        lock (_lock) _requests.Add(new Request(request.Method, request.RequestUri!, headers, body));
        if (Next is { } next) return next();
        if (When?.Invoke(request) is { } answer) return answer;

        var query = Uri.UnescapeDataString(request.RequestUri!.Query);
        var fixture = request.RequestUri.AbsolutePath switch
        {
            // A dated hotel search carries the request block; an area's has "hotels in", one hotel's its name.
            "/search" when query.Contains("!22m5") => query.Contains("q=hotels in") ? "hotels-search.json" : "hotel-one.json",
            "/search" when query.Contains("q=things to do in") => "search-things-to-do.json",
            "/search" when query.Contains("q=restaurants") => "search-restaurants.json",
            "/search" => query.Contains("Rockwood") ? "search-single.json" : "search-coffee.json",
            "/maps/preview/place" when query.Contains("0x1111111111111111") => "place-hotel.json",
            "/maps/preview/place" => "place-rockwood.json",
            // Signed in (authuser is an email): a page with a continuation, then the last page.
            "/maps/_/MapsWizUi/data/batchexecute" when query.Contains("authuser=") && body.Contains("fake-review-continuation-1") => "signedin-reviews-last.txt",
            "/maps/_/MapsWizUi/data/batchexecute" when query.Contains("authuser=") => "signedin-reviews-page1.txt",
            "/maps/_/MapsWizUi/data/batchexecute" => "reviews-rockwood.txt",
            "/maps" => "signedin-maps-page.html",
            "/locationhistory/preview/mas" => "signedin-lists.json",
            "/maps/preview/entitylist/getlist" when query.Contains("!5B") => "signedin-list-empty.json",
            "/maps/preview/entitylist/getlist" => "signedin-list-page1.json",
            "/maps/preview/entitylist/create" => "signedin-list-created.json",
            "/maps/preview/entitylist/update" or "/maps/preview/entitylist/delete" or "/maps/preview/entitylist/createitem"
                or "/maps/preview/entitylist/deleteitem" => "signedin-list-write.json",
            "/maps/preview/directions" when query.Contains("!1e3") => "directions-transit.json",
            "/maps/preview/directions" when query.Contains("Medical Lake") => "directions-multistop-avoid.json",
            "/maps/preview/directions" => "directions-driving.json",
            _ => null,
        };
        return fixture is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") }
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(GoogleMapsFixture.Read(fixture), Encoding.UTF8, "application/json"),
            };
    }
}
