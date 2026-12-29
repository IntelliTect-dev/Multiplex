using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Docs = Multiplex.Sites.Trakt.TraktDocs;

namespace Multiplex.Sites.Trakt;

/// <summary>What a change did to the person's Trakt account, and to which title.</summary>
public sealed record TraktChange
{
    /// <summary>marked_watched, rated, added_to_watchlist or removed_from_watchlist.</summary>
    [JsonPropertyName("action")] public required string Action { get; init; }

    /// <summary>False when the watchlist already was as asked.</summary>
    [JsonPropertyName("changed")] public required bool Changed { get; init; }

    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("title")] public required string Title { get; init; }
    [JsonPropertyName("year")] public int? Year { get; init; }
    [JsonPropertyName("slug")] public string? Slug { get; init; }
    [JsonPropertyName("season")] public int? Season { get; init; }
    [JsonPropertyName("episode")] public int? Episode { get; init; }

    /// <summary>How many episodes a show's change marked watched.</summary>
    [JsonPropertyName("episodes_marked")] public int? EpisodesMarked { get; init; }

    [JsonPropertyName("watched_at")] public DateTimeOffset? WatchedAt { get; init; }
    [JsonPropertyName("my_rating")] public int? MyRating { get; init; }
    [JsonPropertyName("url")] public string? Url { get; init; }
}

