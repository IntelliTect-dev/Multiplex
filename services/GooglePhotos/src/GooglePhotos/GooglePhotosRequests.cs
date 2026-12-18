using System.Globalization;
using System.Text.Json.Nodes;

namespace Multiplex.Sites.GooglePhotos;

/// <summary>
/// The arguments of Google Photos' read RPCs, as the web app sends them (api-surface.md, "batchexecute"), and the
/// batchexecute address. Positions not described there are sent as null.
/// </summary>
public static class GooglePhotosRequests
{
    /// <summary>The web app's origin.</summary>
    public static readonly Uri Origin = new("https://photos.google.com/");

    /// <summary>Search, all forms (<c>EzkLib</c>).</summary>
    public const string SearchRpc = "EzkLib";

    /// <summary>The library's date index (<c>rJ0tlb</c>).</summary>
    public const string DateIndexRpc = "rJ0tlb";

    /// <summary>An item as the viewer opens it (<c>VrseUb</c>).</summary>
    public const string DetailRpc = "VrseUb";

    /// <summary>The info panel (<c>fDcn4b</c>).</summary>
    public const string InfoRpc = "fDcn4b";

    /// <summary>The most items one search page asks for; the web app asks for 50 or 100.</summary>
    public const int MaxPageSize = 100;

    /// <summary>The batchexecute address for <paramref name="rpcId"/>, with the page's <paramref name="fSid"/> and <paramref name="bl"/>.</summary>
    public static Uri BatchUrl(string rpcId, string? fSid, string? bl, long requestId, string? authUser = null)
    {
        var query = new List<string>
        {
            "rpcids=" + Uri.EscapeDataString(rpcId),
            "source-path=%2F",
        };
        if (fSid is not null) query.Add("f.sid=" + Uri.EscapeDataString(fSid));
        if (bl is not null) query.Add("bl=" + Uri.EscapeDataString(bl));
        query.Add("hl=en");
        if (authUser is not null) query.Add("authuser=" + Uri.EscapeDataString(authUser));
        query.Add("_reqid=" + requestId.ToString(CultureInfo.InvariantCulture));
        query.Add("rt=c");
        return new Uri(Origin, "_/PhotosUi/data/batchexecute?" + string.Join('&', query));
    }

    /// <summary>The first and last years a month search accepts.</summary>
    public const int FirstYear = 1800, LastYear = 9999;

    /// <summary>A month search: the items taken in <paramref name="year"/> and <paramref name="month"/>.</summary>
    public static string MonthSearch(int year, int month, string? pageToken = null, int pageSize = MaxPageSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(year, FirstYear);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(year, LastYear);
        ArgumentOutOfRangeException.ThrowIfLessThan(month, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(month, 12);
        var query = new JsonArray(null, new JsonArray(new JsonArray(new JsonArray(null, null, null, new JsonArray(new JsonArray(year, month, 0))))));
        return Search(query, pageToken, pageSize, null, null);
    }

    /// <summary>A free-text search, as typed into the search box. Google's search is semantic: objects, places and dates match.</summary>
    public static string TextSearch(string text, string? pageToken = null, int pageSize = MaxPageSize)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return Search(new JsonArray(text), pageToken, pageSize, 3, new JsonArray(1, 1));
    }

    /// <summary>One person's photos, by the person cluster key the People list gives.</summary>
    public static string PersonSearch(string personKey, string? pageToken = null, int pageSize = MaxPageSize)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(personKey);
        var query = new JsonArray(null, new JsonArray(new JsonArray(new JsonArray(new JsonArray(new JsonArray(null, personKey))))));
        return Search(query, pageToken, pageSize, null, null);
    }

    /// <summary>A media-type collection, such as all videos.</summary>
    public static string MediaTypeSearch(GooglePhotosMediaType type, string? pageToken = null, int pageSize = MaxPageSize)
    {
        var query = new JsonArray(null, new JsonArray(new JsonArray(new JsonArray(null, null, null, null, new JsonArray((int)type)))));
        return Search(query, pageToken, pageSize, null, null);
    }

    /// <summary>The date index: <c>[&lt;token&gt;, null, 1]</c>, the token null for the first call.</summary>
    public static string DateIndex(string? token = null) => new JsonArray(token, null, 1).ToJsonString();

    /// <summary>An item's detail: <c>[&lt;media key&gt;, null, null, 1]</c>.</summary>
    public static string Detail(string mediaKey) => new JsonArray(RequireKey(mediaKey), null, null, 1).ToJsonString();

    /// <summary>An item's info panel: <c>[&lt;media key&gt;]</c>.</summary>
    public static string Info(string mediaKey) => new JsonArray(RequireKey(mediaKey)).ToJsonString();

    /// <summary>
    /// The search arguments: <c>[2]</c> the page token (from the second page on), <c>[4]</c> the page size (null on a
    /// continuation, as the web app sends it), <c>[6]</c> 1, <c>[7]</c> the query, <c>[8]</c> and <c>[9]</c> as the query form needs.
    /// </summary>
    private static string Search(JsonArray query, string? pageToken, int pageSize, int? form, JsonArray? options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, MaxPageSize);
        var continuing = !string.IsNullOrEmpty(pageToken);
        return new JsonArray(
            null, null, continuing ? pageToken : null, null, continuing ? null : pageSize, null, 1, query, form, options).ToJsonString();
    }

    private static string RequireKey(string mediaKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaKey);
        return mediaKey.Trim();
    }
}
