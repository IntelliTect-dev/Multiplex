namespace Multiplex.Sites.Trakt;

/// <summary>Every description an AI or a person reads for the Trakt service: its MCP tools and their parameters.</summary>
public static class TraktDocs
{
    public const string GetAccount =
        "Shows the signed-in Trakt account: username, name, whether it is VIP, and its watchlist and list limits.";

    public const string GetGenres =
        "Lists the genres Trakt files movies or shows under, with the slug every genre filter here takes (for example action, romance, science-fiction).";

    public const string GetWatched =
        "Lists what the signed-in person has watched on Trakt: each movie or show with play count, when they last watched it, their own rating (1 to 10) when they gave one, Trakt's community rating (0 to 10) and genres. Filter by genre; sort by last_watched (default), plays, my_rating or community_rating.";

    public const string GetRatings =
        "Lists the signed-in person's own Trakt ratings (1 to 10), highest first, each with the title's genres and Trakt's community rating. Use min_rating to find their favorites (for example 8) and genre to narrow it (for example horror). Also returns their average rating per genre, which shows what they like most.";

    public const string GetFavorites =
        "Lists the titles the signed-in person marked as favorites on Trakt, in their own order.";

    public const string GetWatchlist =
        "Lists the signed-in person's Trakt watchlist (what they want to watch), in their own order, with genres, community rating and runtime. Filter by genre.";

    public const string GetLists =
        "Lists the signed-in person's own Trakt lists (not the watchlist): name, id, privacy and item count. Pass a list's id to trakt_get_list_items.";

    public const string GetListItems =
        "Lists the movies and shows on one of the signed-in person's own Trakt lists, with genres and community rating. Filter by genre.";

    public const string NextToWatch =
        "Picks what the signed-in person should watch next from their own watchlist (default) or one of their lists, leaving out anything already watched or rated. Each pick is scored as Trakt's community rating plus how much the person rates the title's genres above or below their own average, and says why. Use genre for the next one in a category, for example comedy.";

    public const string Discover =
        "Browses Trakt's catalogue: trending, popular, anticipated, or the most watched, played, collected or favorited of all time, filtered by genre, years and a minimum community rating. Popular with a genre and min_rating is the best way to find the best titles in a category. By default it leaves out what the signed-in person has already watched.";

    public const string Recommendations =
        "Trakt's own personal recommendations for the signed-in person, based on what they watched and rated. Filter by genre.";

    public const string Search =
        "Searches Trakt for movies and shows by title. Returns each match with year, genres, community rating and its Trakt slug.";

    public const string GetTitle =
        "Shows one movie or show in full: overview, genres, community rating and votes, runtime, certification, release date, and titles Trakt says are related.";

    public const string Type = "movies, shows, or all (both).";
    public const string TypeOne = "movies or shows.";
    public const string Genre = "Optional genre slug or name, for example action, romance or science-fiction (trakt_get_genres lists them).";
    public const string Limit = "How many to return, 1 to 100.";
    public const string WatchedSort = "last_watched (default), plays, my_rating or community_rating.";
    public const string MinRating = "Optional: only ratings at or above this (1 to 10).";
    public const string ListId = "The list's id or slug, as trakt_get_lists shows it.";
    public const string Source = "Where to pick from: watchlist (default), or a list id or slug from trakt_get_lists.";
    public const string DiscoverList = "trending, popular (default), anticipated, watched, played, collected or favorited.";
    public const string Years = "Optional year or range, for example 2024 or 1990-1999.";
    public const string MinCommunityRating = "Optional: only titles Trakt's community rates at or above this, 0 to 100 (for example 75 means 7.5 out of 10).";
    public const string Page = "Which page, from 1.";
    public const string HideWatched = "Leave out titles the signed-in person has already watched (default true).";
    public const string Query = "The words to search for, for example a title.";
    public const string TitleId = "The title's Trakt slug (for example the-matrix-1999), Trakt id, or IMDb id (for example tt0133093).";
    public const string Related = "How many related titles to include, 0 to 30.";

    // The PowerShell commands (#473): the same reads as the tools above, as objects on the pipeline.

    public const string ConnectCommand =
        "Signs in to Trakt with its device sign-in: shows a code, which the person enters at https://trakt.tv/activate and approves, then waits until they have. No password passes through PowerShell. It needs a Trakt API app (https://trakt.tv/oauth/applications/new, redirect URI urn:ietf:wg:oauth:2.0:oob): pass its client ID (and its secret, if Trakt issued one: a newer app that uses PKCE has none), or set Trakt__ClientId (and Trakt__ClientSecret) in the environment. The session lives only in this PowerShell process, and the commands renew it before it expires.";

    public const string DisconnectCommand = "Forgets the Trakt session this PowerShell process holds. Nothing changes on Trakt.";

    public const string ClientId = "The Trakt API app's client ID. Without -ClientId and -ClientSecret, the API app an earlier Connect-Trakt was given, else the Trakt__ClientId environment variable.";

    public const string ClientSecret = "The Trakt API app's client secret, if Trakt issued one (a newer app that uses PKCE has none). Without -ClientId and -ClientSecret, the API app an earlier Connect-Trakt was given, else the Trakt__ClientSecret environment variable.";

    public const string GenreCommand = "Optional genre slug or name, for example action, romance or science-fiction (Get-TraktGenre lists them).";

    public const string ListIdCommand = "The list's id or slug, as Get-TraktList shows it.";

    public const string SourceCommand = "Where to pick from: watchlist (default), or a list id or slug from Get-TraktList.";

    public const string GetWatchedCommand =
        "Lists what the signed-in person has watched on Trakt: each movie or show with play count, when they last watched it, their own rating (1 to 10) when they gave one, Trakt's community rating (0 to 10) and genres. Filter by genre; sort by last_watched (default), plays, my_rating or community_rating.";

    public const string GetRatingCommand =
        "Lists the signed-in person's own Trakt ratings (1 to 10), highest first, each with the title's genres and Trakt's community rating. Use -MinRating to find their favorites (for example 8) and -Genre to narrow it (for example horror). Get-TraktGenreRating shows their average per genre.";

    public const string GetGenreRatingCommand =
        "Shows the signed-in person's average Trakt rating per genre, highest first, with how many titles they rated in it: what they like most.";

    public const string GetListCommand =
        "Lists the signed-in person's own Trakt lists (not the watchlist): name, id, privacy and item count. Pass a list's id to Get-TraktListItem.";

    public const string GetListItemCommand =
        "Lists the movies and shows on one of the signed-in person's own Trakt lists, with genres and community rating. Filter by genre.";

    public const string GetCatalogCommand =
        "Browses Trakt's catalogue: trending, popular, anticipated, or the most watched, played, collected or favorited of all time, filtered by genre, years and a minimum community rating. Popular with a genre and -MinCommunityRating is the best way to find the best titles in a category. It leaves out what the signed-in person has already watched unless -IncludeWatched is set.";

    public const string FindTitleCommand =
        "Searches Trakt for movies and shows by title. Returns each match with year, genres, community rating and its Trakt slug, which Get-TraktTitle takes.";

    public const string GetTitleCommand =
        "Shows one movie or show in full: overview, genres, community rating and votes, runtime, certification, release date, and titles Trakt says are related.";

    public const string IncludeWatched = "Also show titles the signed-in person has already watched.";
}
