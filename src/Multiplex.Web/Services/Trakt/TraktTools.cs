using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Multiplex.Server.Mcp;
using Multiplex.Sites.Trakt;
using Docs = Multiplex.Sites.Trakt.TraktDocs;

namespace Multiplex.Web.Services.Trakt;

/// <summary>
/// Trakt at <c>/trakt/mcp</c> (#426): the signed-in person's watched history, ratings, favorites, watchlist and lists,
/// and Trakt's catalogue, so an AI can explore what they like and pick what to watch next, and the
/// changes they ask for: mark watched, rate, and add to or remove from the watchlist (#520).
/// </summary>
[McpServerToolType]
[McpEndpoint(TraktServiceRegistration.Slug)]
public static class TraktTools
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>One renewal at a time per account: Trakt's refresh tokens work once.</summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> s_locks = new(StringComparer.Ordinal);

    [McpServerTool(Name = "trakt_get_account", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.GetAccount)]
    public static Task<string> GetAccount(TraktClient client, IHttpContextAccessor http, IServiceProvider services, CancellationToken ct = default) =>
        RunAsync(http, services, client, async s => await client.GetAccountAsync(s, ct).ConfigureAwait(false), ct);

    [McpServerTool(Name = "trakt_get_genres", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.GetGenres)]
    public static Task<string> GetGenres(TraktClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.TypeOne)] string type = "movies", CancellationToken ct = default) =>
        RunAsync(http, services, client, async _ => await client.GetGenresAsync(TypeOf(type, allowAll: false), ct).ConfigureAwait(false), ct);

    [McpServerTool(Name = "trakt_get_watched", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.GetWatched)]
    public static Task<string> GetWatched(TraktClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.Type)] string type = "movies",
        [Description(Docs.Genre)] string? genre = null,
        [Description(Docs.WatchedSort)] string sort = "last_watched",
        [Description(Docs.Limit)] int limit = 50,
        CancellationToken ct = default) =>
        RunAsync(http, services, client, async s =>
            await TraktQueries.GetWatchedAsync(client, s, TypeOf(type), genre, sort, limit, ct).ConfigureAwait(false), ct);

    [McpServerTool(Name = "trakt_get_ratings", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.GetRatings)]
    public static Task<string> GetRatings(TraktClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.Type)] string type = "movies",
        [Description(Docs.MinRating)] int? min_rating = null,
        [Description(Docs.Genre)] string? genre = null,
        [Description(Docs.Limit)] int limit = 50,
        CancellationToken ct = default) =>
        RunAsync(http, services, client, async s =>
            await TraktQueries.GetRatingsAsync(client, s, TypeOf(type), min_rating, genre, limit, ct).ConfigureAwait(false), ct);

    [McpServerTool(Name = "trakt_get_favorites", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.GetFavorites)]
    public static Task<string> GetFavorites(TraktClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.Type)] string type = "all", CancellationToken ct = default) =>
        RunAsync(http, services, client, async s => await client.GetFavoritesAsync(s, TypeOf(type), ct).ConfigureAwait(false), ct);

    [McpServerTool(Name = "trakt_get_watchlist", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.GetWatchlist)]
    public static Task<string> GetWatchlist(TraktClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.Type)] string type = "all",
        [Description(Docs.Genre)] string? genre = null,
        [Description(Docs.Limit)] int limit = 100,
        CancellationToken ct = default) =>
        RunAsync(http, services, client, async s =>
            await TraktQueries.GetWatchlistAsync(client, s, TypeOf(type), genre, limit, ct).ConfigureAwait(false), ct);

    [McpServerTool(Name = "trakt_get_lists", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.GetLists)]
    public static Task<string> GetLists(TraktClient client, IHttpContextAccessor http, IServiceProvider services, CancellationToken ct = default) =>
        RunAsync(http, services, client, async s => await client.GetListsAsync(s, ct).ConfigureAwait(false), ct);

    [McpServerTool(Name = "trakt_get_list_items", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.GetListItems)]
    public static Task<string> GetListItems(TraktClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.ListId)] string list,
        [Description(Docs.Type)] string type = "all",
        [Description(Docs.Genre)] string? genre = null,
        [Description(Docs.Limit)] int limit = 100,
        CancellationToken ct = default) =>
        RunAsync(http, services, client, async s =>
            await TraktQueries.GetListItemsAsync(client, s, list, TypeOf(type), genre, limit, ct).ConfigureAwait(false), ct);

    [McpServerTool(Name = "trakt_next_to_watch", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.NextToWatch)]
    public static Task<string> NextToWatch(TraktClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.Type)] string type = "movies",
        [Description(Docs.Genre)] string? genre = null,
        [Description(Docs.Source)] string source = "watchlist",
        [Description(Docs.Limit)] int limit = 10,
        CancellationToken ct = default) =>
        RunAsync(http, services, client, async s =>
            await TraktQueries.NextToWatchAsync(client, s, TypeOf(type), genre, source, limit, ct).ConfigureAwait(false), ct);

    [McpServerTool(Name = "trakt_discover", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.Discover)]
    public static Task<string> Discover(TraktClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.TypeOne)] string type = "movies",
        [Description(Docs.DiscoverList)] string list = "popular",
        [Description(Docs.Genre)] string? genre = null,
        [Description(Docs.Years)] string? years = null,
        [Description(Docs.MinCommunityRating)] int? min_community_rating = null,
        [Description(Docs.HideWatched)] bool hide_watched = true,
        [Description(Docs.Page)] int page = 1,
        [Description(Docs.Limit)] int limit = 20,
        CancellationToken ct = default) =>
        RunAsync(http, services, client, async s =>
            await TraktQueries.DiscoverAsync(client, s, TypeOf(type, allowAll: false), list, genre, years, min_community_rating, hide_watched, page, limit, ct).ConfigureAwait(false), ct);

    [McpServerTool(Name = "trakt_get_recommendations", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.Recommendations)]
    public static Task<string> GetRecommendations(TraktClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.TypeOne)] string type = "movies",
        [Description(Docs.Genre)] string? genre = null,
        [Description(Docs.Limit)] int limit = 20,
        CancellationToken ct = default) =>
        RunAsync(http, services, client, async s =>
            await TraktQueries.GetRecommendationsAsync(client, s, TypeOf(type, allowAll: false), genre, limit, ct).ConfigureAwait(false), ct);

    [McpServerTool(Name = "trakt_search", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.Search)]
    public static Task<string> Search(TraktClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.Query)] string query,
        [Description(Docs.Type)] string type = "all",
        [Description(Docs.Limit)] int limit = 10,
        CancellationToken ct = default) =>
        RunAsync(http, services, client, async _ => await TraktQueries.SearchAsync(client, query, TypeOf(type), limit, ct).ConfigureAwait(false), ct);

    [McpServerTool(Name = "trakt_get_title", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.GetTitle)]
    public static Task<string> GetTitle(TraktClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.TitleId)] string id,
        [Description(Docs.TypeOne)] string type = "movies",
        [Description(Docs.Related)] int related = 10,
        CancellationToken ct = default) =>
        RunAsync(http, services, client, async _ =>
        {
            var (title, rel) = await client.GetTitleAsync(TypeOf(type, allowAll: false), id, related, ct).ConfigureAwait(false);
            return new { title, related = rel };
        }, ct);

    [McpServerTool(Name = "trakt_mark_watched", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description(Docs.MarkWatched)]
    public static Task<string> MarkWatched(TraktClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.TitleId)] string id,
        [Description(Docs.TypeToChange)] string type,
        [Description(Docs.WatchedAt)] string watched_at = "now",
        [Description(Docs.Season)] int? season = null,
        [Description(Docs.Episode)] int? episode = null,
        CancellationToken ct = default) =>
        RunAsync(http, services, client, async s =>
            await client.MarkWatchedAsync(s, TypeOf(type, allowAll: false), id, watched_at, season, episode, ct).ConfigureAwait(false), ct);

    [McpServerTool(Name = "trakt_rate_title", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = true)]
    [Description(Docs.RateTitle)]
    public static Task<string> RateTitle(TraktClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.TitleId)] string id,
        [Description(Docs.TypeToChange)] string type,
        [Description(Docs.Rating)] int rating,
        CancellationToken ct = default) =>
        RunAsync(http, services, client, async s => await client.RateAsync(s, TypeOf(type, allowAll: false), id, rating, ct).ConfigureAwait(false), ct);

    [McpServerTool(Name = "trakt_add_to_watchlist", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(Docs.AddToWatchlist)]
    public static Task<string> AddToWatchlist(TraktClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.TitleId)] string id,
        [Description(Docs.TypeToChange)] string type,
        CancellationToken ct = default) =>
        RunAsync(http, services, client, async s => await client.AddToWatchlistAsync(s, TypeOf(type, allowAll: false), id, ct).ConfigureAwait(false), ct);

    [McpServerTool(Name = "trakt_remove_from_watchlist", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = true)]
    [Description(Docs.RemoveFromWatchlist)]
    public static Task<string> RemoveFromWatchlist(TraktClient client, IHttpContextAccessor http, IServiceProvider services,
        [Description(Docs.TitleId)] string id,
        [Description(Docs.TypeToChange)] string type,
        CancellationToken ct = default) =>
        RunAsync(http, services, client, async s => await client.RemoveFromWatchlistAsync(s, TypeOf(type, allowAll: false), id, ct).ConfigureAwait(false), ct);

    /// <summary>
    /// Renews a session that expires within a day, and saves the new tokens before anything else. Neither step takes
    /// the request's cancellation: once Trakt has issued new tokens the old refresh token is dead, so a cancelled save
    /// would lose the sign-in. The HTTP timeout still bounds both. A failed renewal while the access token still works
    /// is not a failure: the call goes on with it, and a later call renews.
    /// </summary>
    private static async Task<TraktSession> RenewAsync(TraktClient client, ISiteSessionStore store,
        (string Owner, string Site, string AccountId) account, TraktSession session, DateTimeOffset now)
    {
        try
        {
            var (fresh, renewed) = await client.EnsureFreshAsync(session, CancellationToken.None).ConfigureAwait(false);
            if (renewed) await store.SetAsync(account.Owner, account.Site, account.AccountId, fresh.ToJson(), CancellationToken.None).ConfigureAwait(false);
            return fresh;
        }
        catch (Exception e) when ((e is TraktException or SiteBusyException) && !session.ExpiresWithin(TimeSpan.Zero, now))
        {
            return session;
        }
    }

    internal static TraktMediaType TypeOf(string? type, bool allowAll = true) => TraktQueries.TypeOf(type, allowAll);

    /// <summary>
    /// Loads the person's Trakt session, renews it first when it is about to expire (saving the new tokens at once,
    /// since the old refresh token stops working), runs the call, and turns Trakt's failures into messages.
    /// </summary>
    private static async Task<string> RunAsync(IHttpContextAccessor http, IServiceProvider services, TraktClient client,
        Func<TraktSession, Task<object>> action, CancellationToken ct)
    {
        var time = services.GetService<TimeProvider>() ?? TimeProvider.System;
        if (SiteClaims.AccountOf(http.HttpContext?.User) is not { } account || account.Site != TraktServiceRegistration.Slug)
            throw new McpException("This request is not signed in to a Trakt account. Reconnect the Trakt connector.");
        var store = services.GetService<ISiteSessionStore>()
                    ?? throw new McpException("Trakt sign-in is not set up on this server.");
        try
        {
            TraktSession session;
            var gate = s_locks.GetOrAdd($"{account.Owner}|{account.AccountId}", _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                session = TraktSession.FromJson(await store.GetAsync(account.Owner, account.Site, account.AccountId, ct).ConfigureAwait(false))
                          ?? throw new McpException("There is no saved Trakt session. Reconnect the Trakt connector.");
                session = await RenewAsync(client, store, account, session, time.GetUtcNow()).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
            return JsonSerializer.Serialize(await action(session).ConfigureAwait(false), Json);
        }
        catch (TraktException e) when (e.Kind == TraktFailureKind.SignedOut)
        {
            if (services.GetService<ISiteSessionRefresher>() is { } refresher)
            {
                try { await refresher.RefreshAsync(account.Owner, account.Site, account.AccountId, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { }
            }
            throw new McpException("The Trakt sign-in has ended. Reconnect the Trakt connector and sign in again.");
        }
        catch (TraktException e) when (e.Kind == TraktFailureKind.OtherApp)
        {
            // A PowerShell module on one of the person's PCs signed in last, with its own API app (#550). Nothing is removed.
            throw new McpException(e.Message + " Reconnect the Trakt connector to sign in here.");
        }
        catch (TraktException e)
        {
            throw new McpException(e.Message);
        }
        catch (SiteBusyException e)
        {
            throw new McpException(e.Message);
        }
    }
}
