using System.Text.Json;
using System.Text.RegularExpressions;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>The signed-in answers: the <c>/maps</c> page's bootstrap, the list of lists, a list's page, and the list writes.</summary>
public static partial class GoogleMapsResponses
{
    /// <summary>The fewest entries a list-of-lists answer has: the person's own lists sit at <c>[29]</c>, others' at <c>[30]</c>.</summary>
    private const int ListsLength = 31;

    /// <summary>
    /// Reads the signed-in <c>/maps</c> page: its <c>kEI</c>, <c>APP_OPTIONS[28]</c> (the write tokens) and
    /// <c>WIZ_global_data.SNlM0e</c> (batchexecute's <c>at</c>). The page must name <paramref name="email"/>: Google answers
    /// a signed-out or other-account page with the same layout, and a list call must never act on another account.
    /// </summary>
    public static GoogleMapsBootstrap ParseBootstrap(string html, string email)
    {
        if (!NamesAccount(html, email))
            throw new GoogleMapsSignedOutException("Google Maps did not show this connection's Google account as signed in.");
        var kei = KeiPattern().Match(html) is { Success: true } k
            ? k.Groups[1].Value
            : throw new SiteLayoutChangedException(Site, "the /maps page's kEI");
        var at = AtPattern().Match(html) is { Success: true } a ? a.Groups[1].Value : null;

        // The literal is JavaScript: its strings may hold \xHH escapes (such as \x3d for '='), which JSON writes as \u00HH.
        var options = AppOptions(html) is { } literal
            ? JsHexEscape().Replace(literal, m => m.Groups[1].Value + "\\u00" + m.Groups[2].Value)
            : throw new SiteLayoutChangedException(Site, "the /maps page's APP_OPTIONS");
        using var document = Parse(options, "the /maps page's APP_OPTIONS");
        var tokens = document.RootElement.Items(28)
            .Select(t => t.ValueKind == JsonValueKind.String ? t.GetString() : null).ToList();
        if (tokens.Count == 0) throw new SiteLayoutChangedException(Site, "the /maps page's APP_OPTIONS[28]");
        return new GoogleMapsBootstrap(kei, tokens, at);
    }

