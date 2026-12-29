using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Multiplex.Sites.Trakt;

/// <summary>
/// Trakt over its public API v2 at api.trakt.tv (#426): the same API app.trakt.tv itself calls, as the Trakt capture
/// of 2026-12-17 shows. Every request carries this server's own API app (<c>trakt-api-key</c>); a person's data also
/// carries the OAuth access token from their device sign-in. This file only reads; the changes are in TraktChanges.cs.
/// </summary>
/// <remarks>Nothing here logs or returns a token or the client secret.</remarks>
public sealed partial class TraktClient : IDisposable
{
    public static readonly Uri DefaultBaseAddress = new("https://api.trakt.tv/");

    /// <summary>Where a title's page is, for links in results.</summary>
    public const string WebBase = "https://app.trakt.tv/";

    private const int OverviewLength = 280;

    private static readonly string s_userAgent =
        $"Multiplex-Trakt/{typeof(TraktClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0"} (+https://github.com/IntelliTect-dev/Multiplex)";

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Uri _base;
    private readonly TraktClientOptions _options;
    private readonly TimeProvider _time;
    private Func<Func<CancellationToken, Task>, CancellationToken, Task>? _gate;

    public TraktClient(TraktClientOptions options, TimeProvider? time = null)
        : this(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, options, DefaultBaseAddress, time, ownsHttp: true)
    {
    }

    public TraktClient(HttpClient http, TraktClientOptions options, Uri? baseAddress = null, TimeProvider? time = null)
        : this(http, options, baseAddress ?? DefaultBaseAddress, time, ownsHttp: false)
    {
    }

    private TraktClient(HttpClient http, TraktClientOptions options, Uri baseAddress, TimeProvider? time, bool ownsHttp)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _base = baseAddress;
        _time = time ?? TimeProvider.System;
        _ownsHttp = ownsHttp;
    }

    public bool IsConfigured => _options.IsConfigured;

    /// <summary>Runs every request through <paramref name="gate"/> (the host's <c>SiteGate</c>).</summary>
    public TraktClient WithGate(Func<Func<CancellationToken, Task>, CancellationToken, Task> gate)
    {
        _gate = gate;
        return this;
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    // ---------------------------------------------------------------- sign-in (OAuth device flow)

    /// <summary>Starts a device sign-in: the person enters the returned code at Trakt's verification address.</summary>
    public async Task<TraktDeviceCode> RequestDeviceCodeAsync(CancellationToken ct)
    {
        RequireConfigured();
        var (status, json, _) = await SendAsync(HttpMethod.Post, "oauth/device/code", null, new { client_id = _options.ClientId }, null, ct).ConfigureAwait(false);
        if (status != HttpStatusCode.OK) throw Fail(status, "start a sign-in");
        var root = json.RootElement;
        return new TraktDeviceCode(
            Str(root, "device_code") ?? throw Unexpected("Trakt's sign-in answer had no device code."),
            Str(root, "user_code") ?? throw Unexpected("Trakt's sign-in answer had no code to enter."),
            Str(root, "verification_url") ?? "https://trakt.tv/activate",
            _time.GetUtcNow().AddSeconds(Int(root, "expires_in") ?? 600),
            TimeSpan.FromSeconds(Int(root, "interval") ?? 5));
    }

    /// <summary>Looks once at a device sign-in. Approved returns the signed-in session.</summary>
    public async Task<TraktDevicePoll> PollDeviceAsync(string deviceCode, CancellationToken ct)
    {
        RequireConfigured();
        var (status, json, _) = await SendAsync(HttpMethod.Post, "oauth/device/token", null,
            WithClient(("code", deviceCode)), null, ct).ConfigureAwait(false);
        return status switch
        {
            HttpStatusCode.OK => new TraktDevicePoll.Approved(await SessionFromTokensAsync(json.RootElement, ct).ConfigureAwait(false)),
            HttpStatusCode.BadRequest or (HttpStatusCode)429 => new TraktDevicePoll.Pending(),
            HttpStatusCode.NotFound => new TraktDevicePoll.Ended("Trakt does not know that sign-in code. Start again."),
            HttpStatusCode.Conflict => new TraktDevicePoll.Ended("That sign-in code was used already. Start again."),
            HttpStatusCode.Gone => new TraktDevicePoll.Ended("The sign-in code expired before it was approved. Start again."),
            (HttpStatusCode)418 => new TraktDevicePoll.Ended("The sign-in was denied on Trakt."),
            _ => throw Fail(status, "finish the sign-in"),
        };
    }

    /// <summary>
    /// Renews the session with its single-use refresh token. The returned session replaces the stored one: the old
    /// refresh token no longer works. A refused refresh is <see cref="TraktFailureKind.SignedOut"/>. A session of another
    /// API app is <see cref="TraktFailureKind.OtherApp"/> and is not sent: Trakt would refuse it as if it had ended.
    /// </summary>
    public async Task<TraktSession> RefreshAsync(TraktSession session, CancellationToken ct)
    {
        RequireConfigured();
        if (!Owns(session))
            throw new TraktException(TraktFailureKind.OtherApp,
                "The stored Trakt sign-in was made with another Trakt API app, so it cannot be renewed here. It still works where it was made.");
        var (status, json, _) = await SendAsync(HttpMethod.Post, "oauth/token", null, WithClient(
            ("refresh_token", session.RefreshToken),
            ("redirect_uri", _options.RedirectUri),
            ("grant_type", "refresh_token")), null, ct).ConfigureAwait(false);
        if (status == HttpStatusCode.Unauthorized
            || (status == HttpStatusCode.BadRequest && Str(json.RootElement, "error") is null or "invalid_grant"))
            throw new TraktException(TraktFailureKind.SignedOut, "Trakt no longer accepts this sign-in. Sign in to Trakt again.");
        if (status == HttpStatusCode.BadRequest)
            // invalid_client, invalid_request: the server's Trakt app settings, not the person's sign-in.
            throw new TraktException(TraktFailureKind.Unexpected,
                $"Trakt refused to renew the sign-in ({Str(json.RootElement, "error")}): check this server's Trakt client ID, secret (if Trakt issued one) and redirect URI.");
        if (status != HttpStatusCode.OK) throw Fail(status, "renew the sign-in");
        var root = json.RootElement;
        return session with
        {
            AccessToken = Str(root, "access_token") ?? throw Unexpected("Trakt's renewal had no access token."),
            RefreshToken = Str(root, "refresh_token") ?? session.RefreshToken,
            ExpiresAt = ExpiryOf(root),
            ClientId = _options.ClientId,
        };
    }

    /// <summary>Whether the session was issued to this client's API app, as far as the session says (<see cref="TraktClientOptions.OnlyOwnSessions"/>).</summary>
    public bool Owns(TraktSession session) =>
        session.ClientId == _options.ClientId || (session.ClientId is null && !_options.OnlyOwnSessions);

    /// <summary>The session, renewed first when its access token expires within a day.</summary>
    public async Task<(TraktSession Session, bool Renewed)> EnsureFreshAsync(TraktSession session, CancellationToken ct) =>
        session.ExpiresWithin(TimeSpan.FromDays(1), _time.GetUtcNow())
            ? (await RefreshAsync(session, ct).ConfigureAwait(false), true)
            : (session, false);

    private async Task<TraktSession> SessionFromTokensAsync(JsonElement tokens, CancellationToken ct)
    {
        var access = Str(tokens, "access_token") ?? throw Unexpected("Trakt's sign-in answer had no access token.");
        var account = await GetAccountAsync(access, ct).ConfigureAwait(false);
        return new TraktSession(access, Str(tokens, "refresh_token") ?? "", ExpiryOf(tokens), account.AccountId, account.Username, account.Name, _options.ClientId);
    }

    private DateTimeOffset ExpiryOf(JsonElement tokens)
    {
        var created = Long(tokens, "created_at") is { } c ? DateTimeOffset.FromUnixTimeSeconds(c) : _time.GetUtcNow();
        return created.AddSeconds(Long(tokens, "expires_in") ?? 7 * 24 * 3600);
    }

    // ---------------------------------------------------------------- the account

    public Task<TraktAccount> GetAccountAsync(TraktSession session, CancellationToken ct) => GetAccountAsync(session.AccessToken, ct);

    private async Task<TraktAccount> GetAccountAsync(string accessToken, CancellationToken ct)
    {
        var root = (await GetAsync("users/settings", null, accessToken, ct).ConfigureAwait(false)).RootElement;
        var user = Obj(root, "user") ?? throw Unexpected("Trakt's settings had no user.");
        var ids = Obj(user, "ids");
        var username = Str(user, "username") ?? throw Unexpected("Trakt's settings had no username.");
        var limits = Obj(root, "limits");
        return new TraktAccount(
            username,
            Str(user, "name"),
            (ids is { } i ? Str(i, "uuid") ?? Str(i, "slug") : null) ?? username,
            Bool(user, "vip") ?? false,
            limits is { } l && Obj(l, "watchlist") is { } w ? Int(w, "item_count") : null,
            limits is { } l2 && Obj(l2, "list") is { } li ? Int(li, "count") : null);
    }

    // ---------------------------------------------------------------- the person's own lists

    /// <summary>Everything the person has watched, with play counts and when they last watched it.</summary>
    /// <remarks>Shows ask for <c>noseasons</c>: the same fields, without every season and episode watched.</remarks>
    public async Task<IReadOnlyList<TraktTitle>> GetWatchedAsync(TraktSession session, TraktMediaType type, CancellationToken ct)
    {
        var result = new List<TraktTitle>();
        if (type != TraktMediaType.Shows)
            result.AddRange(await PerTypeAsync(TraktMediaType.Movies, t => $"sync/watched/{t}", Q(("extended", "full")), session, ct).ConfigureAwait(false));
        if (type != TraktMediaType.Movies)
            result.AddRange(await PerTypeAsync(TraktMediaType.Shows, t => $"sync/watched/{t}", Q(("extended", "full,noseasons")), session, ct).ConfigureAwait(false));
        return result;
    }

    /// <summary>Every rating the person has given (1 to 10), highest first.</summary>
    public async Task<IReadOnlyList<TraktTitle>> GetRatingsAsync(TraktSession session, TraktMediaType type, CancellationToken ct) =>
        [.. (await PerTypeAsync(type, t => $"sync/ratings/{t}", Q(("extended", "full")), session, ct).ConfigureAwait(false))
            .OrderByDescending(t => t.MyRating).ThenByDescending(t => t.RatedAt, StringComparer.Ordinal)];

    /// <summary>The person's favorites, in their own order.</summary>
    public Task<IReadOnlyList<TraktTitle>> GetFavoritesAsync(TraktSession session, TraktMediaType type, CancellationToken ct) =>
        GetRankedSyncListAsync("favorites", session, type, ct);

    /// <summary>The person's watchlist, in their own order.</summary>
    public Task<IReadOnlyList<TraktTitle>> GetWatchlistAsync(TraktSession session, TraktMediaType type, CancellationToken ct) =>
        GetRankedSyncListAsync("watchlist", session, type, ct);

    private async Task<IReadOnlyList<TraktTitle>> GetRankedSyncListAsync(string list, TraktSession session,
        TraktMediaType type, CancellationToken ct)
    {
        var rows = await PerTypeAsync(type, t => $"sync/{list}/{t}/rank/asc",
            Q(("extended", "full")), session, ct).ConfigureAwait(false);
        // Rank is shared across movies and shows. Restore it after concatenating the filtered responses.
        return type == TraktMediaType.All ? [.. rows.OrderBy(row => row.Rank ?? int.MaxValue)] : rows;
    }

    /// <summary>The person's own lists (not the watchlist).</summary>
    public async Task<IReadOnlyList<TraktList>> GetListsAsync(TraktSession session, CancellationToken ct)
    {
        var lists = await EveryPageAsync("users/me/lists", [], session, ct).ConfigureAwait(false);
        return [.. lists.Select(l => new TraktList(
            Str(l, "name") ?? "",
            (Obj(l, "ids") is { } ids ? Str(ids, "slug") ?? Long(ids, "trakt")?.ToString(CultureInfo.InvariantCulture) : null) ?? "",
            Str(l, "description"),
            Str(l, "privacy"),
            Int(l, "item_count") ?? 0))];
    }

    /// <summary>The movies and shows on one of the person's lists, by its id or slug.</summary>
    public Task<IReadOnlyList<TraktTitle>> GetListItemsAsync(TraktSession session, string list, TraktMediaType type, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(list)) throw new TraktException(TraktFailureKind.InvalidArgument, "Name the list by its id or slug (trakt_get_lists shows them).");
        var id = Segment(list);
        // This endpoint names the type in the singular (movie, show), unlike the sync lists.
        return PerTypeAsync(type, t => $"users/me/lists/{id}/items/{(t == "shows" ? "show" : "movie")}", Q(("extended", "full")), session, ct);
    }

    // ---------------------------------------------------------------- the catalogue

    /// <summary>The genres Trakt files movies or shows under.</summary>
    public async Task<IReadOnlyList<TraktGenre>> GetGenresAsync(TraktMediaType type, CancellationToken ct)
    {
        var root = (await GetAsync($"genres/{Path(Single(type))}", null, null, ct).ConfigureAwait(false)).RootElement;
        return [.. Items(root).Select(g => new TraktGenre(Str(g, "name") ?? "", Str(g, "slug") ?? ""))];
    }

    /// <summary>The lists Trakt's own discovery offers, for <see cref="DiscoverAsync"/>.</summary>
    public static readonly IReadOnlyList<string> DiscoverLists = ["trending", "popular", "anticipated", "watched", "played", "collected", "favorited"];

    /// <summary>
    /// One page of a discovery list (trending, popular, anticipated, most watched, most played, most collected, most
    /// favorited), filtered by Trakt itself on genres, years and community rating. Popular ranks by rating and votes,
    /// so popular with a genre is the closest Trakt has to "best in a genre".
    /// </summary>
    public async Task<IReadOnlyList<TraktTitle>> DiscoverAsync(TraktMediaType type, string list, string? genres, string? years,
        int? minRating, int page, int limit, TraktSession? session, CancellationToken ct)
    {
        list = (list ?? "").Trim().ToLowerInvariant();
        if (!DiscoverLists.Contains(list))
            throw new TraktException(TraktFailureKind.InvalidArgument, $"Unknown list '{list}'. Use one of: {string.Join(", ", DiscoverLists)}.");
        var path = $"{Path(Single(type))}/{list}" + (list is "watched" or "played" or "collected" or "favorited" ? "/all" : "");
        var query = Q(("extended", "full"), ("page", Math.Max(1, page).ToString(CultureInfo.InvariantCulture)),
            ("limit", Math.Clamp(limit, 1, 100).ToString(CultureInfo.InvariantCulture)),
            ("genres", Clean(genres)), ("years", Clean(years)),
            ("ratings", minRating is { } r ? $"{Math.Clamp(r, 0, 100)}-100" : null));
        var root = (await GetAsync(path, query, session?.AccessToken, ct).ConfigureAwait(false)).RootElement;
        return [.. Items(root).Select(e => Parse(e, Single(type)))];
    }

    /// <summary>Trakt's own recommendations for the person, from what they watched and rated.</summary>
    public async Task<IReadOnlyList<TraktTitle>> GetRecommendationsAsync(TraktSession session, TraktMediaType type, int limit, CancellationToken ct)
    {
        var query = Q(("extended", "full"), ("limit", Math.Clamp(limit, 1, 100).ToString(CultureInfo.InvariantCulture)), ("ignore_collected", "true"));
        var root = (await GetAsync($"recommendations/{Path(Single(type))}", query, session.AccessToken, ct).ConfigureAwait(false)).RootElement;
        return [.. Items(root).Select(e => Parse(e, Single(type)))];
    }

    /// <summary>Movies and shows whose title matches <paramref name="text"/>.</summary>
    public async Task<IReadOnlyList<TraktTitle>> SearchAsync(string text, TraktMediaType type, int limit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new TraktException(TraktFailureKind.InvalidArgument, "Give the words to search for.");
        var kinds = type switch { TraktMediaType.Movies => "movie", TraktMediaType.Shows => "show", _ => "movie,show" };
        var query = Q(("query", text.Trim()), ("extended", "full"), ("limit", Math.Clamp(limit, 1, 50).ToString(CultureInfo.InvariantCulture)));
        var root = (await GetAsync($"search/{kinds}", query, null, ct).ConfigureAwait(false)).RootElement;
        return [.. Items(root).Select(e => Parse(e, Str(e, "type") ?? "movie"))];
    }

    /// <summary>One movie or show by its Trakt id, slug or IMDb id, and up to <paramref name="related"/> titles like it.</summary>
    public async Task<(TraktTitle Title, IReadOnlyList<TraktTitle> Related)> GetTitleAsync(TraktMediaType type, string id, int related, CancellationToken ct)
    {
        if (type == TraktMediaType.All) throw new TraktException(TraktFailureKind.InvalidArgument, "Say whether it is a movie or a show.");
        if (string.IsNullOrWhiteSpace(id)) throw new TraktException(TraktFailureKind.InvalidArgument, "Give the title's Trakt slug, Trakt id or IMDb id.");
        var single = Single(type);
        var path = $"{Path(single)}/{Segment(id)}";
        var title = Parse((await GetAsync(path, Q(("extended", "full")), null, ct).ConfigureAwait(false)).RootElement, single, fullOverview: true);
        if (related <= 0) return (title, []);
        var rel = (await GetAsync($"{path}/related", Q(("extended", "full"), ("limit", Math.Clamp(related, 1, 30).ToString(CultureInfo.InvariantCulture))), null, ct).ConfigureAwait(false)).RootElement;
        return (title, [.. Items(rel).Select(e => Parse(e, single))]);
    }

    // ---------------------------------------------------------------- parsing

    /// <summary>Pages read from one list at most: 20 pages of 250 is 5000 titles.</summary>
    private const int MaxPages = 20;

    private const int PageSize = 250;

    /// <summary>Every title of a per-type list, once: a change made while the pages are read can put a title on two of them.</summary>
    private async Task<IReadOnlyList<TraktTitle>> PerTypeAsync(TraktMediaType type, Func<string, string> path,
        IReadOnlyList<(string, string?)> query, TraktSession session, CancellationToken ct)
    {
        var result = new List<TraktTitle>();
        foreach (var single in Singles(type))
        {
            var entries = await EveryPageAsync(path(Path(single)), query, session, ct).ConfigureAwait(false);
            result.AddRange(entries.Select(e => Parse(e, single)));
        }
        return [.. result.DistinctBy(t => t.Key)];
    }

    /// <summary>
    /// Every entry of one of the person's lists, read page by page until Trakt's <c>X-Pagination-Page-Count</c> says the
    /// last one: Trakt applies a small default page when none is asked for, which would cut a list short without an error.
    /// </summary>
    private async Task<IReadOnlyList<JsonElement>> EveryPageAsync(string path, IReadOnlyList<(string, string?)> query, TraktSession session, CancellationToken ct)
    {
        var entries = new List<JsonElement>();
        for (var page = 1; ; page++)
        {
            var (status, json, pageCount) = await SendAsync(HttpMethod.Get, path,
                [.. query, ("page", page.ToString(CultureInfo.InvariantCulture)), ("limit", PageSize.ToString(CultureInfo.InvariantCulture))],
                null, session.AccessToken, ct).ConfigureAwait(false);
            if (status != HttpStatusCode.OK) throw Fail(status, "read " + path.Split('/')[0]);
            entries.AddRange(Items(json.RootElement));
            if (pageCount is not { } count || page >= count || page >= MaxPages) return entries;
        }
    }

    /// <summary>One path segment from the caller: escaped, and never <c>.</c> or <c>..</c>, which a URI would collapse.</summary>
    private static string Segment(string value)
    {
        var trimmed = value.Trim();
        if (trimmed is "." or "..") throw new TraktException(TraktFailureKind.InvalidArgument, $"'{trimmed}' is not an id or slug.");
        return Uri.EscapeDataString(trimmed);
    }

    /// <summary>A title from a list entry (which wraps it under "movie" or "show") or from the bare title.</summary>
    internal static TraktTitle Parse(JsonElement entry, string single, bool fullOverview = false)
    {
        var media = Obj(entry, single) ?? entry;
        var ids = Obj(media, "ids");
        var slug = ids is { } s ? Str(s, "slug") : null;
        var overview = Str(media, "overview");
        if (!fullOverview && overview is { Length: > OverviewLength }) overview = overview[..OverviewLength].TrimEnd() + "...";
        return new TraktTitle
        {
            Type = single,
            Title = Str(media, "title") ?? "",
            Year = Int(media, "year"),
            Slug = slug,
            TraktId = ids is { } t ? Long(t, "trakt") : null,
            Imdb = ids is { } im ? Str(im, "imdb") : null,
            Tmdb = ids is { } tm ? Long(tm, "tmdb") : null,
            Genres = Strings(media, "genres"),
            Subgenres = Strings(media, "subgenres"),
            CommunityRating = Double(media, "rating") is { } r ? Math.Round(r, 1) : null,
            Votes = Long(media, "votes"),
            Runtime = Int(media, "runtime"),
            Certification = Str(media, "certification"),
            Released = Str(media, "released") ?? (Str(media, "first_aired") is { Length: >= 10 } fa ? fa[..10] : null),
            Overview = overview,
            Url = slug is null ? null : $"{WebBase}{(single == "show" ? "shows" : "movies")}/{slug}",
            MyRating = Obj(entry, single) is null ? null : Int(entry, "rating"),
            RatedAt = Str(entry, "rated_at"),
            Plays = Int(entry, "plays"),
            LastWatchedAt = Str(entry, "last_watched_at"),
            ListedAt = Str(entry, "listed_at"),
            Rank = Obj(entry, single) is null ? null : Int(entry, "rank"),
            Notes = Str(entry, "notes"),
            Watchers = Long(entry, "watchers"),
        };
    }

    private static IReadOnlyList<string> Strings(JsonElement e, string name) =>
        Obj(e, name) is { ValueKind: JsonValueKind.Array } a
            ? [.. a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Where(x => x.Length > 0)]
            : [];

    private static IEnumerable<JsonElement> Items(JsonElement root) =>
        root.ValueKind == JsonValueKind.Array ? root.EnumerateArray() : [];

    private static JsonElement? Obj(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.Object or JsonValueKind.Array ? v : null;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Long(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private static int? Int(JsonElement e, string name) => Long(e, name) is { } n && n is >= int.MinValue and <= int.MaxValue ? (int)n : null;

    private static double? Double(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static bool? Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    private static string Single(TraktMediaType type) => type == TraktMediaType.Shows ? "show" : "movie";

    private static IEnumerable<string> Singles(TraktMediaType type) =>
        type switch { TraktMediaType.Movies => ["movie"], TraktMediaType.Shows => ["show"], _ => ["movie", "show"] };

    private static string Path(string single) => single == "show" ? "shows" : "movies";

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant().Replace(" ", "-", StringComparison.Ordinal);

    private static IReadOnlyList<(string, string?)> Q(params (string, string?)[] pairs) => pairs;

    // ---------------------------------------------------------------- HTTP

    private async Task<JsonDocument> GetAsync(string path, IReadOnlyList<(string, string?)>? query, string? accessToken, CancellationToken ct)
    {
        var (status, json, _) = await SendAsync(HttpMethod.Get, path, query, null, accessToken, ct).ConfigureAwait(false);
        if (status != HttpStatusCode.OK) throw Fail(status, "read " + path.Split('/')[0]);
        return json;
    }

    private async Task<(HttpStatusCode Status, JsonDocument Json, int? PageCount)> SendAsync(HttpMethod method, string path,
        IReadOnlyList<(string Name, string? Value)>? query, object? body, string? accessToken, CancellationToken ct)
    {
        RequireConfigured();
        var qs = query is null ? "" : string.Join("&", query.Where(q => q.Value is not null)
            .Select(q => $"{Uri.EscapeDataString(q.Name)}={Uri.EscapeDataString(q.Value!)}"));
        var uri = new Uri(_base, qs.Length == 0 ? path : $"{path}?{qs}");
        HttpStatusCode status = 0;
        string text = "";
        int? pageCount = null;
        async Task Send(CancellationToken token)
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", s_userAgent);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Add("trakt-api-version", "2");
            request.Headers.Add("trakt-api-key", _options.ClientId);
            if (accessToken is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
            status = response.StatusCode;
            if (response.Headers.TryGetValues("X-Pagination-Page-Count", out var counts)
                && int.TryParse(counts.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                pageCount = n;
            text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        }

        try
        {
            if (_gate is null) await Send(ct).ConfigureAwait(false);
            else await _gate(Send, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new TraktException(TraktFailureKind.Blocked, "Trakt could not be reached just now. Try again in a minute.", e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new TraktException(TraktFailureKind.Blocked, "Trakt did not answer in time. Try again in a minute.", e);
        }

        try
        {
            return (status, JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "null" : text), pageCount);
        }
        catch (JsonException)
        {
            // An error page (Cloudflare, maintenance) rather than JSON: the status says what happened.
            return (status == HttpStatusCode.OK ? (HttpStatusCode)502 : status, JsonDocument.Parse("null"), null);
        }
    }

    /// <summary>A token request's body: these fields, the client ID, and the secret only when the app has one.</summary>
    private Dictionary<string, string> WithClient(params (string Name, string Value)[] fields)
    {
        var body = _options.ClientFields();
        foreach (var (name, value) in fields) body[name] = value;
        return body;
    }

    private void RequireConfigured()
    {
        if (!_options.IsConfigured)
            throw new TraktException(TraktFailureKind.NotConfigured,
                "Trakt is not set up on this server yet: its owner must register a Trakt API app and add its client ID.");
    }

    private static TraktException Fail(HttpStatusCode status, string what) => status switch
    {
        HttpStatusCode.Unauthorized => new TraktException(TraktFailureKind.SignedOut, "Trakt no longer accepts this sign-in. Sign in to Trakt again."),
        HttpStatusCode.NotFound => new TraktException(TraktFailureKind.NotFound, $"Trakt found nothing to {what}: check the id, slug or list name."),
        HttpStatusCode.Forbidden => new TraktException(TraktFailureKind.Blocked, $"Trakt refused to {what} (403). The API app may be wrong or not yet approved."),
        (HttpStatusCode)420 => new TraktException(TraktFailureKind.Blocked, "The Trakt account is at its limit for this (Trakt VIP raises it)."),
        (HttpStatusCode)429 => new TraktException(TraktFailureKind.Blocked, "Trakt asked to slow down. Try again in a minute."),
        _ when (int)status >= 500 => new TraktException(TraktFailureKind.Blocked, $"Trakt is having trouble ({(int)status}). Try again later."),
        _ => new TraktException(TraktFailureKind.Unexpected, $"Trakt answered {(int)status} when asked to {what}."),
    };

    private static TraktException Unexpected(string message) => new(TraktFailureKind.Unexpected, message);
}