/// <summary>
/// The changes to the signed-in person's own account (#520). Each looks the title up first, so an unknown id changes
/// nothing and the answer names what was changed. No change is ever sent twice: Trakt keeps every play it is sent.
/// </summary>
public sealed partial class TraktClient
{
    private static readonly string[] s_timeFormats =
        ["yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];

    /// <summary>Adds one play of a movie, or of a show's season or episode, to the person's history.</summary>
    [Description(Docs.MarkWatched)]
    public async Task<TraktChange> MarkWatchedAsync(TraktSession session, TraktMediaType type, string id, string? watchedAt,
        int? season, int? episode, CancellationToken ct)
    {
        if (type == TraktMediaType.Movies && (season ?? episode) is not null)
            throw Invalid("season and episode are for shows only.");
        if (type == TraktMediaType.Shows && season is null)
            throw Invalid("Say which season of the show was watched, and which episode unless it was the whole season.");
        if (season < 0 || episode < 1) throw Invalid("season must be 0 (specials) or more, and episode 1 or more.");
        var at = WatchedTime(watchedAt);

        var title = await TitleToChangeAsync(type, id, ct).ConfigureAwait(false);
        var time = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var ids = new { trakt = title.TraktId };
        object item = (season, episode) switch
        {
            ({ } s, { } e) => new { ids, seasons = new[] { new { number = s, episodes = new[] { new { number = e, watched_at = time } } } } },
            ({ } s, null) => new { ids, seasons = new[] { new { number = s, watched_at = time } } },
            _ => new { ids, watched_at = time },
        };
        var answer = await ChangeAsync(session, "sync/history", type, item, "mark it watched", ct).ConfigureAwait(false);
        var kind = type == TraktMediaType.Shows ? "episodes" : "movies";
        var marked = Count(answer, "added", kind) + Count(answer, "updated", kind);
        if (marked == 0)
            throw new TraktException(TraktFailureKind.NotFound, type == TraktMediaType.Shows
                ? $"Trakt marked nothing watched: check that {title.Title} has that season and episode."
                : $"Trakt marked nothing watched for {title.Title}.");
        return Changed("marked_watched", title) with
        {
            WatchedAt = at.ToUniversalTime(),
            Season = season,
            Episode = episode,
            EpisodesMarked = type == TraktMediaType.Shows ? marked : null,
        };
    }

    /// <summary>Sets the person's own rating of a movie or a whole show, replacing an earlier one.</summary>
    [Description(Docs.RateTitle)]
    public async Task<TraktChange> RateAsync(TraktSession session, TraktMediaType type, string id, int rating, CancellationToken ct)
    {
        if (rating is < 1 or > 10) throw Invalid("rating must be a whole number from 1 to 10.");
        var title = await TitleToChangeAsync(type, id, ct).ConfigureAwait(false);
        var answer = await ChangeAsync(session, "sync/ratings", type, new { ids = new { trakt = title.TraktId }, rating }, "rate it", ct).ConfigureAwait(false);
        // Only a title Trakt lists as not found went unsaved: rating it the same again may count as nothing added.
        if (Obj(answer, "not_found") is { } missing && Obj(missing, Path(title.Type)) is { ValueKind: JsonValueKind.Array } titles && titles.GetArrayLength() > 0)
            throw Unexpected($"Trakt did not save a rating for {title.Title}.");
        return Changed("rated", title) with { MyRating = rating };
    }

    /// <summary>Puts a movie or show on the person's watchlist.</summary>
    [Description(Docs.AddToWatchlist)]
    public async Task<TraktChange> AddToWatchlistAsync(TraktSession session, TraktMediaType type, string id, CancellationToken ct)
    {
        var title = await TitleToChangeAsync(type, id, ct).ConfigureAwait(false);
        var answer = await ChangeAsync(session, "sync/watchlist", type, new { ids = new { trakt = title.TraktId } }, "add it to the watchlist", ct).ConfigureAwait(false);
        var added = Count(answer, "added", Path(title.Type)) > 0;
        if (!added && Count(answer, "existing", Path(title.Type)) == 0) throw Unexpected($"Trakt did not add {title.Title} to the watchlist.");
        return Changed("added_to_watchlist", title) with { Changed = added };
    }

    /// <summary>Takes a movie or show off the person's watchlist.</summary>
    [Description(Docs.RemoveFromWatchlist)]
    public async Task<TraktChange> RemoveFromWatchlistAsync(TraktSession session, TraktMediaType type, string id, CancellationToken ct)
    {
        var title = await TitleToChangeAsync(type, id, ct).ConfigureAwait(false);
        var answer = await ChangeAsync(session, "sync/watchlist/remove", type, new { ids = new { trakt = title.TraktId } }, "remove it from the watchlist", ct).ConfigureAwait(false);
        return Changed("removed_from_watchlist", title) with { Changed = Count(answer, "deleted", Path(title.Type)) > 0 };
    }

    /// <summary>When it was watched: now, or a time that names its zone and is not in the future.</summary>
    private DateTimeOffset WatchedTime(string? value)
    {
        var now = _time.GetUtcNow();
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Equals("now", StringComparison.OrdinalIgnoreCase)) return now;
        // Without a zone the kind is Unspecified, and guessing one would record the wrong hour or day.
        if (!DateTime.TryParseExact(text, s_timeFormats, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            || parsed.Kind == DateTimeKind.Unspecified)
            throw Invalid("watched_at must be now, or a date and time with its zone, for example 2026-12-23T20:30:00-08:00 or 2026-12-24T04:30:00Z.");
        var at = new DateTimeOffset(parsed.ToUniversalTime());
        // A caller's clock may run a little ahead of this one.
        if (at > now.AddMinutes(5)) throw Invalid("watched_at is in the future.");
        return at > now ? now : at;
    }

    private async Task<TraktTitle> TitleToChangeAsync(TraktMediaType type, string id, CancellationToken ct)
    {
        var (title, _) = await GetTitleAsync(type, id, 0, ct).ConfigureAwait(false);
        return title.TraktId is null ? throw Unexpected("Trakt's answer had no id for that title.") : title;
    }

    private async Task<JsonElement> ChangeAsync(TraktSession session, string path, TraktMediaType type, object item, string what, CancellationToken ct)
    {
        var body = new Dictionary<string, object>(StringComparer.Ordinal) { [Path(Single(type))] = new[] { item } };
        HttpStatusCode status;
        JsonDocument json;
        try
        {
            (status, json, _) = await SendAsync(HttpMethod.Post, path, null, body, session.AccessToken, ct).ConfigureAwait(false);
        }
        catch (TraktException e) when (e.Kind == TraktFailureKind.Blocked)
        {
            throw Unsure(what, e);
        }
        if ((int)status >= 500) throw Unsure(what, null);
        if (status is not (HttpStatusCode.OK or HttpStatusCode.Created)) throw Fail(status, what);
        return json.RootElement;
    }

    /// <summary>The request left but no clear answer came back, so "try again" could record a second play.</summary>
    private static TraktException Unsure(string what, Exception? inner) => new(TraktFailureKind.Blocked,
        $"Trakt gave no clear answer when asked to {what}, so the change may or may not have been made. Read the account before trying again.", inner);

    private static TraktChange Changed(string action, TraktTitle title) => new()
    {
        Action = action, Changed = true, Type = title.Type, Title = title.Title, Year = title.Year, Slug = title.Slug, Url = title.Url,
    };

    private static int Count(JsonElement answer, string group, string kind) => Obj(answer, group) is { } counts ? Int(counts, kind) ?? 0 : 0;

    private static TraktException Invalid(string message) => new(TraktFailureKind.InvalidArgument, message);
}
