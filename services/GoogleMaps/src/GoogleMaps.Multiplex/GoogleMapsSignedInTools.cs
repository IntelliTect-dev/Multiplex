using System.ComponentModel.DataAnnotations;
using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using Docs = Multiplex.Sites.GoogleMaps.GoogleMapsDocs;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>
/// The Google Maps connector, signed in, <c>/googlemaps/mcp</c>: every tool of the signed-out Google Maps - No Sign-In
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

    [McpServerTool(Name = Prefix + "search", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.SignedInSearch)]
    public static Task<CallToolResult> Search(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(Docs.Query)] string query,
        [Description(Docs.Limit)] int limit = 10,
        [Description(Docs.Latitude)] double? latitude = null,
        [Description(Docs.Longitude)] double? longitude = null,
        CancellationToken ct = default)
    {
        if (latitude is null != longitude is null) throw new McpException("Give latitude and longitude together, or neither.");
        var near = latitude is { } lat && longitude is { } lng ? new GoogleMapsPoint(lat, lng) : null;
        return GoogleMapsTools.Run(() => account.RunAsync(s => maps.SearchAsync(query ?? "", limit, near, ct, s), ct));
    }

    [McpServerTool(Name = Prefix + "get_place", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.SignedInGetPlace)]
    public static Task<CallToolResult> GetPlace(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(Docs.SignedInPlaceId)] string placeId,
        CancellationToken ct = default) =>
        GoogleMapsTools.Run(() => account.RunAsync(s => maps.GetPlaceAsync(placeId, ct, s), ct));

    [McpServerTool(Name = Prefix + "get_reviews", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.SignedInGetReviews)]
    public static Task<CallToolResult> GetReviews(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(Docs.SignedInPlaceId)] string placeId,
        [Description(Docs.ReviewSort)] GoogleMapsReviewSort sort = GoogleMapsReviewSort.Relevant,
        [Description(Docs.ReviewsPageToken)] string? pageToken = null,
        CancellationToken ct = default) =>
        GoogleMapsTools.Run(() => account.RunAsync(s => maps.GetReviewsAsync(placeId, sort, ct, s, pageToken), ct));

    [McpServerTool(Name = Prefix + "get_directions", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.SignedInGetDirections)]
    public static Task<CallToolResult> GetDirections(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(Docs.Stops)] string[] stops,
        [Description(Docs.TravelMode)] GoogleMapsTravelMode travelMode = GoogleMapsTravelMode.Driving,
        [Description(Docs.DepartAt)] string? departAt = null,
        [Description(Docs.ArriveBy)] string? arriveBy = null,
        [Description(Docs.AvoidHighways)] bool avoidHighways = false,
        [Description(Docs.AvoidTolls)] bool avoidTolls = false,
        CancellationToken ct = default)
    {
        var request = new GoogleMapsDirectionsRequest(stops ?? [], travelMode,
            GoogleMapsTools.LocalTime(departAt, nameof(departAt)), GoogleMapsTools.LocalTime(arriveBy, nameof(arriveBy)), avoidHighways, avoidTolls);
        return GoogleMapsTools.Run(() => account.RunAsync(s => maps.GetDirectionsAsync(request, ct, s), ct));
    }

    [McpServerTool(Name = Prefix + "search_hotels", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.SignedInSearchHotels)]
    public static Task<CallToolResult> SearchHotels(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(Docs.HotelArea)] string area,
        [Required, Description(Docs.CheckIn)] string? checkIn = null,
        [Required, Description(Docs.CheckOut)] string? checkOut = null,
        [Description(Docs.Limit)] int limit = 10,
        [Description(Docs.Latitude)] double? latitude = null,
        [Description(Docs.Longitude)] double? longitude = null,
        CancellationToken ct = default)
    {
        var stay = GoogleMapsTools.Stay(checkIn, checkOut);
        var near = GoogleMapsTools.Near(latitude, longitude);
        return GoogleMapsTools.Run(() => account.RunAsync(s => maps.SearchHotelsAsync(area ?? "", stay, limit, near, ct, s), ct));
    }

    [McpServerTool(Name = Prefix + "get_hotel_prices", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.SignedInGetHotelPrices)]
    public static Task<CallToolResult> GetHotelPrices(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(Docs.SignedInHotelPlaceId)] string placeId,
        [Required, Description(Docs.CheckIn)] string? checkIn = null,
        [Required, Description(Docs.CheckOut)] string? checkOut = null,
        CancellationToken ct = default)
    {
        var stay = GoogleMapsTools.Stay(checkIn, checkOut);
        return GoogleMapsTools.Run(() => account.RunAsync(s => maps.GetHotelPricesAsync(placeId, stay, ct, s), ct));
    }

    [McpServerTool(Name = Prefix + "search_restaurants", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.SignedInSearchRestaurants)]
    public static Task<CallToolResult> SearchRestaurants(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(Docs.RestaurantQuery)] string query,
        [Description(Docs.OpenAt)] string? openAt = null,
        [Description(Docs.RestaurantMinRating)] double minRating = GoogleMapsTools.DefaultRestaurantRating,
        [Description(Docs.Limit)] int limit = 10,
        [Description(Docs.Latitude)] double? latitude = null,
        [Description(Docs.Longitude)] double? longitude = null,
        CancellationToken ct = default)
    {
        var at = GoogleMapsTools.OpenAt(openAt);
        var near = GoogleMapsTools.Near(latitude, longitude);
        return GoogleMapsTools.Run(() => account.RunAsync(s => maps.SearchRestaurantsAsync(query ?? "", minRating, at, limit, near, ct, s), ct));
    }

    [McpServerTool(Name = Prefix + "search_things_to_do", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.SignedInSearchThingsToDo)]
    public static Task<CallToolResult> SearchThingsToDo(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(Docs.ThingsToDoArea)] string area,
        [Description(Docs.ThingsToDoMinRating)] double? minRating = null,
        [Description(Docs.Limit)] int limit = 10,
        [Description(Docs.Latitude)] double? latitude = null,
        [Description(Docs.Longitude)] double? longitude = null,
        CancellationToken ct = default)
    {
        var near = GoogleMapsTools.Near(latitude, longitude);
        return GoogleMapsTools.Run(() => account.RunAsync(s => maps.SearchThingsToDoAsync(area ?? "", minRating, limit, near, ct, s), ct));
    }

    [McpServerTool(Name = Prefix + "list_lists", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.ListLists)]
    public static Task<CallToolResult> ListLists(GoogleMapsSignedInContext account, CancellationToken ct = default) =>
        GoogleMapsTools.Run(() => account.ListListsAsync(refresh: false, ct));

    [McpServerTool(Name = Prefix + "refresh_lists", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.RefreshLists)]
    public static Task<CallToolResult> RefreshLists(GoogleMapsSignedInContext account, CancellationToken ct = default) =>
        GoogleMapsTools.Run(() => account.ListListsAsync(refresh: true, ct));

    [McpServerTool(Name = Prefix + "get_list", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.GetList)]
    public static Task<CallToolResult> GetList(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(Docs.ListId)] string listId,
        [Description(Docs.ListPageToken)] string? pageToken = null,
        CancellationToken ct = default)
    {
        var list = GoogleMapsTools.Input(() => GoogleMapsListHandle.Parse(listId));
        return GoogleMapsTools.Run(() => account.RunAsync(s => maps.GetListAsync(s, list, pageToken, ct), ct));
    }

    [McpServerTool(Name = Prefix + "create_list", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description(Docs.CreateList)]
    public static Task<CallToolResult> CreateList(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(Docs.ListName)] string name,
        CancellationToken ct = default) =>
        GoogleMapsTools.Run(async () =>
        {
            var created = await account.RunAsync(s => maps.CreateListAsync(s, name, ct), ct).ConfigureAwait(false);
            await account.UpdateListsAsync(lists => AfterLastOwned(lists,
                new GoogleMapsSavedList(created.ListId, created.Name ?? "", null, 0, "private", true, null, null, null)), ct).ConfigureAwait(false);
            return created;
        });

    [McpServerTool(Name = Prefix + "rename_list", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true),
     Description(Docs.RenameList)]
    public static Task<CallToolResult> RenameList(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(Docs.ListId)] string listId,
        [Description(Docs.NewListName)] string name,
        CancellationToken ct = default)
    {
        var list = GoogleMapsTools.Input(() => GoogleMapsListHandle.Parse(listId));
        return GoogleMapsTools.Run(async () =>
        {
            var renamed = await account.RunAsync(s => maps.RenameListAsync(s, list, name, ct), ct).ConfigureAwait(false);
            await account.UpdateListsAsync(lists =>
                [.. lists.Select(l => SameList(l.ListId, renamed.ListId) ? l with { Name = renamed.Name ?? l.Name } : l)], ct).ConfigureAwait(false);
            return renamed;
        });
    }

    [McpServerTool(Name = Prefix + "add_place", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true),
     Description(Docs.AddPlace)]
    public static Task<CallToolResult> AddPlace(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(Docs.ListId)] string listId,
        [Description(Docs.AddPlaceId)] string placeId,
        CancellationToken ct = default)
    {
        var list = GoogleMapsTools.Input(() => GoogleMapsListHandle.Parse(listId));
        return GoogleMapsTools.Run(() => account.RunAsync(s => maps.ChangeListItemAsync(s, list, placeId, add: true, ct), ct));
    }

    [McpServerTool(Name = Prefix + "remove_place", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true),
     Description(Docs.RemovePlace)]
    public static Task<CallToolResult> RemovePlace(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(Docs.ListId)] string listId,
        [Description(Docs.RemovePlaceId)] string placeId,
        CancellationToken ct = default)
    {
        var list = GoogleMapsTools.Input(() => GoogleMapsListHandle.Parse(listId));
        return GoogleMapsTools.Run(() => account.RunAsync(s => maps.ChangeListItemAsync(s, list, placeId, add: false, ct), ct));
    }

    [McpServerTool(Name = Prefix + "delete_list", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true),
     Description(Docs.DeleteList)]
    public static Task<CallToolResult> DeleteList(
        GoogleMapsClient maps,
        GoogleMapsSignedInContext account,
        [Description(Docs.ListId)] string listId,
        [Description(Docs.ConfirmToken)] string? confirm_token = null,
        CancellationToken ct = default)
    {
        const string tool = Prefix + "delete_list";
        var list = GoogleMapsTools.Input(() => GoogleMapsListHandle.Parse(listId));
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
        return GoogleMapsTools.Run(async () =>
        {
            var deleted = await account.RunAsync(s => maps.DeleteListAsync(s, list, ct), ct).ConfigureAwait(false);
            await account.UpdateListsAsync(lists => [.. lists.Where(l => !SameList(l.ListId, deleted.ListId))], ct).ConfigureAwait(false);
            return deleted;
        });
    }

    /// <summary>
    /// The same list in the kept copy: Google's own id matches, whatever type and flags the two listIds carry (a listId
    /// from another call may spell them differently). A list without an id (a built-in one) is never matched.
    /// </summary>
    internal static bool SameList(string? kept, string? changed) => IdOf(kept) is { } id && id == IdOf(changed);

    private static string? IdOf(string? listId)
    {
        if (listId is null) return null;
        try
        {
            return GoogleMapsListHandle.Parse(listId).Id;
        }
        catch (GoogleMapsInputException)
        {
            return null;
        }
    }

    /// <summary>A new list goes where Google shows it: after the person's own lists, before the ones shared with them.</summary>
    internal static IReadOnlyList<GoogleMapsSavedList> AfterLastOwned(IReadOnlyList<GoogleMapsSavedList> lists, GoogleMapsSavedList created)
    {
        var at = lists.Select((l, i) => (l, i)).LastOrDefault(x => x.l.Owned == true, (null!, -1)).Item2 + 1;
        return [.. lists.Take(at), created, .. lists.Skip(at)];
    }
}
