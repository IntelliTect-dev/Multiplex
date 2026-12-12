using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using Multiplex.Sites.Pushover;
using Multiplex.Sites.Pushover.Tests;
using Multiplex.Web.Services.Pushover;

namespace Multiplex.Tests.Services.Pushover;

/// <summary>
/// The Pushover service (#406) over a stand-in pushover.net: its connect-page sign-in and its tools. No tool hands a
/// new application's token to the chat.
/// </summary>
public sealed class PushoverServiceTests
{
    private const string Owner = "owner-1";
    private readonly FakePushover _site = new();
    private readonly PushoverClient _client;
    private readonly PushoverSignInDefinition _definition;

    public PushoverServiceTests()
    {
        _client = new PushoverClient(_site.Client(), new Uri("https://pushover.test/"));
        _definition = new PushoverSignInDefinition(_client);
    }

    private static Dictionary<string, string> Values(string password, string? code = null)
    {
        var values = new Dictionary<string, string> { ["email"] = FakePushover.Email, ["password"] = password };
        if (code is not null) values["code"] = code;
        return values;
    }

    [Fact]
    public async Task Sign_in_names_the_account_by_a_hash_of_its_user_key_and_keeps_no_secret()
    {
        var result = await _definition.SignInAsync(Values(FakePushover.Password), CancellationToken.None);

        var signedIn = Assert.IsType<SiteFormSignInResult.SignedIn>(result);
        Assert.Equal("pushover", signedIn.Account.Site);
        Assert.Equal(PushoverSession.AccountIdOf(FakePushover.UserKey), signedIn.Account.AccountId);
        Assert.Equal([FakePushover.Email], signedIn.Account.Emails);
        Assert.DoesNotContain(FakePushover.Password, signedIn.SnapshotJson);
        Assert.DoesNotContain(FakePushover.UserKey, signedIn.SnapshotJson);
        Assert.True(await _definition.IsSessionValidAsync(signedIn.SnapshotJson, CancellationToken.None));
    }

    [Fact]
    public async Task Two_factor_account_is_asked_for_its_code_and_the_password_again()
    {
        _site.TwoFactor = true;

        var asked = await _definition.SignInAsync(Values(FakePushover.Password), CancellationToken.None);

        var more = Assert.IsType<SiteFormSignInResult.NeedsMore>(asked);
        Assert.Equal(["email", "password", "code"], more.Fields.Select(f => f.Name));
        var done = await _definition.SignInAsync(Values(FakePushover.Password, FakePushover.TwoFactorCode), CancellationToken.None);
        Assert.IsType<SiteFormSignInResult.SignedIn>(done);
    }

    [Fact]
    public async Task Wrong_password_is_a_failure_in_pushovers_words()
    {
        var result = await _definition.SignInAsync(Values("wrong"), CancellationToken.None);

        Assert.Contains("Invalid e-mail address or password", Assert.IsType<SiteFormSignInResult.Failed>(result).Message);
    }

    [Fact]
    public async Task Create_application_returns_its_page_but_never_its_token()
    {
        var (http, services) = await SignedInRequestAsync();

        var json = await PushoverTools.CreateApplication(_client, http, services, "Codi", accept_terms: true);

        Assert.Contains("\"created\":true", json);
        Assert.DoesNotContain(FakePushover.NewToken, json);
        // Nor the application's page address, whose id is the token's first characters.
        Assert.DoesNotContain("/apps/", json);
    }

    [Fact]
    public async Task Create_application_without_accepting_the_terms_is_refused()
    {
        var (http, services) = await SignedInRequestAsync();

        var e = await Assert.ThrowsAsync<McpException>(() => PushoverTools.CreateApplication(_client, http, services, "Codi", accept_terms: false));

        Assert.Contains("Terms of Service", e.Message);
        Assert.Empty(_site.Apps);
    }

    [Fact]
    public async Task Get_account_lists_devices_and_applications_without_keys()
    {
        _site.Apps.Add(("Multiplex", "q7z2k9-multiplex"));
        var (http, services) = await SignedInRequestAsync();

        var json = await PushoverTools.GetAccount(_client, http, services);

        Assert.Contains("Pixel11", json);
        Assert.Contains("\"Multiplex\"", json);
        Assert.DoesNotContain("q7z2k9", json);
        Assert.DoesNotContain(FakePushover.UserKey, json);
    }

    [Fact]
    public async Task Register_device_returns_the_one_time_link()
    {
        var (http, services) = await SignedInRequestAsync();

        var json = await PushoverTools.RegisterDevice(_client, http, services, "Globetrotter");

        Assert.Contains("https://pushover.test/desktop_login/", json);
    }

    [Fact]
    public async Task Ended_session_asks_to_reconnect_and_lets_the_host_sign_the_account_out()
    {
        var (http, services) = await SignedInRequestAsync();
        _site.SessionEnded = true;

        var e = await Assert.ThrowsAsync<McpException>(() => PushoverTools.GetAccount(_client, http, services));

        Assert.Contains("Reconnect the Pushover connector", e.Message);
        Assert.Single(services.GetRequiredService<RecordingRefresher>().Calls);
    }

    private async Task<(IHttpContextAccessor Http, IServiceProvider Services)> SignedInRequestAsync()
    {
        var signedIn = Assert.IsType<SiteFormSignInResult.SignedIn>(
            await _definition.SignInAsync(Values(FakePushover.Password), CancellationToken.None));
        var store = new MemoryStore();
        await store.SetAsync(Owner, "pushover", signedIn.Account.AccountId, signedIn.SnapshotJson, CancellationToken.None);
        var refresher = new RecordingRefresher();
        var services = new ServiceCollection()
            .AddSingleton<ISiteSessionStore>(store)
            .AddSingleton(refresher)
            .AddSingleton<ISiteSessionRefresher>(refresher)
            .BuildServiceProvider();
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new(SiteClaims.Owner, Owner), new(SiteClaims.Site, "pushover"), new(SiteClaims.AccountId, signedIn.Account.AccountId)], "test"));
        return (new FixedAccessor { HttpContext = new DefaultHttpContext { User = user } }, services);
    }

    /// <summary>The request, held plainly: the real accessor's async-local value does not flow back out of a helper.</summary>
    private sealed class FixedAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private sealed class MemoryStore : ISiteSessionStore
    {
        private readonly ConcurrentDictionary<string, string> _sessions = new();

        public Task<string?> GetAsync(string owner, string site, string accountId, CancellationToken ct) =>
            Task.FromResult(_sessions.TryGetValue($"{owner}/{site}/{accountId}", out var s) ? s : null);

        public Task SetAsync(string owner, string site, string accountId, string snapshotJson, CancellationToken ct)
        {
            _sessions[$"{owner}/{site}/{accountId}"] = snapshotJson;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string owner, string site, string accountId, CancellationToken ct)
        {
            _sessions.TryRemove($"{owner}/{site}/{accountId}", out _);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingRefresher : ISiteSessionRefresher
    {
        public ConcurrentQueue<string> Calls { get; } = new();

        public Task<string?> RefreshAsync(string owner, string site, string accountId, CancellationToken ct)
        {
            Calls.Enqueue(accountId);
            return Task.FromResult<string?>(null);
        }
    }
}
