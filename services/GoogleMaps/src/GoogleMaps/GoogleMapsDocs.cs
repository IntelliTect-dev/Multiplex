namespace Multiplex.Sites.GoogleMaps;

/// <summary>
/// Every description the Google Maps MCP tools and the client methods behind them show, for both connectors: Google
/// Maps (signed in, tools <c>googlemaps_*</c>) and Google Maps - No Sign-In (signed out, tools <c>googlemaps-noauth_*</c>). A host
/// defines no description text of its own (#305, #314). A tool both connectors offer is described the same way in
/// both, apart from saying whether it is signed in and naming its own connector's tools.
/// </summary>
public static class GoogleMapsDocs
{
    /// <summary>Said by every tool only the signed-in connector has, as its Beta stage requires.</summary>
    private const string Unproven =
        " Beta: unproven until the owner signs in once and the live test passes; Google may change these calls without notice.";

    /// <summary>Said by every tool that changes the person's saved lists.</summary>
    private const string SentOnce =
        " Sent once and never retried: when the answer says the change may or may not have been made, check " +
        "googlemaps_get_list or googlemaps_list_lists before asking again.";

    private const string SearchBody =
        " and returns up to limit places, each with its placeId, address, categories, star rating and review count, phone, " +
        "website, neighborhood, coordinates, whether it is open now, opening hours and a Google Maps link. Put the area in " +
        "the query (\"tacos in Boise ID\") or pass latitude and longitude to search around a point; with neither, it " +
        "searches across the US. An empty list means Google Maps found nothing. Read-only.";

    private const string PlaceBody =
        ": name, address, categories, star rating and review count, phone, website, neighborhood, coordinates, open now, " +
        "opening hours by day and time zone. Read-only. An unknown placeId is an error.";

    private const string DirectionsBody =
        " through 2 to 25 stops in order: each route's distance and duration (in metres and seconds, and as Google writes " +
        "them), duration in traffic and its range when driving, departure and arrival times for transit, and each leg " +
        "between stops. Google gives alternative routes only for two stops. shareUrl is a google.com/maps/dir link that " +
        "opens the same route. No route found is an error that says so. Read-only.";

    // ---- Google Maps - No Sign-In (signed out) ----

    public const string Search =
        "Searches Google Maps for places (signed out)" + SearchBody +
        " Pass a placeId to googlemaps-noauth_get_place or googlemaps-noauth_get_reviews.";

    public const string GetPlace = "Reads one place's details from Google Maps (signed out)" + PlaceBody;

    public const string GetReviews =
        "Reads a place's Google reviews (signed out): author, stars, when, and text. Signed out, Google gives only the " +
        "first few reviews (about 5) in each order and no further pages; ask with another sort for others. The note says " +
        "whether Google holds more. The Google Maps connector, signed in, pages through all of them. Read-only.";

    public const string GetDirections = "Gets directions from Google Maps (signed out)" + DirectionsBody;

    public const string PlaceId = "The place's placeId (0x...:0x...) from googlemaps-noauth_search.";

    // ---- Parameters both connectors share ----

    public const string Query = "What to look for, as typed into Google Maps' search box, e.g. \"coffee shops in Spokane WA\".";
    public const string Limit = "How many places to return, 1 to 20. Default 10.";
    public const string Latitude = "Latitude to search around, -90 to 90; give it with longitude.";
    public const string Longitude = "Longitude to search around, -180 to 180; give it with latitude.";
    public const string ReviewSort = "relevant (default), newest, highest or lowest.";
    public const string Stops = "Places or addresses in travel order: the start, any stops, then the destination (2 to 25, each at most 500 characters).";
    public const string TravelMode = "driving (default), walking, bicycling or transit.";
    public const string DepartAt = "Leave at this local time where the trip starts, e.g. 2026-12-07T09:00 (no time zone). Give this or arriveBy, not both.";
    public const string ArriveBy = "Arrive by this local time where the trip ends, e.g. 2026-12-07T17:30 (no time zone). Give this or departAt, not both.";
    public const string AvoidHighways = "Avoid highways. Default false.";
    public const string AvoidTolls = "Avoid tolls. Default false.";

    // ---- Google Maps (signed in) ----

    public const string SignedInSearch =
        "Searches Google Maps for places (signed in to your Google account)" + SearchBody +
        " Pass a placeId to googlemaps_get_place, googlemaps_get_reviews or googlemaps_add_place.";

    public const string SignedInGetPlace = "Reads one place's details from Google Maps (signed in to your Google account)" + PlaceBody;

