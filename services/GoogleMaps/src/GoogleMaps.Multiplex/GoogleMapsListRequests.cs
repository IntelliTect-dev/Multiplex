using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>
/// The saved-list calls, signed in only, as the Maps page sends them (README.md, "Saved lists"; shapes from the shape-only
/// pass of 2026-12-06). Every one sends the account's email as <c>authuser</c>. What ties a call to a page load (the
/// <c>kEI</c> and the write tokens) comes from a <see cref="GoogleMapsBootstrap"/> read just before it, never baked in.
/// </summary>
public static partial class GoogleMapsRequests
{
    /// <summary>The index in <c>APP_OPTIONS[28]</c> of each list write's token.</summary>
    public static class WriteTokenIndex
    {
        public const int Delete = 25;
        public const int DeleteItem = 26;
        public const int Create = 27;
        public const int CreateItem = 28;
        public const int Update = 29;
    }

    /// <summary>Each section of the list-of-lists answer holds up to this many entries.</summary>
    public const int ListSectionSize = 50;

    /// <summary>A <c>getlist</c> page holds up to this many places.</summary>
    public const int ListPageSize = 500;

    /// <summary>The signed-in <c>/maps</c> page, read for its <c>kEI</c>, write tokens and <c>at</c>.</summary>
    public static Uri MapsPage(string authUser) => new($"{Origin}/maps?{Common(RequireAuthUser(authUser))}");

    /// <summary>
    /// The person's saved lists: <c>/locationhistory/preview/mas</c> with the page's sections of 50, without the
    /// first load's viewport and camera blocks (the page's own later call leaves them out too).
    /// </summary>
    public static Uri Lists(string authUser, string kei) =>
        Url("/locationhistory/preview/mas", authUser,
            $"!2m2!1s{RequireKei(kei)}!7e81!7m1!1i{ListSectionSize}!9m0!12m1!1i{ListSectionSize}!15m1!1i{ListSectionSize}"
            + $"!23m2!1i{ListSectionSize}!3b1!24m2!1i{ListSectionSize}!3b1!38m2!1i{ListSectionSize}!3b1");

    /// <summary>One page of a list's places; <paramref name="pageToken"/> is the previous page's <c>[1]</c>.</summary>
    public static Uri GetList(string authUser, GoogleMapsListHandle list, string kei, string? pageToken)
    {
        // Google's own lists keep the view the page asks for (!3e2); a list the person made asks for !3e3 when new,
        // and !3e2 otherwise: !3e2 is what the page sent for every list that had places.
        var page = pageToken is null ? "" : "!5B" + ToBase64Url(RequireListPageToken(pageToken));
        return Url("/maps/preview/entitylist/getlist", authUser,
            $"{list.Ref}!2e2!3e2!4i{ListPageSize}{page}!6m3!1s{RequireKei(kei)}!7e81!28e2!8i3!16b1");
    }

    /// <summary>A new list named <paramref name="name"/>.</summary>
    public static Uri CreateList(string authUser, string name, GoogleMapsBootstrap page) =>
        Url("/maps/preview/entitylist/create", authUser,
            $"!3s{Escape(RequireListName(name))}!5m3!1s{RequireKei(page.Kei)}!7e81!28e2!9s{page.WriteToken(WriteTokenIndex.Create)}");

    /// <summary>Renames a list.</summary>
    public static Uri RenameList(string authUser, GoogleMapsListHandle list, string name, GoogleMapsBootstrap page) =>
        Url("/maps/preview/entitylist/update", authUser,
            $"{list.Ref}!2s{Escape(RequireListName(name))}!4m3!1s{RequireKei(page.Kei)}!7e81!28e2!6s{page.WriteToken(WriteTokenIndex.Update)}");

    /// <summary>Deletes a list.</summary>
    public static Uri DeleteList(string authUser, GoogleMapsListHandle list, GoogleMapsBootstrap page) =>
        Url("/maps/preview/entitylist/delete", authUser,
            $"{list.Ref}!2m3!1s{RequireKei(page.Kei)}!7e81!28e2!3s{page.WriteToken(WriteTokenIndex.Delete)}");

