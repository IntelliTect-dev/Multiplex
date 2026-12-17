namespace Multiplex.Sites.Trakt.Tests;

/// <summary>What to watch next: community rating plus the person's genre affinity, leaving out what they have seen.</summary>
public sealed class TraktTasteTests
{
    private static TraktTitle T(long id, string title, double rating, int? mine = null, params string[] genres) =>
        new() { Type = "movie", Title = title, TraktId = id, CommunityRating = rating, MyRating = mine, Genres = genres };

    private static readonly TraktTitle[] Rated =
    [
        T(1, "Heat", 8.3, 10, "action", "crime"),
        T(2, "Ronin", 7.2, 9, "action"),
        T(3, "Airplane!", 7.7, 4, "comedy"),
        T(4, "Clue", 7.3, 5, "comedy"),
    ];

    [Fact]
    public void Genre_affinity_is_above_or_below_the_persons_average()
    {
        var affinity = TraktTaste.GenreAffinity(Rated);
        Assert.True(affinity["action"] > 0);
        Assert.True(affinity["comedy"] < 0);
    }

    [Fact]
    public void A_liked_genre_lifts_a_lower_rated_title_above_a_disliked_one()
    {
        var candidates = new[] { T(10, "Some Comedy", 7.9, null, "comedy"), T(11, "Some Action", 7.6, null, "action") };
        var picks = TraktTaste.Rank(candidates, [], Rated, null, 10);
        Assert.Equal(["Some Action", "Some Comedy"], picks.Select(p => p.Title.Title));
        Assert.Contains("above your average", picks[0].Why);
        Assert.Contains("below your average", picks[1].Why);
    }

    [Fact]
    public void Watched_or_rated_titles_are_never_picked_and_the_genre_filter_holds()
    {
        var candidates = new[] { T(1, "Heat", 8.3, null, "action"), T(20, "Watched One", 9, null, "action"), T(21, "Romance", 9, null, "romance"), T(22, "Action New", 6, null, "action") };
        var picks = TraktTaste.Rank(candidates, [T(20, "Watched One", 9)], Rated, "Action", 10);
        Assert.Equal("Action New", Assert.Single(picks).Title.Title);
    }

    [Fact]
    public void A_subgenre_matches_the_filter()
    {
        var title = new TraktTitle { Type = "movie", Title = "Cape", TraktId = 30, Genres = ["action"], Subgenres = ["superhero"] };
        Assert.True(TraktTaste.InGenre(title, "Superhero"));
        Assert.False(TraktTaste.InGenre(title, "romance"));
    }
}
