using Multiplex.PowerShell;

namespace Multiplex.Sites.GoogleMaps.PowerShell;

/// <summary>The module's MAML help: the commands' own descriptions (from GoogleMapsDocs) and these examples.</summary>
public static class GoogleMapsHelp
{
    public static string FileName => MamlHelp.FileName(typeof(GoogleMapsHelp).Assembly);

    public static readonly IReadOnlyDictionary<string, (string Code, string Remarks)[]> Examples = new Dictionary<string, (string, string)[]>
    {
        ["Find-GoogleMapsPlace"] = [("Find-GoogleMapsPlace 'coffee shops in Spokane WA' -Limit 5", "Up to five places, each with its rating, address and PlaceId.")],
        ["Get-GoogleMapsPlace"] = [("Find-GoogleMapsPlace 'Rockwood Bakery Spokane' -Limit 1 | Get-GoogleMapsPlace | Select-Object Name, Phone, Hours", "One place's details, from a search.")],
        ["Get-GoogleMapsReview"] = [("Find-GoogleMapsPlace 'Rockwood Bakery Spokane' -Limit 1 | Get-GoogleMapsReview -Sort Newest", "The newest reviews Google gives signed out.")],
        ["Get-GoogleMapsDirections"] = [("(Get-GoogleMapsDirections 'Spokane, WA', 'Coeur d''Alene, ID' -AvoidTolls).Routes | Select-Object Via, Distance, Duration", "Each route's distance and time.")],
        ["Find-GoogleMapsHotel"] = [("Find-GoogleMapsHotel 'Spokane, WA' -CheckIn 2027-02-05 -CheckOut 2027-02-07", "Hotels with a price for those nights, cheapest vendor's price shown.")],
        ["Get-GoogleMapsHotelPrice"] = [("Find-GoogleMapsHotel 'Spokane, WA' -CheckIn 2027-02-05 -CheckOut 2027-02-07 -Limit 1 | Get-GoogleMapsHotelPrice -CheckIn 2027-02-05 -CheckOut 2027-02-07 | ForEach-Object Offers", "Every vendor's offer for the first hotel found.")],
        ["Find-GoogleMapsRestaurant"] = [("Find-GoogleMapsRestaurant 'thai restaurants in Spokane WA' -OpenAt '2027-02-05 19:00'", "Restaurants rated 4.5 or higher that are open at 7 PM that day.")],
        ["Find-GoogleMapsThingToDo"] = [("Find-GoogleMapsThingToDo 'Leavenworth, WA' -MinRating 4.5", "Sights and activities rated 4.5 or higher.")],
    };

    public static string Generate() => MamlHelp.Generate(typeof(GoogleMapsHelp).Assembly, Examples);
}
