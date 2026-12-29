using Multiplex.Server.Auth.Store;
using Multiplex.Server.SignIn;

namespace Multiplex.Server.Auth;

/// <summary>
/// When the server starts, revokes everything issued for a service's former slug
/// (<see cref="MultiplexServerBuilder.MoveSiteData"/>): its grants with their access and refresh tokens, its unredeemed
/// authorization codes and its pending authorizations. They were issued for an address no longer served, so a client
/// holding one connects again at the new address (#371). Never stops the server from starting.
/// </summary>
public sealed partial class MovedSiteGrantRevoker(IEnumerable<SiteDataMove> moves, IAuthStore store, TimeProvider time, ILogger<MovedSiteGrantRevoker> logger)
    : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var former = moves.Select(m => m.FromSlug).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (former.Count == 0) return;

        try
        {
            var revoked = await store.WriteAsync(s =>
            {
                var grants = s.Grants.Values.Where(g => former.Contains(g.Site)).Select(g => g.Id).ToList();
                foreach (var id in grants) s.RevokeGrant(id, time.GetUtcNow());
                var removed = grants.Count
                              + RemoveWhere(s.AccessTokens, t => former.Contains(t.Site))
                              + RemoveWhere(s.AuthorizationCodes, c => former.Contains(c.Site))
                              + RemoveWhere(s.PendingAuthorizations, p => former.Contains(p.Site));
                return new StoreWrite<int>(grants.Count, Changed: removed > 0);
            }, cancellationToken);
            if (revoked > 0) LogRevoked(logger, revoked, string.Join(", ", former.Order()));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            LogFailed(logger, ex.GetType().Name);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static int RemoveWhere<T>(Dictionary<string, T> items, Func<T, bool> match)
    {
        var keys = items.Where(kv => match(kv.Value)).Select(kv => kv.Key).ToList();
        foreach (var key in keys) items.Remove(key);
        return keys.Count;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Revoked {Grants} grant(s) issued for a former service address ({Slugs}); those clients connect again at the new address.")]
    private static partial void LogRevoked(ILogger logger, int grants, string slugs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not revoke the grants of a former service address yet ({Error}); trying again at the next start.")]
    private static partial void LogFailed(ILogger logger, string error);
}