    /// <summary>The person's saved lists: their own (<c>[29][3]</c>), then others' they follow (<c>[30][3]</c>).</summary>
    public static GoogleMapsListsAnswer ParseLists(string body)
    {
        var root = Unguard(body);
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < ListsLength)
            throw new SiteLayoutChangedException(Site, "the saved lists answer's blocks");
        return new GoogleMapsListsAnswer(
        [
            .. root.Items(29, 3).Select(e => ReadList(e, owned: true)).OfType<GoogleMapsSavedList>(),
            .. root.Items(30, 3).Select(e => ReadList(e, owned: false)).OfType<GoogleMapsSavedList>(),
        ]);
    }

    /// <summary>One page of a list: the list (<c>[0]</c>), its places (<c>[0][8]</c>) and the next page's token (<c>[1]</c>).</summary>
    public static GoogleMapsListPage ParseListPage(string body)
    {
        var root = Unguard(body);
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < 2)
            throw new SiteLayoutChangedException(Site, "the list answer's blocks");
        var list = root.At(0) is { } header && ReadList(header, owned: null) is { ListId: not null } read
            ? read
            : throw new SiteNotFoundException("Google Maps has no saved list with that listId for this account.");
        // An empty list has no [0][8]; the last page's [1] is "" (an empty list's is; a full list's last page is unproven).
        var token = root.Str(1) is { Length: > 0 } t ? t : null;
        return new GoogleMapsListPage(list, [.. root.Items(0, 8).Select(ReadItem)], token);
    }

    /// <summary>The list <c>create</c> made: its id at <c>[0][0][0]</c> and type at <c>[0][0][1]</c>.</summary>
    public static GoogleMapsListHandle ParseCreatedList(string body)
    {
        var root = Unguard(body);
        return root.Str(0, 0, 0) is { Length: > 0 } id && root.Int(0, 0, 1) is { } type
            ? GoogleMapsListHandle.Of(id, type, [])
            : throw new SiteLayoutChangedException(Site, "the new list's id");
    }

    /// <summary>A list write's answer: only its guard and JSON are checked (create's id is read by <see cref="ParseCreatedList"/>).</summary>
    public static void ParseWrite(string body) => Unguard(body);

    private static GoogleMapsSavedList? ReadList(JsonElement e, bool? owned)
    {
        // A built-in list Google has given no id yet (seen with empty ones, #370) has its type but a null [0][0].
        if (e.Int(0, 1) is not { } type) return null;
        var flags = e.Items(0, 2).Select(f => f.Int(0)).OfType<int>().ToList();
        return new GoogleMapsSavedList(
            ListId: e.Str(0, 0) is { Length: > 0 } id ? GoogleMapsListHandle.Of(id, type, flags).ToString() : null,
            Name: e.Str(4) ?? "",
            Description: e.Str(5) is { Length: > 0 } d ? d : null,
            PlaceCount: e.Int(12),
            Sharing: e.Int(2, 0) switch { 1 => "private", 2 => "shared", 3 => "public", _ => null },
            Owned: owned,
            ShareUrl: e.Str(20),
            CreatedAt: Time(e.At(10)),
            UpdatedAt: Time(e.At(11)));
    }

    private static GoogleMapsListItem ReadItem(JsonElement item)
    {
        var address = item.Str(1, 4) is { Length: > 0 } a ? a : item.Str(1, 2) is { Length: > 0 } b ? b : null;
        return new GoogleMapsListItem(
            PlaceId: GoogleMapsRequests.PlaceIdOf(Digits(item.At(1, 6, 0)), Digits(item.At(1, 6, 1))),
            Name: item.Str(2),
            Address: address,
            Latitude: item.Double(1, 5, 2),
            Longitude: item.Double(1, 5, 3),
            Note: item.Str(3) is { Length: > 0 } n ? n : null,
            AddedAt: Time(item.At(9)));
    }

    /// <summary>A 64-bit half as Google wrote it, a string or a number: its exact digits, never through a double.</summary>
    private static string? Digits(JsonElement? half) => half switch
    {
        { ValueKind: JsonValueKind.String } s => s.GetString(),
        { ValueKind: JsonValueKind.Number } n => n.GetRawText(),
        _ => null,
    };

    /// <summary><c>[seconds, nanos]</c>.</summary>
    private static DateTimeOffset? Time(JsonElement? pair) =>
        pair.At(0) is { ValueKind: JsonValueKind.Number } s && s.TryGetInt64(out var seconds) && seconds > 0 && seconds <= MaxUnixSeconds
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    /// <summary>The last second <see cref="DateTimeOffset"/> can hold (9999-12-31); a later one is no time at all.</summary>
    private static readonly long MaxUnixSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    /// <summary>
    /// The account is named on the page when its email appears as a whole address (nothing of an address right before
    /// it, nothing of a domain right after: <c>jim.someone@...</c> or <c>...example.test.au</c> is another account),
    /// written plainly or with the <c>@</c> escaped as the page's scripts write it. The page's echo of the request's
    /// <c>authuser</c> in its URLs does not count: Google writes that back whoever is signed in.
    /// </summary>
    /// <remarks>Unproven against the real page: once it has been seen, anchor this to the one field that names the account.</remarks>
    internal static bool NamesAccount(string html, string email)
    {
        var at = email.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0 || at == email.Length - 1) return false;
        // Read the page as its scripts and markup mean it: @, \x40 and &#64; are all '@', \x22 a quote.
        var text = PageEscape().Replace(html, m => m.Groups[1].Success || m.Groups[2].Success
            ? ((char)Convert.ToInt32(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, 16)).ToString()
            : int.TryParse(m.Groups[3].Value, out var code) && code is > 0 and < 0xD800 ? ((char)code).ToString() : m.Value);
        var pattern = @"(?<![A-Za-z0-9._%+-])(?<!authuser(?:=|%3[dD]))" + Regex.Escape(email[..at]) + "@" + Regex.Escape(email[(at + 1)..])
                      + @"(?![A-Za-z0-9_-]|\.[A-Za-z0-9])";
        return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    }

    /// <summary>A script's <c>\uHHHH</c> or <c>\xHH</c> escape, or a markup <c>&amp;#NN;</c> character reference.</summary>
    [GeneratedRegex(@"\\u([0-9A-Fa-f]{4})|\\x([0-9A-Fa-f]{2})|&#(\d{1,5});")]
    private static partial Regex PageEscape();

    /// <summary>The array literal after <c>APP_OPTIONS=</c>, cut at its closing bracket (strings skipped); null when absent.</summary>
    private static string? AppOptions(string html)
    {
        var start = AppOptionsStart().Match(html);
        if (!start.Success) return null;
        var depth = 0;
        var inString = false;
        for (var i = start.Index + start.Length - 1; i < html.Length; i++)
        {
            var c = html[i];
            if (inString)
            {
                if (c == '\\') i++;
                else if (c == '"') inString = false;
                continue;
            }
            switch (c)
            {
                case '"': inString = true; break;
                case '[': depth++; break;
                case ']' when --depth == 0: return html[(start.Index + start.Length - 1)..(i + 1)];
            }
        }
        return null;
    }

    [GeneratedRegex(@"\bkEI\s*=\s*['""]([A-Za-z0-9_-]{8,64})['""]")]
    private static partial Regex KeiPattern();

    [GeneratedRegex(@"""SNlM0e""\s*:\s*""([^""\\]{8,200})""")]
    private static partial Regex AtPattern();

    /// <summary>A JavaScript hex escape (backslash, x, two hex digits) whose backslash is not itself escaped.</summary>
    [GeneratedRegex(@"(?<!\\)((?:\\\\)*)\\x([0-9A-Fa-f]{2})")]
    private static partial Regex JsHexEscape();

    [GeneratedRegex(@"APP_OPTIONS\s*=\s*\[")]
    private static partial Regex AppOptionsStart();
}
