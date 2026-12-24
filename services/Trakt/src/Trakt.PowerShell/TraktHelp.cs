using Multiplex.PowerShell;

namespace Multiplex.Sites.Trakt.PowerShell;

/// <summary>The module's MAML help: the commands' own descriptions (from <see cref="TraktDocs"/>) and these examples.</summary>
public static class TraktHelp
{
    public static string FileName => MamlHelp.FileName(typeof(TraktHelp).Assembly);

    public static readonly IReadOnlyDictionary<string, (string Code, string Remarks)[]> Examples = new Dictionary<string, (string, string)[]>
    {
        ["Connect-Trakt"] = [("Connect-Trakt", "Signs in with the API app in Trakt__ClientId and Trakt__ClientSecret: shows a code to enter at https://trakt.tv/activate, then waits."),
            ("Connect-Trakt -ClientId $id -ClientSecret (Read-Host -AsSecureString)", "Signs in with an API app given here.")],
        ["Disconnect-Trakt"] = [("Disconnect-Trakt", "Forgets the session.")],
        ["Get-TraktAccount"] = [("Get-TraktAccount", "The signed-in account and its limits.")],
        ["Get-TraktGenre"] = [("Get-TraktGenre shows", "The genres shows are filed under, with their slugs.")],
        ["Get-TraktWatched"] = [("Get-TraktWatched -Sort my_rating -Limit 10", "The ten watched movies the person rated highest.")],
        ["Get-TraktRating"] = [("Get-TraktRating -MinRating 8 -Genre horror", "Horror movies the person rated 8 or more.")],
        ["Get-TraktGenreRating"] = [("Get-TraktGenreRating -Type all", "The person's average rating per genre, movies and shows together.")],
        ["Get-TraktFavorite"] = [("Get-TraktFavorite", "The person's favorites.")],
        ["Get-TraktWatchlist"] = [("Get-TraktWatchlist -Genre comedy", "Comedies on the watchlist.")],
        ["Get-TraktList"] = [("Get-TraktList", "The person's own lists.")],
        ["Get-TraktListItem"] = [("Get-TraktList | Get-TraktListItem", "What is on every list.")],
        ["Get-TraktNextToWatch"] = [("Get-TraktNextToWatch -Genre comedy -Limit 3", "The three comedies on the watchlist the person is likely to enjoy most, and why.")],
        ["Get-TraktCatalog"] = [("Get-TraktCatalog popular -Genre science-fiction -MinCommunityRating 75", "Popular science fiction rated 7.5 or more that the person has not watched.")],
        ["Get-TraktRecommendation"] = [("Get-TraktRecommendation -Type shows", "Trakt's recommended shows for the person.")],
        ["Find-TraktTitle"] = [("Find-TraktTitle 'the matrix'", "Movies and shows called The Matrix.")],
        ["Get-TraktTitle"] = [("Get-TraktTitle the-matrix-1999 -Related 5", "The Matrix in full, and five titles like it.")],
        ["Add-TraktWatched"] = [("Add-TraktWatched the-matrix-1999 -Type movies", "Records that the person watched The Matrix just now."),
            ("Add-TraktWatched severance -Type shows -Season 1 -Episode 2 -WatchedAt 2026-12-23T20:30:00-08:00", "Records one episode at the time it was watched.")],
        ["Set-TraktRating"] = [("Set-TraktRating the-matrix-1999 8 -Type movies", "Rates The Matrix 8 out of 10, which is four stars out of five.")],
        ["Add-TraktWatchlistItem"] = [("Find-TraktTitle 'the matrix' -Type movies -Limit 1 | Add-TraktWatchlistItem", "Puts the first match on the watchlist.")],
        ["Remove-TraktWatchlistItem"] = [("Remove-TraktWatchlistItem the-matrix-1999 -Type movies", "Takes The Matrix off the watchlist.")],
    };

    public static string Generate() => MamlHelp.Generate(typeof(TraktHelp).Assembly, Examples);
}
