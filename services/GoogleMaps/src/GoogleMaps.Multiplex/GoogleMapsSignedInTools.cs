using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>
/// The Google Maps (Signed In) connector, <c>/googlemaps-signedin/mcp</c>: every tool of the signed-out Google Maps
/// connector, signed in to the person's Google account, plus their saved lists. Both connectors share one client,
/// one request builder, one parser and one pace; this class only hands the client the person's session. The tool
/// names start with this connector's slug because the host keeps one tool list for every connector, so the two
/// connectors' tools cannot share a name (README.md, "Two connectors").
/// </summary>
[McpServerToolType]
[McpEndpoint(GoogleMapsServiceRegistration.SignedInSlug)]
public static class GoogleMapsSignedInTools
{
    private const string Prefix = GoogleMapsServiceRegistration.SignedInSlug + "_";

    /// <summary>Said by every saved-list tool, as the Beta stage requires.</summary>
    private const string Unproven =
        " Beta: unproven until the owner signs in once and the live test passes; Google may change these calls without notice.";

    private const string ListIdHelp = "The list's listId from " + Prefix + "list_lists (or " + Prefix + "create_list).";

    private const string ConfirmTokenHelp =
        "Leave empty on the first call: nothing changes and you get a preview plus a confirm_token. Show the preview to " +
        "the person; only if they agree, call again with the same listId and that confirm_token (valid 5 minutes, once).";

    [McpServerTool(Name = Prefix + "search", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("Searches Google Maps for places (signed in to your Google account) and returns each with its placeId, address, categories, star " +
                 "rating and review count, phone, website, neighborhood, coordinates, whether it is open now, opening hours " +
                 "and a Google Maps link. Put the area in the query (\"tacos in Boise ID\") or pass latitude and longitude " +
                 "to search around a point. Pass a placeId to " + Prefix + "get_place, " + Prefix + "get_reviews or " + Prefix + "add_place.")]
    public static Task<CallToolResult> Search(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description("What to look for, as typed into Google Maps' search box, e.g. \"coffee shops in Spokane WA\".")] string query,
        [Description("How many places to return, 1 to 20. Default 10.")] int limit = 10,
        [Description("Latitude to search around; give it with longitude.")] double? latitude = null,
        [Description("Longitude to search around; give it with latitude.")] double? longitude = null,
        CancellationToken ct = default)
    {
        if (latitude is null != longitude is null) throw new McpException("Give latitude and longitude together, or neither.");
        var near = latitude is { } lat && longitude is { } lng ? new GoogleMapsPoint(lat, lng) : null;
        return GoogleMapsTools.Run(() => account.RunAsync(s => maps.SearchAsync(query ?? "", limit, near, ct, s), ct));
    }

    [McpServerTool(Name = Prefix + "get_place", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("Reads one place's details from Google Maps (signed in to your Google account): name, address, categories, star rating and review " +
                 "count, phone, website, neighborhood, coordinates, open now, opening hours by day and time zone.")]
    public static Task<CallToolResult> GetPlace(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description("The place's placeId (0x...:0x...) from " + Prefix + "search.")] string placeId,
        CancellationToken ct = default) =>
        GoogleMapsTools.Run(() => account.RunAsync(s => maps.GetPlaceAsync(placeId, ct, s), ct));

    [McpServerTool(Name = Prefix + "get_reviews", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("Reads a place's Google reviews (signed in to your Google account): author, stars, when, and text, 10 to a page. " +
                 "When Google holds more in that order the answer has nextPageToken: pass it as pageToken, with the same placeId " +
                 "and sort, for the next page." + Unproven)]
    public static Task<CallToolResult> GetReviews(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description("The place's placeId (0x...:0x...) from " + Prefix + "search.")] string placeId,
        [Description("relevant (default), newest, highest or lowest.")] GoogleMapsReviewSort sort = GoogleMapsReviewSort.Relevant,
        [Description("nextPageToken from the previous page of reviews; leave it out for the first page.")] string? pageToken = null,
        CancellationToken ct = default) =>
        GoogleMapsTools.Run(() => account.RunAsync(s => maps.GetReviewsAsync(placeId, sort, ct, s, pageToken), ct));

    [McpServerTool(Name = Prefix + "get_directions", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("Gets directions from Google Maps (signed in to your Google account) through 2 to 25 stops in order: each route's distance and " +
                 "duration (in metres and seconds, and as Google writes them), duration in traffic and its range when " +
                 "driving, departure and arrival times for transit, and each leg between stops. Google gives alternative " +
                 "routes only for two stops. shareUrl is a google.com/maps/dir link that opens the same route.")]
    public static Task<CallToolResult> GetDirections(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description("Places or addresses in travel order: the start, any stops, then the destination.")] string[] stops,
        [Description("driving (default), walking, bicycling or transit.")] GoogleMapsTravelMode travelMode = GoogleMapsTravelMode.Driving,
        [Description("Leave at this local time where the trip starts, e.g. 2026-12-07T09:00 (no time zone).")] string? departAt = null,
        [Description("Arrive by this local time where the trip ends, e.g. 2026-12-07T17:30 (no time zone).")] string? arriveBy = null,
        [Description("Avoid highways.")] bool avoidHighways = false,
        [Description("Avoid tolls.")] bool avoidTolls = false,
        CancellationToken ct = default)
    {
        var request = new GoogleMapsDirectionsRequest(stops ?? [], travelMode,
            GoogleMapsTools.LocalTime(departAt, nameof(departAt)), GoogleMapsTools.LocalTime(arriveBy, nameof(arriveBy)), avoidHighways, avoidTolls);
        return GoogleMapsTools.Run(() => account.RunAsync(s => maps.GetDirectionsAsync(request, ct, s), ct));
    }