    /// <summary>
    /// Saves <paramref name="place"/> to a list (<paramref name="add"/>) or removes it. The item block names the place by
    /// its coordinates, name and feature id; the session block carries client event ids, which this service makes up
    /// (<see cref="GoogleMapsEventIds"/>), because the page makes them up too and no answer ever holds them.
    /// </summary>
    public static Uri ListItem(bool add, string authUser, GoogleMapsListHandle list, GoogleMapsPlace place, GoogleMapsEventIds events,
        string writeToken)
    {
        var (hi, lo) = FeatureHalves(place.PlaceId);
        if (place.Latitude is not { } lat || place.Longitude is not { } lng)
            throw new SiteLayoutChangedException("Google Maps", "the place's coordinates");
        var item = $"!2m14!2m6!6m2!3d{Number(lat)}!4d{Number(lng)}!7m2!1y{hi}!2y{lo}!3s{Escape(place.Name)}"
                   + $"!9m5!1m1!1e1!2m2!1y{hi}!2y{lo}";
        var session = $"!3m6!1s{Escape(events.Trail)}!2s{Escape(events.Context)}!4m1!2i{events.Code.ToString(CultureInfo.InvariantCulture)}!7e81!28e2";
        return Url(add ? "/maps/preview/entitylist/createitem" : "/maps/preview/entitylist/deleteitem", authUser,
            $"{list.Ref}{item}{session}!4s{writeToken}");
    }

    /// <summary>
    /// A place's feature id <c>0x&lt;hi&gt;:0x&lt;lo&gt;</c> as the two signed 64-bit decimals the list calls send (a half with
    /// its top bit set is negative).
    /// </summary>
    public static (string Hi, string Lo) FeatureHalves(string placeId)
    {
        var id = RequirePlaceId(placeId);
        var parts = id.Split(':');
        static string Signed(string hex) =>
            unchecked((long)ulong.Parse(hex[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture);
        return (Signed(parts[0]), Signed(parts[1]));
    }

    /// <summary>The feature id for the two decimal halves a list item holds; null when they are not 64-bit numbers.</summary>
    public static string? PlaceIdOf(string? hi, string? lo)
    {
        static string? Hex(string? half) =>
            long.TryParse(half, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var signed)
                ? "0x" + unchecked((ulong)signed).ToString("x", CultureInfo.InvariantCulture)
                : ulong.TryParse(half, NumberStyles.None, CultureInfo.InvariantCulture, out var unsigned)
                    ? "0x" + unsigned.ToString("x", CultureInfo.InvariantCulture)
                    : null;
        return Hex(hi) is { } h && Hex(lo) is { } l ? $"{h}:{l}" : null;
    }

    /// <summary>A list page token from this service, checked before it reaches a <c>pb</c>.</summary>
    public static string RequireListPageToken(string? token)
    {
        var t = token?.Trim() ?? "";
        return ListPageToken().IsMatch(t)
            ? t
            : throw new McpException("pageToken is not a list page token from this service: pass nextPageToken from the previous page, or leave it out for the first page.");
    }

    /// <summary>Google hands the page token out in standard base64 and takes it back in base64url, the same length.</summary>
    public static string ToBase64Url(string token) => token.Replace('+', '-').Replace('/', '_');

    public static string RequireListName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new McpException("name is empty: give the list a name.");
        RequireLength(name, "name");
        return name.Trim();
    }

    private static string RequireAuthUser(string authUser) =>
        authUser.Contains('@', StringComparison.Ordinal) && !authUser.Any(char.IsWhiteSpace)
            ? authUser
            // An index would silently pick whichever account Google lists first.
            : throw new ArgumentException("A signed-in call names its account by email, never by index.", nameof(authUser));

    private static string RequireKei(string kei) =>
        Kei().IsMatch(kei) ? kei : throw new SiteLayoutChangedException("Google Maps", "the /maps page's kEI");

    private static Uri Url(string path, string authUser, string pb) =>
        new($"{Origin}{path}?{Common(RequireAuthUser(authUser))}&pb={Uri.EscapeDataString(pb)}");

    [GeneratedRegex("^[A-Za-z0-9+/=_-]{8,2048}$")]
    private static partial Regex ListPageToken();

    [GeneratedRegex("^[A-Za-z0-9_-]{8,64}$")]
    private static partial Regex Kei();
}

/// <summary>
/// A saved list as the calls about it name it: Google's id, its type (<c>!2e</c>; 1 a list the person made, 3 Want to go)
/// and its flags (the <c>!3m1!1e</c> blocks; Want to go has 1 and 9). <see cref="ToString"/> is the <c>listId</c> the tools
/// hand out, <c>&lt;type&gt;.&lt;flags&gt;.&lt;id&gt;</c>, e.g. <c>3.1-9.&lt;id&gt;</c>, so a later call needs no lookup.
/// </summary>
public sealed partial record GoogleMapsListHandle(string Id, int Type, IReadOnlyList<int> Flags)
{
    /// <summary>The list reference every list call starts with: <c>!1m&lt;n&gt;!1s&lt;id&gt;!2e&lt;type&gt;</c> then each flag.</summary>
    public string Ref =>
        $"!1m{2 + 2 * Flags.Count}!1s{Id}!2e{Type.ToString(CultureInfo.InvariantCulture)}"
        + string.Concat(Flags.Select(f => "!3m1!1e" + f.ToString(CultureInfo.InvariantCulture)));