    public const string SignedInGetReviews =
        "Reads a place's Google reviews (signed in to your Google account): author, stars, when, and text, 10 to a page. " +
        "When Google holds more in that order the answer has nextPageToken: pass it as pageToken, with the same placeId " +
        "and sort, for the next page; without one, the note says these are the last. Read-only." + Unproven;

    public const string SignedInGetDirections = "Gets directions from Google Maps (signed in to your Google account)" + DirectionsBody;

    public const string SignedInPlaceId = "The place's placeId (0x...:0x...) from googlemaps_search.";

    public const string ReviewsPageToken = "nextPageToken from the previous page of reviews; leave it out for the first page.";

    public const string ListLists =
        "Lists the signed-in person's saved Google Maps lists (Want to go, Favorites, their own lists, and lists they " +
        "follow): each one's listId, name, description, number of places, whether it is private, shared or public, whether " +
        "it is theirs (owned), its share link and when it was created and last changed. A built-in list Google has given no " +
        "id yet (seen for empty ones) has a null listId and cannot be read or changed here. Pass a listId to " +
        "googlemaps_get_list, googlemaps_add_place and the other list tools. Google Maps gives this list only to its own " +
        "page, so it is read in the server's browser when the person signs in, then kept and read again by itself at most " +
        "once a day; googlemaps_refresh_lists reads it again now. Lists made, renamed or deleted through this connector " +
        "are updated in the kept copy, but place counts are as of the last read. asOf says when the lists were read, and " +
        "note says how old they are and whether a read failed (then the kept copy is given). Google gives one page of " +
        "lists, about 50. Read-only." + Unproven;

    public const string RefreshLists =
        "Reads the signed-in person's saved Google Maps lists again now, in the server's browser (a few seconds), keeps " +
        "them, and answers them as googlemaps_list_lists does. Allowed at most once an hour per account, counted from the " +
        "last read whether it worked or not; sooner, it answers an error saying when the next read is allowed (the kept " +
        "copy is still served by googlemaps_list_lists). Use it only when the lists may have changed outside this " +
        "connector: googlemaps_list_lists already reads them again by itself once a day. Read-only." + Unproven;

    public const string GetList =
        "Reads the places in one of the signed-in person's saved lists, up to 500 a page: each place's placeId, name, " +
        "address, coordinates, their note and when it was added. An empty places list means the list is empty. When the " +
        "list has more, the answer has nextPageToken: pass it as pageToken, with the same listId, for the next page. " +
        "Read-only." + Unproven;

    public const string ListId = "The list's listId from googlemaps_list_lists (or googlemaps_create_list).";

    public const string ListPageToken = "nextPageToken from the previous page of this list; leave it out for the first page.";

    public const string CreateList =
        "Creates a new, empty, private saved list in the signed-in person's Google Maps and returns its listId (for " +
        "googlemaps_add_place). Changes their account." + SentOnce + Unproven;

    public const string ListName = "The new list's name, at most 500 characters.";

    public const string RenameList = "Renames one of the signed-in person's saved Google Maps lists. Changes their account." + SentOnce + Unproven;

    public const string NewListName = "The list's new name, at most 500 characters.";

    public const string AddPlace =
        "Saves a place to one of the signed-in person's Google Maps lists. Changes their account." + SentOnce + Unproven;

    public const string AddPlaceId = "The place's placeId (0x...:0x...) from googlemaps_search or googlemaps_get_list.";

    public const string RemovePlace =
        "Removes a place from one of the signed-in person's Google Maps lists, with any note they wrote on it there. " +
        "Changes their account." + SentOnce + Unproven;

    public const string RemovePlaceId = "The place's placeId (0x...:0x...) from googlemaps_get_list.";

    public const string DeleteList =
        "Deletes one of the signed-in person's saved Google Maps lists and every place saved in it; it cannot be undone. " +
        "Two-step: the first call (no confirm_token) changes nothing and previews the list's name and size with a " +
        "confirm_token; the list is deleted only on a second call with the same listId and that token." + SentOnce + Unproven;

    public const string ConfirmToken =
        "Leave empty on the first call: nothing changes and you get a preview plus a confirm_token. Show the preview to " +
        "the person; only if they agree, call again with the same listId and that confirm_token (valid 5 minutes, once).";

    // ---- Hotels, restaurants and things to do (both connectors) ----

