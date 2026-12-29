using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Multiplex.Server.Sites;
using Multiplex.Tests.Identity;
using Multiplex.Web.Services.LinkedIn;
using Multiplex.Web.Services.TripIt;
using TripIt;
using Xunit;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// What happens after a site rejects a stored session (#535), the same for TripIt and LinkedIn: when the server refreshes
/// it, what it stores, and what the caller gets.
/// </summary>
public sealed class TripItRenewalTests : SessionRenewalTests
{
    protected override string Snapshot(string cookie) => $$"""{"cookie":"{{cookie}}","csrf_token":"csrf"}""";

    protected override async Task<string?> RenewAsync(IServiceProvider services, string rejectedCookie, CancellationToken ct) =>
        (await _sessions.RenewAsync(services, Owner, Account, new TripItSession(rejectedCookie, "csrf"), ct))?.Cookie;

    private readonly TripItAccountSessions _sessions = new(TimeProvider.System, Options.Create(new TripItServiceOptions()),
        NullLogger<TripItAccountSessions>.Instance);
}

/// <inheritdoc cref="TripItRenewalTests"/>
public sealed class LinkedInRenewalTests : SessionRenewalTests
{
    protected override string Snapshot(string cookie) => Snapshot(cookie, Account);

    private static string Snapshot(string cookie, string member) => JsonSerializer.Serialize(new
    {
        cookie,
        csrf_token = "ajax:1",
        profile_id = member,
        headers = new Dictionary<string, string> { ["user-agent"] = "Test" },
        captured_at = "2026-11-19T12:00:00Z",
    });

    protected override async Task<string?> RenewAsync(IServiceProvider services, string rejectedCookie, CancellationToken ct) =>
        (await _sessions.RenewAsync(services, Owner, Account, new LinkedInSession { Cookie = rejectedCookie }, ct))?.Cookie;

    private readonly LinkedInAccountSessions _sessions = new(TimeProvider.System, Options.Create(new LinkedInServiceOptions()),
        NullLogger<LinkedInAccountSessions>.Instance);

    [Fact]
    public async Task A_refresh_that_returns_another_members_session_is_neither_used_nor_stored()
    {
        Assert.Null(await RenewAsync(Services(() => Snapshot("other", "ACoAAOther0000000000000000000000000000008")), "old", default));
        Assert.Equal(Snapshot("old"), Store.Json);
    }
}

public abstract class SessionRenewalTests
{
    protected const string Account = "ACoAATest00000000000000000000000000000001";
    protected static readonly string Owner = TestPeople.OwnerOf();

    protected OneSessionStore Store { get; } = new();

    protected SessionRenewalTests() => Store.Json = Snapshot("old");

    protected abstract string Snapshot(string cookie);

    protected abstract Task<string?> RenewAsync(IServiceProvider services, string rejectedCookie, CancellationToken ct);

    protected IServiceProvider Services(Func<string?>? refresh)
    {
        var services = new ServiceCollection().AddSingleton<ISiteSessionStore>(Store);
        if (refresh is not null) services.AddSingleton<ISiteSessionRefresher>(new Refresher(refresh));
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task A_refreshed_session_is_returned_and_stored_for_the_next_request()
    {
        Assert.Equal("new", await RenewAsync(Services(() => Snapshot("new")), "old", default));
        Assert.Equal(Snapshot("new"), Store.Json);
    }

    [Fact]
    public async Task A_refresher_that_already_stored_the_session_does_not_cost_a_second_write()
    {
        Assert.Equal("new", await RenewAsync(Services(() => Store.Json = Snapshot("new")), "old", default));
        Assert.Equal(0, Store.Writes);
    }

    [Fact]
    public async Task A_refresh_that_returns_the_rejected_cookie_gives_nothing_to_retry_with() =>
        Assert.Null(await RenewAsync(Services(() => Snapshot("old")), "old", default));

    [Fact]
    public async Task A_refresh_that_fails_keeps_the_stored_session()
    {
        Assert.Null(await RenewAsync(Services(() => throw new InvalidOperationException("no browser")), "old", default));
        Assert.Equal(Snapshot("old"), Store.Json);
    }

    [Fact]
    public async Task An_unusable_refreshed_session_is_not_stored()
    {
        Assert.Null(await RenewAsync(Services(() => "{}"), "old", default));
        Assert.Equal(Snapshot("old"), Store.Json);
    }

    [Fact]
    public async Task Without_a_refresher_there_is_nothing_to_retry_with() =>
        Assert.Null(await RenewAsync(Services(null), "old", default));

    [Fact]
    public async Task Two_requests_rejected_together_cause_one_refresh()
    {
        var calls = 0;
        // Slow enough that the other requests arrive while the first one refreshes.
        var services = Services(() => { Interlocked.Increment(ref calls); Thread.Sleep(300); return Snapshot("new"); });

        var renewed = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => RenewAsync(services, "old", default))));

        Assert.All(renewed, cookie => Assert.Equal("new", cookie));
        Assert.Equal(1, calls);
    }

    protected sealed class OneSessionStore : ISiteSessionStore
    {
        public string? Json { get; set; }
        public int Writes { get; private set; }

        public Task<string?> GetAsync(string owner, string site, string accountId, CancellationToken ct) =>
            Task.FromResult(owner == Owner && accountId == Account ? Json : null);

        public Task SetAsync(string owner, string site, string accountId, string snapshotJson, CancellationToken ct)
        {
            Assert.Equal((Owner, Account), (owner, accountId));
            Writes++;
            Json = snapshotJson;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string owner, string site, string accountId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Refresher(Func<string?> refresh) : ISiteSessionRefresher
    {
        public Task<string?> RefreshAsync(string owner, string site, string accountId, CancellationToken ct) => Task.FromResult(refresh());
    }
}