    [McpServerTool(Name = Prefix + "list_lists", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("Lists your saved Google Maps lists (Want to go, Favorites, your own lists, and lists you follow): each one's " +
                 "listId, name, description, number of places, whether it is private, shared or public, whether it is yours, " +
                 "its share link and when it was created and last changed." + Unproven)]
    public static Task<CallToolResult> ListLists(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        CancellationToken ct = default) =>
        GoogleMapsTools.Run(() => account.RunAsync(s => maps.ListListsAsync(s, ct), ct));

    [McpServerTool(Name = Prefix + "get_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("Reads the places in one of your saved lists, up to 500 a page: each place's placeId, name, address, " +
                 "coordinates, your note and when it was added. When the list has more, the answer has nextPageToken: pass it " +
                 "as pageToken, with the same listId, for the next page." + Unproven)]
    public static Task<CallToolResult> GetList(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(ListIdHelp)] string listId,
        [Description("nextPageToken from the previous page; leave it out for the first page.")] string? pageToken = null,
        CancellationToken ct = default)
    {
        var list = GoogleMapsListHandle.Parse(listId);
        return GoogleMapsTools.Run(() => account.RunAsync(s => maps.GetListAsync(s, list, pageToken, ct), ct));
    }

    [McpServerTool(Name = Prefix + "create_list", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("Creates a new private saved list in your Google Maps and returns its listId. Sent once, never retried: " +
                 "if the answer says the outcome is unknown, check " + Prefix + "list_lists before asking again." + Unproven)]
    public static Task<CallToolResult> CreateList(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description("The new list's name.")] string name,
        CancellationToken ct = default) =>
        GoogleMapsTools.Run(() => account.RunAsync(s => maps.CreateListAsync(s, name, ct), ct));

    [McpServerTool(Name = Prefix + "rename_list", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true),
     Description("Renames one of your saved Google Maps lists. Sent once, never retried." + Unproven)]
    public static Task<CallToolResult> RenameList(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(ListIdHelp)] string listId,
        [Description("The list's new name.")] string name,
        CancellationToken ct = default)
    {
        var list = GoogleMapsListHandle.Parse(listId);
        return GoogleMapsTools.Run(() => account.RunAsync(s => maps.RenameListAsync(s, list, name, ct), ct));
    }

    [McpServerTool(Name = Prefix + "add_place", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description("Saves a place to one of your Google Maps lists. Sent once, never retried: if the answer says the outcome " +
                 "is unknown, check " + Prefix + "get_list before asking again." + Unproven)]
    public static Task<CallToolResult> AddPlace(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(ListIdHelp)] string listId,
        [Description("The place's placeId (0x...:0x...) from " + Prefix + "search or " + Prefix + "get_list.")] string placeId,
        CancellationToken ct = default)
    {
        var list = GoogleMapsListHandle.Parse(listId);
        return GoogleMapsTools.Run(() => account.RunAsync(s => maps.ChangeListItemAsync(s, list, placeId, add: true, ct), ct));
    }

    [McpServerTool(Name = Prefix + "remove_place", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true),
     Description("Removes a place from one of your Google Maps lists, with any note you wrote on it there. Sent once, never " +
                 "retried." + Unproven)]
    public static Task<CallToolResult> RemovePlace(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(ListIdHelp)] string listId,
        [Description("The place's placeId (0x...:0x...) from " + Prefix + "get_list.")] string placeId,
        CancellationToken ct = default)
    {
        var list = GoogleMapsListHandle.Parse(listId);
        return GoogleMapsTools.Run(() => account.RunAsync(s => maps.ChangeListItemAsync(s, list, placeId, add: false, ct), ct));
    }

    [McpServerTool(Name = Prefix + "delete_list", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true),
     Description("Deletes one of your saved Google Maps lists and every place saved in it; it cannot be undone. Two-step: " +
                 "the first call (no confirm_token) changes nothing and previews the list's name and size; the list is " +
                 "deleted only on a second call with the token. Sent once, never retried." + Unproven)]
    public static Task<CallToolResult> DeleteList(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(ListIdHelp)] string listId,
        [Description(ConfirmTokenHelp)] string? confirm_token = null,
        CancellationToken ct = default)
    {
        const string tool = Prefix + "delete_list";
        var list = GoogleMapsListHandle.Parse(listId);
        var arguments = new Dictionary<string, string?>(StringComparer.Ordinal) { ["listId"] = list.ToString() };
        if (string.IsNullOrWhiteSpace(confirm_token))
        {
            return GoogleMapsTools.Run(() => account.RunAsync<object>(async s =>
            {
                var page = await maps.GetListAsync(s, list, null, ct).ConfigureAwait(false);
                return new
                {
                    confirmationRequired = true,
                    nothingChanged = true,
                    preview = $"Deletes the list \"{page.List.Name}\" and the {page.List.PlaceCount ?? page.Places.Count} places saved in it. This cannot be undone.",
                    confirm_token = account.IssueConfirmToken(tool, arguments),
                    expiresInSeconds = (int)ConfirmTokens.Lifetime.TotalSeconds,
                    nextStep = $"Show the preview to the person and ask whether to go ahead. Only if they agree, call {tool} again with the same listId plus this confirm_token.",
                };
            }, ct));
        }
        account.RedeemConfirmToken(confirm_token, tool, arguments);
        return GoogleMapsTools.Run(() => account.RunAsync(s => maps.DeleteListAsync(s, list, ct), ct));
    }
}
