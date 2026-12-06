using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Multiplex.Tests.Identity;
using Multiplex.Web.Services.Grammarly;

namespace Multiplex.Tests.Services.Grammarly;

/// <summary>Renewing a refused Grammarly Pro session: which session comes back, and what is kept. Every cookie is invented.</summary>
public sealed class GrammarlyProSessionsTests
{
    private const string Account = "123456";
    private static readonly string s_owner = TestPeople.OwnerOf();
    private static readonly GrammarlyProSession s_refused = new("invented-grauth-1", "invented-csrf-1", Account, null);

    private readonly GrammarlyProTests.MemoryStore _store = new();
    private readonly GrammarlyProTests.ScriptedRefresher _refresher = new();
    private readonly GrammarlyProSessions _sessions = new(TimeProvider.System, NullLogger<GrammarlyProSessions>.Instance);
    private readonly IServiceProvider _services;

    public GrammarlyProSessionsTests() =>
        _services = new ServiceCollection()
            .AddSingleton<ISiteSessionStore>(_store)
            .AddSingleton<ISiteSessionRefresher>(_refresher)
            .BuildServiceProvider();

    [Fact]
    public async Task ASessionAnotherRequestAlreadyRenewed_IsUsed_WithoutRenewingAgain()
    {
        var renewed = new GrammarlyProSession("invented-grauth-2", "invented-csrf-2", Account, null);
        _store.Put(Account, renewed);

        var session = await _sessions.RenewAsync(_services, s_owner, Account, s_refused, CancellationToken.None);

        Assert.Equal(renewed, session);
        Assert.Equal(0, _refresher.Calls);
    }

    [Fact]
    public async Task ARenewedSessionNamingAnotherAccount_IsNotUsedOrKept()
    {
        _store.Put(Account, s_refused);
        _refresher.Next = () => new GrammarlyProSession("invented-grauth-9", "invented-csrf-9", "someone-else", null).ToSnapshotJson();

        await Assert.ThrowsAsync<SiteUnavailableException>(() =>
            _sessions.RenewAsync(_services, s_owner, Account, s_refused, CancellationToken.None));

        Assert.Contains("invented-grauth-1", _store.Get(Account));
    }

    [Fact]
    public async Task ASignedOutAccount_IsTheOnlyCaseThatGivesNoSession()
    {
        _store.Put(Account, s_refused);
        _refresher.Next = () => null;

        Assert.Null(await _sessions.RenewAsync(_services, s_owner, Account, s_refused, CancellationToken.None));
    }

    [Fact]
    public async Task WithoutARefresher_ARefusedSessionCannotBeRenewed_AndSaysSo()
    {
        var services = new ServiceCollection().AddSingleton<ISiteSessionStore>(_store).BuildServiceProvider();
        _store.Put(Account, s_refused);

        var error = await Assert.ThrowsAsync<SiteUnavailableException>(() =>
            _sessions.RenewAsync(services, s_owner, Account, s_refused, CancellationToken.None));

        Assert.Contains("reconnect", error.Message);
    }
}
