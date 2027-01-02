using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Multiplex.Server.SignIn;
using Multiplex.Tests.Identity;

namespace Multiplex.Tests.SignIn;

/// <summary>A holder that keeps an account's profile between calls gives it back when a sign-in or sign-out waits for it (#594).</summary>
public sealed class AccountLockTests : IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("multiplex-lock-").FullName;
    private readonly SiteBrowserManager _manager;

    public AccountLockTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Multiplex:DataPath"] = _data }).Build();
        _manager = new SiteBrowserManager(config, Options.Create(new SignInOptions()), new SignInPaths(config), NullLogger<SiteBrowserManager>.Instance);
    }

    public void Dispose()
    {
        _manager.Dispose();
        Directory.Delete(_data, recursive: true);
    }

    private async Task<IDisposable> LockAsync(string account = "acct", Action? wanted = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await _manager.LockAccountAsync(TestPeople.OwnerOf(), "whatsapp", account, timeout.Token, wanted);
    }

    [Fact]
    public async Task The_holder_is_asked_only_when_someone_waits_for_the_same_account()
    {
        var asked = 0;
        IDisposable? kept = null;
        kept = await LockAsync(wanted: () =>
        {
            asked++;
            kept!.Dispose();
        });
        using (await LockAsync("other")) Assert.Equal(0, asked);

        using (await LockAsync()) Assert.Equal(1, asked);
        // The next holder keeps it only for its own work, and nobody asks the earlier one again.
        using (await LockAsync()) Assert.Equal(1, asked);
    }
}
