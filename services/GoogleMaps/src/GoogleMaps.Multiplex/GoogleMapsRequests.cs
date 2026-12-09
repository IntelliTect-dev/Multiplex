using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>
/// Builds the requests Google Maps' own page sends, minus everything tied to a page load: no <c>psi</c>, no
/// <c>kEI</c> session block, no <c>at</c> token and no <c>!50s</c> page token. Each shape was checked live over plain
/// HTTPS without cookies on 2026-12-05 (README.md, "Requests").
/// </summary>
public static partial class GoogleMapsRequests
{
    public const string Origin = "https://www.google.com";
    public const int MaxStops = 25;
    public const int MaxResults = 20;
    public const int MaxText = 500;

    /// <summary>
    /// The query every call sends: signed out <c>authuser=0</c>; signed in, the account's email, never an index (Google
    /// falls back silently to the first signed-in account for an index it does not know).
    /// </summary>
    private static string Common(string? authUser) =>
        $"authuser={(authUser is null ? "0" : Uri.EscapeDataString(authUser))}&hl=en&gl=us";

    /// <summary>The middle of the contiguous United States, used when a search names no place to look around.</summary>
    private static readonly GoogleMapsPoint UnitedStates = new(39.8283, -98.5795);

    /// <summary>
    /// What a search asks Google to fill in for each place (hours, phone, website and so on): the Maps page's own
    /// field list from the 2026-12-04 capture, constant across page loads, with its session block (<c>!22m</c>) taken out.
    /// </summary>
    private const string SearchFields =
        "!10b1!12m27!1m5!18b1!30b1!31m1!1b1!34e1!2m4!5m1!6e2!20e3!39b1!10b1!12b1!13b1!16b1!17m1!3e1!20m3!5e2!6b1!14b1"
        + "!46m1!1b0!96b1!99b1!105m1!1b1!19m4!2m3!1i360!2i120!4i8!20m65!2m2!1i203!2i100!3m2!2i4!5b1!6m6!1m2!1i86!2i86"
        + "!1m2!1i408!2i240!7m33!1m3!1e1!2b0!3e3!1m3!1e2!2b1!3e2!1m3!1e2!2b0!3e3!1m3!1e8!2b0!3e3!1m3!1e10!2b0!3e3!1m3"
        + "!1e10!2b1!3e2!1m3!1e10!2b0!3e4!1m3!1e9!2b1!3e2!2b1!9b0!15m16!1m7!1m2!1m1!1e2!2m2!1i195!2i195!3i20!1m7!1m2"
        + "!1m1!1e2!2m2!1i195!2i195!3i20!24m110!1m27!13m9!2b1!3b1!4b1!6i1!8b1!9b1!14b1!20b1!25b1!18m16!3b1!4b1!5b1!6b1"
        + "!9b1!13b1!14b1!17b1!20b1!21b1!22b1!32b1!33m1!1b1!34b1!36e2!10m1!8e3!11m1!3e1!17b1!20m2!1e3!1e6!24b1!25b1"
        + "!26b1!27b1!29b1!30m1!2b1!36b1!37b1!39m3!2m2!2i1!3i1!43b1!52b1!54m1!1b1!55b1!56m1!1b1!61m2!1m1!1e1!65m5!3m4"
        + "!1m3!1m2!1i224!2i298!72m22!1m8!2b1!5b1!7b1!12m4!1b1!2b1!4m1!1e1!4b1!8m10!1m6!4m1!1e1!4m1!1e3!4m1!1e4"
        + "!3sother_user_google_review_posts__and__hotel_and_vr_partner_review_posts!6m1!1e1!9b1!89b1!90m2!1m1!1e2"
        + "!98m4!1b1!2b1!3b1!6b0!103b1!113b1!114m3!1b1!2m1!1b1!117b1!122m1!1b1!126b1!127b1!128m1!1b1!26m4!2m3!1i80"
        + "!2i92!4i8!30m28!1m6!1m2!1i0!2i0!2m2!1i530!2i564!1m6!1m2!1i1226!2i0!2m2!1i1276!2i564!1m6!1m2!1i0!2i0!2m2"
        + "!1i1276!2i20!1m6!1m2!1i0!2i544!2m2!1i1276!2i564!34m19!2b1!3b1!4b1!6b1!8m6!1b1!3b1!4b1!5b1!6b1!7b1!9b1"
        + "!12b1!14b1!20b1!23b1!25b1!26b1!31b1!37m1!1e81!42b1!47m0!49m10!3b1!6m2!1b1!2b1!7m2!1e3!2b1!8b1!9b1!10e2"
        + "!50m4!2e2!3m2!1b1!3b1!67m3!7b1!10b1!14b1!69i805!77b1";

