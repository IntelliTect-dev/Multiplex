namespace Multiplex.Sites.Trakt;

/// <summary>Some titles out of a longer list: how many matched, and the first of them.</summary>
public sealed record TraktTitlePage(int Total, IReadOnlyList<TraktTitle> Titles);

/// <summary>The person's average rating for one genre, over the titles they rated in it.</summary>
public sealed record TraktGenreRating(string Genre, int Rated, double Average);

/// <summary>The person's own ratings: those that matched, their overall average, and their average per genre.</summary>
public sealed record TraktRatingsReport(int Total, double? OverallAverage, IReadOnlyList<TraktGenreRating> ByGenre, IReadOnlyList<TraktTitle> Titles);

/// <summary>What to watch next, picked from the watchlist or one list.</summary>
public sealed record TraktNextToWatch(string Source, int Candidates, IReadOnlyList<TraktPick> Picks);

/// <summary>One page of Trakt's catalogue, less what the person has already watched when asked.</summary>
public sealed record TraktDiscovery(string List, int Page, int HiddenAsWatched, IReadOnlyList<TraktTitle> Titles);

/// <summary>
/// The questions every Trakt front end asks (the MCP tools and the PowerShell commands): the client's reads,
/// filtered, sorted, joined and ranked the same way for both.
/// </summary>
public static class TraktQueries
{
    /// <summary>A limit kept between 1 and 100.</summary>
    public static int Clamp(int limit) => Math.Clamp(limit, 1, 100);

    /// <summary>A media type from its name; <paramref name="allowAll"/> also takes all (both).</summary>
    /// <exception cref="TraktException">The name is none of them (<see cref="TraktFailureKind.InvalidArgument"/>).</exception>
    public static TraktMediaType TypeOf(string? type, bool allowAll = true) =>
        (type ?? "").Trim().ToLowerInvariant() switch
        {
            "movie" or "movies" or "" => TraktMediaType.Movies,
            "show" or "shows" or "tv" => TraktMediaType.Shows,
            "all" or "both" when allowAll => TraktMediaType.All,
            _ => throw new TraktException(TraktFailureKind.InvalidArgument,
                allowAll ? "type must be movies, shows or all." : "type must be movies or shows."),
        };

    /// <summary>What the person watched, each with their own rating, filtered by genre and sorted.</summary>
    public static async Task<TraktTitlePage> GetWatchedAsync(TraktClient client, TraktSession session, TraktMediaType type,
        string? genre, string? sort, int limit, CancellationToken ct)
    {
        var watched = await client.GetWatchedAsync(session, type, ct).ConfigureAwait(false);
        // A rating made while the pages are read can put a title on two of them.
        var mine = (await client.GetRatingsAsync(session, type, ct).ConfigureAwait(false)).DistinctBy(r => r.Key).ToDictionary(r => r.Key, r => r.MyRating);
        var rows = watched.Where(w => TraktTaste.InGenre(w, genre))
            .Select(w => w with { MyRating = mine.GetValueOrDefault(w.Key) });
        rows = (sort ?? "").Trim().ToLowerInvariant() switch
        {
            "plays" => rows.OrderByDescending(w => w.Plays),
            "my_rating" => rows.OrderByDescending(w => w.MyRating ?? 0).ThenByDescending(w => w.CommunityRating),
            "community_rating" => rows.OrderByDescending(w => w.CommunityRating ?? 0),
            _ => rows.OrderByDescending(w => w.LastWatchedAt, StringComparer.Ordinal),
        };
        return Page(rows.ToList(), limit);
    }

    /// <summary>The person's own ratings at or above <paramref name="minRating"/> in <paramref name="genre"/>, highest first, with averages.</summary>
    public static async Task<TraktRatingsReport> GetRatingsAsync(TraktClient client, TraktSession session, TraktMediaType type,
        int? minRating, string? genre, int limit, CancellationToken ct)
    {
        var ratings = await client.GetRatingsAsync(session, type, ct).ConfigureAwait(false);
        var rows = ratings.Where(r => (minRating is null || r.MyRating >= minRating) && TraktTaste.InGenre(r, genre)).ToList();
        var average = ratings.Count == 0 ? (double?)null : Math.Round(ratings.Average(r => r.MyRating ?? 0), 2);
        var byGenre = ratings.SelectMany(r => r.Genres.Select(g => (Genre: g, Rating: r.MyRating ?? 0)))
            .GroupBy(x => x.Genre)
            .Select(g => new TraktGenreRating(g.Key, g.Count(), Math.Round(g.Average(x => x.Rating), 2)))
            .OrderByDescending(g => g.Average).ThenByDescending(g => g.Rated)
            .ToList();
        return new TraktRatingsReport(rows.Count, average, byGenre, rows.Take(Clamp(limit)).ToList());
    }