    private const string SearchHotelsBody =
        " for a stay: up to limit hotels that have a price for those dates, each with its placeId, name, hotel class " +
        "(\"4 stars\"), star rating and review count, lowest nightly price (before taxes and fees, as Google Maps shows it), " +
        "how many vendors offer it, address, neighborhood, coordinates, phone, website and a Google Maps link. Hotels with " +
        "no price for the dates (most likely full) are left out, and note says how many. checkIn and checkOut " +
        "(yyyy-MM-dd) are required: Google Maps prices hotels, and so shows which have rooms, only for given dates. Prices are for 2 adults, " +
        "Google's default. Read-only.";

    private const string HotelPricesBody =
        " for a stay: every vendor's offer (Booking.com, Expedia, the hotel's own site and others) cheapest first, each " +
        "with its nightly price before taxes and fees, the nightly price with them, and Google's link to book it; plus the " +
        "hotel's class, star rating and review count. Prices are for 2 adults, Google's default. No price for the dates " +
        "(most likely full) is an error that says so. " +
        "Two requests. When Google prices other dates than the ones asked for, it is an error rather than wrong prices. Read-only.";

    private const string RestaurantsBody =
        ": by default only places rated 4.5 stars or higher, best rated first, then most reviewed; each with the same " +
        "fields as a place search. Put the area and the kind of food in the query (\"thai restaurants in Spokane WA\"). " +
        "Give openAt (the local date and time, or \"now\") to keep only places open then, from their opening hours; " +
        "places closed then, or with no hours on Google Maps, are left out. " +
        "note says how many of the places Google Maps listed passed; lower minRating to see more. Read-only.";

    private const string ThingsToDoBody =
        ": the attractions, parks, museums, sights and activities Google Maps lists for a town, region or neighborhood, " +
        "in its order, each with the same fields as a place search plus summary, Google's own short description. Give " +
        "minRating to keep only places rated that high. Read-only.";

    public const string SearchHotels = "Searches Google Maps for hotels in an area (signed out)" + SearchHotelsBody +
        " Pass a placeId to googlemaps-noauth_get_hotel_prices for each vendor's price.";

    public const string SignedInSearchHotels = "Searches Google Maps for hotels in an area (signed in to your Google account)" + SearchHotelsBody +
        " Pass a placeId to googlemaps_get_hotel_prices for each vendor's price.";

    public const string GetHotelPrices = "Lists one hotel's prices by vendor from Google Maps (signed out)" + HotelPricesBody;

    public const string SignedInGetHotelPrices = "Lists one hotel's prices by vendor from Google Maps (signed in to your Google account)" + HotelPricesBody;

    public const string SearchRestaurants = "Searches Google Maps for highly rated restaurants (signed out)" + RestaurantsBody;

    public const string SignedInSearchRestaurants = "Searches Google Maps for highly rated restaurants (signed in to your Google account)" + RestaurantsBody;

    public const string SearchThingsToDo = "Finds places to see and things to do in an area on Google Maps (signed out)" + ThingsToDoBody;

    public const string SignedInSearchThingsToDo = "Finds places to see and things to do in an area on Google Maps (signed in to your Google account)" + ThingsToDoBody;

    public const string HotelArea = "Where to stay: a town, neighborhood or address, e.g. \"Spokane, WA\" or \"near Pike Place Market, Seattle\".";
    public const string HotelPlaceId = "The hotel's placeId (0x...:0x...) from googlemaps-noauth_search_hotels or googlemaps-noauth_search.";
    public const string SignedInHotelPlaceId = "The hotel's placeId (0x...:0x...) from googlemaps_search_hotels or googlemaps_search.";
    public const string CheckIn = "Check-in date, yyyy-MM-dd, e.g. 2027-02-05. Required, from today on.";
    public const string CheckOut = "Check-out date, yyyy-MM-dd, after checkIn, at most 30 nights later. Required.";
    public const string OpenAt =
        "Keep only places open at this time: the clock time where the restaurant is, with no time zone, e.g. 2027-02-05T19:00, or \"now\". Google Maps lists hours for the coming week; a later date uses the usual hours for that weekday, so holiday hours may differ. Leave it out to keep places whatever their hours.";
    public const string RestaurantQuery = "What to eat and where, as typed into Google Maps, e.g. \"restaurants in Spokane WA\" or \"sushi near Pike Place Market\".";
    public const string RestaurantMinRating = "Lowest star rating to keep, 0 to 5. Default 4.5 (highly rated); 0 keeps every rated place (a place with no rating yet is always left out).";
    public const string ThingsToDoArea = "The town, region or neighborhood, e.g. \"Leavenworth, WA\" or \"Olympic Peninsula\".";
    public const string ThingsToDoMinRating = "Lowest star rating to keep, 0 to 5. Leave it out to keep every place Google Maps lists.";

    public const string ClientSearchHotels =
        "Searches for hotels in an area with prices for a stay, signed out or with the person's Google session, leaving out hotels with no price.";