    public static Uri ReviewsUrl { get; } =
        new($"{Origin}/maps/_/MapsWizUi/data/batchexecute?rpcids=qv9Egd&source-path=%2Fmaps&hl=en&rt=c");

    [GeneratedRegex("^0x[0-9a-f]{1,16}:0x[0-9a-f]{1,16}$")]
    private static partial Regex FeatureId();

    /// <summary>A place search: up to <paramref name="count"/> places for <paramref name="query"/>, around <paramref name="near"/>.</summary>
    public static Uri Search(string query, int count, GoogleMapsPoint? near, string? authUser = null)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new McpException("query is empty: say what to search for, e.g. \"coffee near Pike Place Market\".");
        RequireLength(query, "query");
        if (count is < 1 or > MaxResults) throw new McpException($"limit must be 1 to {MaxResults}; it was {count}.");
        if (near is { Latitude: < -90 or > 90 or double.NaN })
            throw new McpException($"latitude must be -90 to 90; it was {near.Latitude.ToString(CultureInfo.InvariantCulture)}.");
        if (near is { Longitude: < -180 or > 180 or double.NaN })
            throw new McpException($"longitude must be -180 to 180; it was {near.Longitude.ToString(CultureInfo.InvariantCulture)}.");
        var center = near ?? UnitedStates;
        var span = near is null ? 5_000_000 : 50_000;
        var pb = $"!4m12!1m3!1d{Number(span)}!2d{Number(center.Longitude)}!3d{Number(center.Latitude)}"
                 + $"!2m3!1f0!2f0!3f0!3m2!1i1024!2i768!4f13.1!7i{count}{SearchFields}";
        return new Uri($"{Origin}/search?tbm=map&{Common(authUser)}&q={Uri.EscapeDataString(query.Trim())}&pb={Uri.EscapeDataString(pb)}");
    }

    /// <summary>One place's details, by its feature id (<c>0x...:0x...</c>).</summary>
    public static Uri Place(string placeId, string? authUser = null) =>
        new($"{Origin}/maps/preview/place?{Common(authUser)}&pb={Uri.EscapeDataString("!1m1!1s" + RequirePlaceId(placeId))}");

    /// <summary>The reviews call's address signed in: the same, plus the account's <c>authuser</c>.</summary>
    public static Uri ReviewsUrlFor(string? authUser) =>
        authUser is null ? ReviewsUrl : new($"{ReviewsUrl.AbsoluteUri}&authuser={Uri.EscapeDataString(authUser)}");

    /// <summary>
    /// The body of the reviews call (<c>qv9Egd</c>) in <paramref name="sort"/> order. Signed out it is the first page with
    /// no <c>kEI</c> and no <c>at</c>. Signed in it carries the page's <paramref name="kei"/> at <c>[4][0]</c>, the
    /// <paramref name="continuation"/> from the previous page at <c>[1][1]</c>, and the page's <paramref name="at"/>.
    /// </summary>
    public static string ReviewsBody(string placeId, GoogleMapsReviewSort sort, string? continuation = null, string? kei = null, string? at = null)
    {
        // The Maps page's own request; only the feature id (checked, so it needs no escaping), the sort, the page's
        // kEI and the continuation change. Page size 10 at [1][0].
        var inner = $"[[[\"{RequirePlaceId(placeId)}\"],null,null,null,null,[null,null,null,[[1],[3]]]],[10,{JsonSerializer.Serialize(continuation ?? "")}],null,null,"
                    + $"[{(kei is null ? "null" : JsonSerializer.Serialize(kei))},null,null,null,null,null,81],null,null,[null,1,1,null,1,null,1,null,null,null,null,[1,1,null,[[1]]]],"
                    + $"null,null,[3,1,null,null,null,[2]],null,[{(int)sort}]]";
        var freq = JsonSerializer.Serialize(new object?[] { new object?[] { new object?[] { "qv9Egd", inner, null, "generic" } } });
        return "f.req=" + Uri.EscapeDataString(freq) + (at is null ? "" : "&at=" + Uri.EscapeDataString(at));
    }

    /// <summary>A review page token from this service, checked before it reaches a request: Google's own, of base64 characters.</summary>
    public static string RequireReviewsToken(string? token)
    {
        var t = token?.Trim() ?? "";
        return ReviewsToken().IsMatch(t)
            ? t
            : throw new McpException("pageToken is not a reviews page token from this service: pass nextPageToken from the previous answer, or leave it out for the first page.");
    }

    [GeneratedRegex("^[A-Za-z0-9+/=_-]{8,512}$")]
    private static partial Regex ReviewsToken();

    /// <summary>Directions through every stop in order, with the travel mode, time and avoid options.</summary>
    public static Uri Directions(GoogleMapsDirectionsRequest request, string? authUser = null)
    {
        var stops = request.Stops ?? [];
        if (stops.Count is < 2 or > MaxStops)
            throw new McpException($"stops needs 2 to {MaxStops} places in travel order (start, any stops, destination); it had {stops.Count}.");
        if (stops.Any(string.IsNullOrWhiteSpace))
            throw new McpException("Every one of stops must name a place or address; one was empty.");
        foreach (var stop in stops) RequireLength(stop, "Each of stops");
        if (request.DepartAt is not null && request.ArriveBy is not null)
            throw new McpException("Give departAt or arriveBy, not both.");

        var pb = new StringBuilder();
        foreach (var stop in stops) pb.Append("!1m1!1s").Append(Escape(stop.Trim()));

        var options = new List<string>();
        if (request.AvoidHighways || request.AvoidTolls)
        {
            var avoid = (request.AvoidHighways ? "!1b1" : "") + (request.AvoidTolls ? "!2b1" : "");
            options.Add($"!2m{(request.AvoidHighways ? 1 : 0) + (request.AvoidTolls ? 1 : 0)}{avoid}");
        }
        if ((request.DepartAt ?? request.ArriveBy) is { } at)
        {
            // Google reads !3j as the clock time where the trip starts (or ends), written as if it were UTC.
            var seconds = new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Unspecified), TimeSpan.Zero).ToUnixTimeSeconds();
            options.Add($"!19m3!1e{(request.ArriveBy is null ? 0 : 1)}!2e2!3j{seconds.ToString(CultureInfo.InvariantCulture)}");
        }
        options.Add($"!20m2!1e{(int)request.Mode}!2e3");
        pb.Append("!6m").Append(options.Sum(o => o.Count(c => c == '!'))).Append(string.Concat(options));

        return new Uri($"{Origin}/maps/preview/directions?{Common(authUser)}&pb={Uri.EscapeDataString(pb.ToString())}");
    }

    /// <summary>The feature id a place is known by, checked so nothing else reaches a <c>pb</c>.</summary>
    public static string RequirePlaceId(string? placeId)
    {
        var id = placeId?.Trim().ToLowerInvariant() ?? "";
        return FeatureId().IsMatch(id)
            ? id
            : throw new McpException(
                $"placeId '{(id.Length > 60 ? id[..60] + "..." : id)}' is not a Google Maps place id: use the placeId (0x...:0x...) from googlemaps_search (or googlemaps-noauth_search).");
    }

    /// <summary>Text a person types into Maps is short; a longer one is refused rather than sent.</summary>
    private static void RequireLength(string text, string name)
    {
        if (text.Trim().Length > MaxText)
            throw new McpException($"{name} must be at most {MaxText} characters; it was {text.Trim().Length}.");
    }

    /// <summary>A text value inside <c>pb</c>: its own syntax characters written the way the Maps page writes them.</summary>
    private static string Escape(string text) => text.Replace("*", "*2A", StringComparison.Ordinal).Replace("!", "*21", StringComparison.Ordinal);

    private static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