    public override string ToString() =>
        $"{Type.ToString(CultureInfo.InvariantCulture)}.{string.Join('-', Flags.Select(f => f.ToString(CultureInfo.InvariantCulture)))}.{Id}";

    /// <summary>A list Google described: no flags means the one every list call sends, 1.</summary>
    public static GoogleMapsListHandle Of(string id, int type, IReadOnlyList<int> flags) => new(id, type, flags.Count == 0 ? [1] : flags);

    public static GoogleMapsListHandle Parse(string? listId)
    {
        var m = Pattern().Match(listId?.Trim() ?? "");
        if (!m.Success)
            throw new McpException(
                $"listId '{Short(listId)}' is not a list id from this service: use a listId from googlemaps-signedin_list_lists.");
        return new GoogleMapsListHandle(m.Groups[3].Value, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
            [.. m.Groups[2].Value.Split('-').Select(f => int.Parse(f, CultureInfo.InvariantCulture))]);
    }

    private static string Short(string? s) => s is null ? "" : s.Length > 60 ? s[..60] + "..." : s;

    [GeneratedRegex(@"^(\d{1,2})\.(\d{1,3}(?:-\d{1,3}){0,7})\.([A-Za-z0-9_-]{8,64})$")]
    private static partial Regex Pattern();
}

/// <summary>
/// The client event ids the Maps page puts in the session block of an add or remove (<c>!3m6!1s</c>, <c>!2s</c> and
/// <c>!4m1!2i</c>). The page makes them up for each click, and no answer holds them, so this service makes them up in the
/// recorded shapes: <c>_&lt;19&gt;-&lt;2&gt;:&lt;4&gt;</c>, four <c>key:value</c> pairs ending in such a value, and a five-digit number.
/// Whether Google checks them is unproven.
/// </summary>
public sealed record GoogleMapsEventIds(string Trail, string Context, int Code)
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-";

    public static GoogleMapsEventIds New()
    {
        var trail = $"_{Random(19)}-{Random(2)}:{Random(4)}";
        return new GoogleMapsEventIds(trail, $"1:1,2:{Random(6)},3:{Random(4)},4:{trail}", RandomNumberGenerator.GetInt32(10000, 100000));
    }

    private static string Random(int length)
    {
        var text = new StringBuilder(length);
        for (var i = 0; i < length; i++) text.Append(Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]);
        return text.ToString();
    }
}