    public const string ClientGetHotelPrices = "Lists one hotel's offers by vendor for a stay, cheapest first, signed out or with the person's Google session.";

    public const string ClientSearchRestaurants =
        "Searches for restaurants and keeps those rated at least the minimum, and open at the time asked for if any, best rated first, signed out or with the person's Google session.";

    public const string ClientSearchThingsToDo =
        "Searches for things to do in an area, optionally only those rated at least the minimum, signed out or with the person's Google session.";

    // ---- The client methods behind the tools (both connectors: signed out, or with the person's session) ----

    public const string ClientSearch =
        "Searches Google Maps for places, signed out or with the person's Google session, and returns at most the limit asked for.";

    public const string ClientGetPlace = "Reads one place's details, signed out or with the person's Google session.";

    public const string ClientGetReviews =
        "Reads a place's reviews in one order: signed out, Google's first few; with the person's Google session, a page " +
        "of 10 after the page token, with the next page's token when Google holds more.";

    public const string ClientGetDirections = "Gets directions through 2 to 25 stops, signed out or with the person's Google session.";


    public const string ClientGetList = "One page (up to 500 places) of one of the person's saved lists, with their Google session.";

    public const string ClientCreateList = "Creates a private saved list with the person's Google session; sent once, never retried.";

    public const string ClientRenameList = "Renames a saved list with the person's Google session; sent once, never retried.";

    public const string ClientDeleteList = "Deletes a saved list with the person's Google session; sent once, never retried.";

    public const string ClientChangeListItem =
        "Saves a place to a list, or removes it, with the person's Google session; sent once, never retried.";

    // ---- The PowerShell commands (#473): signed out, as Google Maps - No Sign-In ----

    private const string ModuleSignedOut =
        " Signed out: no Google account is used. Requests are paced, and a Google refusal pauses every command in this PowerShell session for a while.";

    public const string FindPlaceCommand =
        "Searches Google Maps for places" + SearchBody + " Pipe a place to Get-GoogleMapsPlace or Get-GoogleMapsReview." + ModuleSignedOut;

    public const string GetPlaceCommand = "Reads one place's details from Google Maps" + PlaceBody + ModuleSignedOut;

    public const string GetReviewCommand =
        "Reads a place's Google reviews: author, stars, when, and text. Signed out, Google gives only the first few reviews " +
        "(about 5) in each order and no further pages; ask with another -Sort for others. Read-only." + ModuleSignedOut;

    public const string GetDirectionsCommand = "Gets directions from Google Maps" + DirectionsBody + ModuleSignedOut;

    public const string FindHotelCommand =
        "Searches Google Maps for hotels in an area" + SearchHotelsBody + " Pipe a hotel to Get-GoogleMapsHotelPrice for each vendor's price." + ModuleSignedOut;

    public const string GetHotelPriceCommand = "Lists one hotel's prices by vendor from Google Maps" + HotelPricesBody + ModuleSignedOut;

    public const string FindRestaurantCommand = "Searches Google Maps for highly rated restaurants" + RestaurantsBody + ModuleSignedOut;

    public const string FindThingToDoCommand = "Finds places to see and things to do in an area on Google Maps" + ThingsToDoBody + ModuleSignedOut;

    public const string PlaceIdCommand = "The place's PlaceId (0x...:0x...), from Find-GoogleMapsPlace or any command that writes places.";
    public const string HotelPlaceIdCommand = "The hotel's PlaceId (0x...:0x...), from Find-GoogleMapsHotel or Find-GoogleMapsPlace.";
    public const string CheckInCommand = "Check-in date, yyyy-MM-dd such as 2027-02-05, or a [datetime] (only its date is used). From today on.";
    public const string CheckOutCommand = "Check-out date, yyyy-MM-dd or a [datetime], after CheckIn, at most 30 nights later.";
    public const string DepartAtCommand = "Leave at this clock time where the trip starts, such as 2026-12-07T09:00, with no time zone; a [datetime] keeps its own clock time. Give this or ArriveBy, not both.";
    public const string ArriveByCommand = "Arrive by this clock time where the trip ends, such as 2026-12-07T17:30, with no time zone; a [datetime] keeps its own clock time. Give this or DepartAt, not both.";
    public const string OpenAtCommand =
        "Keep only places open at this clock time where the restaurant is, such as 2027-02-05T19:00 with no time zone (a [datetime] keeps its own clock time), or \"now\". Google Maps lists hours for the coming week; a later date uses the usual hours for that weekday, so holiday hours may differ.";
}
