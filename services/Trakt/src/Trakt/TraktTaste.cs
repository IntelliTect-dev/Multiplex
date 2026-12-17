using System.Globalization;
using System.Text.Json.Serialization;

namespace Multiplex.Sites.Trakt;

/// <summary>A title picked for the person, its score and why, in words.</summary>
public sealed record TraktPick(
    [property: JsonPropertyName("title")] TraktTitle Title,
    [property: JsonPropertyName("score")] double Score,
    [property: JsonPropertyName("why")] string Why);

/// <summary>
/// What to watch next, from the person's own ratings: plain arithmetic the person can check, not a model. A genre's
/// affinity is how far the person's ratings of titles in it sit above or below their overall average, shrunk toward
/// zero when they have rated few of them. A candidate's score is its community rating plus the mean affinity of its
/// genres. Anything already watched or rated is left out.
/// </summary>
public static class TraktTaste
{
    /// <summary>Ratings it takes before a genre's affinity counts at full weight; fewer pull it toward zero.</summary>
    private const double Shrink = 3;

    /// <summary>Per genre (Trakt slug), how far the person rates it above (+) or below (-) their overall average.</summary>
    public static IReadOnlyDictionary<string, double> GenreAffinity(IEnumerable<TraktTitle> rated)
    {
        var ratings = rated.Where(r => r.MyRating is not null).ToList();
        if (ratings.Count == 0) return new Dictionary<string, double>();
        var mean = ratings.Average(r => r.MyRating!.Value);
        return ratings
            .SelectMany(r => r.Genres.Select(g => (Genre: g, Delta: r.MyRating!.Value - mean)))
            .GroupBy(x => x.Genre, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => Math.Round(g.Sum(x => x.Delta) / (g.Count() + Shrink), 2), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The best <paramref name="limit"/> of <paramref name="candidates"/> in <paramref name="genre"/> (any genre when
    /// null), highest score first, leaving out what is in <paramref name="watched"/> or <paramref name="rated"/>.
    /// </summary>
    public static IReadOnlyList<TraktPick> Rank(IEnumerable<TraktTitle> candidates, IEnumerable<TraktTitle> watched,
        IEnumerable<TraktTitle> rated, string? genre, int limit)
    {
        var ratedList = rated.ToList();
        var seen = new HashSet<string>(watched.Select(w => w.Key).Concat(ratedList.Select(r => r.Key)), StringComparer.Ordinal);
        var affinity = GenreAffinity(ratedList);
        return [.. candidates
            .Where(c => !seen.Contains(c.Key))
            .Where(c => InGenre(c, genre))
            .DistinctBy(c => c.Key)
            .Select(c => Score(c, affinity))
            .OrderByDescending(p => p.Score)
            .ThenByDescending(p => p.Title.Votes ?? 0)
            .Take(Math.Clamp(limit, 1, 100))];
    }

    /// <summary>True when <paramref name="genre"/> is empty or the title is filed under it as a genre or subgenre (slug or name, any case).</summary>
    public static bool InGenre(TraktTitle title, string? genre)
    {
        if (string.IsNullOrWhiteSpace(genre)) return true;
        var wanted = Slug(genre);
        return title.Genres.Concat(title.Subgenres).Any(g => Slug(g) == wanted);
    }

    private static string Slug(string genre) => genre.Trim().ToLowerInvariant().Replace(' ', '-');

    private static TraktPick Score(TraktTitle title, IReadOnlyDictionary<string, double> affinity)
    {
        var community = title.CommunityRating ?? 5.0;
        var known = title.Genres.Where(affinity.ContainsKey).ToList();
        var bonus = known.Count == 0 ? 0 : known.Average(g => affinity[g]);
        var why = $"Trakt community rating {community.ToString("0.0", CultureInfo.InvariantCulture)}";
        if (known.Count > 0)
        {
            var best = known.OrderByDescending(g => affinity[g]).First();
            var worst = known.OrderBy(g => affinity[g]).First();
            why += affinity[best] > 0
                ? $"; you rate {best} {affinity[best].ToString("0.0", CultureInfo.InvariantCulture)} above your average"
                : $"; you rate {worst} {Math.Abs(affinity[worst]).ToString("0.0", CultureInfo.InvariantCulture)} below your average";
        }
        return new TraktPick(title, Math.Round(community + bonus, 2), why);
    }
}
