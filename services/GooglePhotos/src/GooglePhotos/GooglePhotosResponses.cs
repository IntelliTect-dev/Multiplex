using System.Text.Json;
using Multiplex.Hosting;
using Multiplex.Sites.Google.Web;

namespace Multiplex.Sites.GooglePhotos;

/// <summary>
/// Reads Google Photos' answers, by the positions in api-surface.md. A value that is missing or of the wrong kind reads
/// as null; an answer without the shape every call needs is a <see cref="SiteLayoutChangedException"/>.
/// </summary>
public static class GooglePhotosResponses
{
    /// <summary>The site name errors carry.</summary>
    public const string Site = "Google Photos";

    /// <summary>Reads a search answer (<c>EzkLib</c>): <c>[0]</c> the items, <c>[1]</c> the next-page token, empty on the last page.</summary>
    public static GooglePhotosPage ParseSearch(string body)
    {
        using var payload = BatchExecute.Payload(body, GooglePhotosRequests.SearchRpc, Site);
        var root = RequireArray(payload.RootElement, "the search answer");
        var items = root.Items(0).Select(ReadItem).OfType<GooglePhotosItem>().ToList();
        return new GooglePhotosPage(items, root.Raw(1) is { Length: > 0 } token ? token : null);
    }

    /// <summary>Reads the date index (<c>rJ0tlb</c>): <c>[1]</c> the ranges as <c>[start ms, end ms, count, ...]</c>, <c>[2]</c> the next token.</summary>
    public static GooglePhotosDateIndex ParseDateIndex(string body)
    {
        using var payload = BatchExecute.Payload(body, GooglePhotosRequests.DateIndexRpc, Site);
        var root = RequireArray(payload.RootElement, "the date index");
        var ranges = new List<GooglePhotosDateRange>();
        foreach (var r in root.Items(1))
        {
            if (r.Long(0) is not { } start || r.Long(1) is not { } end || r.Int(2) is not { } count) continue;
            if (Instant(start) is not { } s || Instant(end) is not { } e) continue;
            ranges.Add(new GooglePhotosDateRange(s, e, count));
        }
        return new GooglePhotosDateIndex(ranges, root.Raw(2) is { Length: > 0 } token ? token : null);
    }

    /// <summary>Reads an item's detail (<c>VrseUb</c>): <c>[0]</c> the item, <c>[0][1][8][4]</c> its camera, <c>[1]</c> the original's URL.</summary>
    public static GooglePhotosDetail ParseDetail(string body)
    {
        using var payload = BatchExecute.Payload(body, GooglePhotosRequests.DetailRpc, Site);
        var root = RequireArray(payload.RootElement, "the item detail");
        var item = root.At(0) is { } i ? ReadItem(i) : null;
        if (item is null) throw new SiteNotFoundException("Google Photos has no item with that media key in this account.");
        return new GooglePhotosDetail(item, root.Raw(1), ReadCamera(root.At(0, 1, 8, 4)));
    }

    /// <summary>Reads an item's info panel (<c>fDcn4b</c>); the values sit inside <c>[0]</c>.</summary>
    public static GooglePhotosInfo ParseInfo(string body)
    {
        using var payload = BatchExecute.Payload(body, GooglePhotosRequests.InfoRpc, Site);
        var info = RequireArray(payload.RootElement, "the info panel").At(0);
        if (info?.Raw(0) is not { } key) throw new SiteNotFoundException("Google Photos has no item with that media key in this account.");
        var i = info.Value;
        return new GooglePhotosInfo(
            key,
            i.Raw(1) is { Length: > 0 } description ? description : null,
            i.Raw(2),
            Time(i.Long(3), i.Long(4)),
            i.Long(5),
            i.Int(6),
            i.Int(7),
            ReadLocation(i.At(9, 0)),
            ReadCamera(i.At(23)),
            i.Raw(11));
    }

    /// <summary>An item in the search layout, or null when it has no media key.</summary>
    internal static GooglePhotosItem? ReadItem(JsonElement e) =>
        e.Raw(0) is { Length: > 0 } key
            ? new GooglePhotosItem(key, e.Raw(1, 0), e.Int(1, 1), e.Int(1, 2), Time(e.Long(2), e.Long(4)), e.Raw(3),
                Instant(e.Long(5)))
            : null;

    /// <summary>
    /// A Unix time in milliseconds at its time-zone offset in milliseconds. An offset that is not whole minutes within
    /// 14 hours is ignored (the time is given in UTC) rather than guessed.
    /// </summary>
    internal static DateTimeOffset? Time(long? ms, long? offsetMs)
    {
        if (ms is not { } t) return null;
        if (Instant(t) is not { } utc) return null;
        if (offsetMs is not { } o || o % 60_000 != 0 || Math.Abs(o) > 14 * 3_600_000) return utc;
        var offset = TimeSpan.FromMilliseconds(o);
        // A local time past the limits a date can hold is given in UTC.
        return utc.UtcDateTime.Ticks + offset.Ticks is >= 0 and <= 3_155_378_975_999_999_999 ? utc.ToOffset(offset) : utc;
    }

    /// <summary>A Unix time in milliseconds, or null when it is missing or outside the range a date can hold.</summary>
    private static DateTimeOffset? Instant(long? ms) =>
        ms is { } t && t >= DateTimeOffset.MinValue.ToUnixTimeMilliseconds() && t <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(t)
            : null;

    /// <summary>A location stored as degrees x 10^7: <c>[latitude, longitude]</c>. Out-of-range values read as null.</summary>
    internal static GooglePhotosLocation? ReadLocation(JsonElement? e)
    {
        if (e.Double(0) is not { } lat || e.Double(1) is not { } lng) return null;
        lat /= 1e7;
        lng /= 1e7;
        return Math.Abs(lat) <= 90 && Math.Abs(lng) <= 180 ? new GooglePhotosLocation(lat, lng) : null;
    }

    /// <summary>The camera block: <c>[0]</c> make, <c>[1]</c> model, <c>[3]</c> f-number, <c>[4]</c> focal length, <c>[5]</c> ISO, <c>[6]</c> exposure.</summary>
    internal static GooglePhotosCamera? ReadCamera(JsonElement? e)
    {
        if (e is not { ValueKind: JsonValueKind.Array } c) return null;
        var camera = new GooglePhotosCamera(c.Raw(0), c.Raw(1), c.Double(3), c.Double(4), c.Int(5), c.Double(6));
        return camera == new GooglePhotosCamera(null, null, null, null, null, null) ? null : camera;
    }

    private static JsonElement RequireArray(JsonElement e, string what) =>
        e.ValueKind == JsonValueKind.Array ? e : throw new SiteLayoutChangedException(Site, what);
}