    /// <summary>The person's watchlist in their own order, filtered by genre.</summary>
    public static async Task<TraktTitlePage> GetWatchlistAsync(TraktClient client, TraktSession session, TraktMediaType type,
        string? genre, int limit, CancellationToken ct) =>
        Page((await client.GetWatchlistAsync(session, type, ct).ConfigureAwait(false)).Where(w => TraktTaste.InGenre(w, genre)).ToList(), limit);

    /// <summary>What is on one of the person's own lists, filtered by genre.</summary>
    public static async Task<TraktTitlePage> GetListItemsAsync(TraktClient client, TraktSession session, string list, TraktMediaType type,
        string? genre, int limit, CancellationToken ct) =>
        Page((await client.GetListItemsAsync(session, list, type, ct).ConfigureAwait(false)).Where(w => TraktTaste.InGenre(w, genre)).ToList(), limit);

    /// <summary>Picks from the watchlist (or the list <paramref name="source"/> names) that the person has not watched or rated, best first.</summary>
    public static async Task<TraktNextToWatch> NextToWatchAsync(TraktClient client, TraktSession session, TraktMediaType type,
        string? genre, string? source, int limit, CancellationToken ct)
    {
        var fromWatchlist = string.IsNullOrWhiteSpace(source) || source.Trim().Equals("watchlist", StringComparison.OrdinalIgnoreCase);
        var candidates = fromWatchlist
            ? await client.GetWatchlistAsync(session, type, ct).ConfigureAwait(false)
            : await client.GetListItemsAsync(session, source!, type, ct).ConfigureAwait(false);
        var watched = await client.GetWatchedAsync(session, type, ct).ConfigureAwait(false);
        var rated = await client.GetRatingsAsync(session, type, ct).ConfigureAwait(false);
        var picks = TraktTaste.Rank(candidates, watched, rated, genre, limit);
        return new TraktNextToWatch(fromWatchlist ? "watchlist" : source!, candidates.Count, picks);
    }

    /// <summary>One page of Trakt's catalogue; with <paramref name="hideWatched"/>, less what the person has watched.</summary>
    public static async Task<TraktDiscovery> DiscoverAsync(TraktClient client, TraktSession session, TraktMediaType type, string list,
        string? genre, string? years, int? minCommunityRating, bool hideWatched, int page, int limit, CancellationToken ct)
    {
        var rows = await client.DiscoverAsync(type, list, genre, years, minCommunityRating, page, Clamp(limit), session, ct).ConfigureAwait(false);
        var hidden = 0;
        if (hideWatched)
        {
            var watched = (await client.GetWatchedAsync(session, type, ct).ConfigureAwait(false)).Select(w => w.Key).ToHashSet(StringComparer.Ordinal);
            hidden = rows.Count(r => watched.Contains(r.Key));
            rows = [.. rows.Where(r => !watched.Contains(r.Key))];
        }
        return new TraktDiscovery(list, page, hidden, rows);
    }

    /// <summary>Trakt's own recommendations, filtered by genre.</summary>
    public static async Task<IReadOnlyList<TraktTitle>> GetRecommendationsAsync(TraktClient client, TraktSession session, TraktMediaType type,
        string? genre, int limit, CancellationToken ct)
    {
        // Asked for more when filtering by genre, since the filter runs here.
        var rows = await client.GetRecommendationsAsync(session, type, genre is null ? Clamp(limit) : 100, ct).ConfigureAwait(false);
        return rows.Where(r => TraktTaste.InGenre(r, genre)).Take(Clamp(limit)).ToList();
    }

    /// <summary>Titles matching <paramref name="text"/>; at most 50.</summary>
    public static Task<IReadOnlyList<TraktTitle>> SearchAsync(TraktClient client, string text, TraktMediaType type, int limit, CancellationToken ct) =>
        client.SearchAsync(text, type, Math.Min(Clamp(limit), 50), ct);

    private static TraktTitlePage Page(IReadOnlyList<TraktTitle> rows, int limit) => new(rows.Count, rows.Take(Clamp(limit)).ToList());
}
