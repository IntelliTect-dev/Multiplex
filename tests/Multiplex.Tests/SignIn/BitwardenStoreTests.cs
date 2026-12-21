using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Multiplex.Secrets;
using Multiplex.Server.SignIn;
using Multiplex.Tests.Identity;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// A person who links Bitwarden keeps their site sessions in their own Secrets Manager project; everyone else keeps the
/// server's store, and linking or unlinking moves the person's sessions (#472). Bitwarden is an in-memory vault here.
/// </summary>
public sealed class BitwardenStoreTests : IDisposable
{
    private static readonly string Owner = TestPeople.OwnerOf();
    private static readonly string Friend = TestPeople.OwnerOf(TestPeople.Friend);
    private static readonly BitwardenAccess Access = new("0.token.secret:key", Guid.NewGuid());

    private readonly string _dataPath = Path.Combine(Path.GetTempPath(), "multiplex-bitwarden-tests", Guid.NewGuid().ToString("N"));
    private readonly SignInPaths _paths;
    private readonly IDataProtectionProvider _protection;
    private readonly FakeVaults _vaults = new();
    private readonly BitwardenLinks _links;
    private readonly SiteSessionStore _store;
    private readonly BitwardenLinking _linking;

    public BitwardenStoreTests()
    {
        _paths = new SignInPaths(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Multiplex:DataPath"] = _dataPath }).Build());
        _protection = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_dataPath, "keys")));
        _links = new BitwardenLinks(_protection, _paths, _vaults, NullLogger<BitwardenLinks>.Instance);
        _store = new SiteSessionStore(_protection, _paths, NullLogger<SiteSessionStore>.Instance, _links);
        _linking = new BitwardenLinking(_links, _store, _paths, _vaults, NullLogger<BitwardenLinking>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataPath)) Directory.Delete(_dataPath, recursive: true);
    }

    private static CancellationToken Ct => CancellationToken.None;

    private InMemorySecretVault Vault => _vaults.For(Access);

    private string[] SessionFiles(string owner) =>
        Directory.Exists(Path.Combine(_dataPath, "users", owner, "sites"))
            ? Directory.GetFiles(Path.Combine(_dataPath, "users", owner, "sites"), "*.bin", SearchOption.AllDirectories)
                .Where(f => Path.GetFileName(Path.GetDirectoryName(f)) == "sessions").ToArray()
            : [];

    [Fact]
    public async Task A_person_who_has_not_linked_Bitwarden_keeps_sessions_on_the_server()
    {
        await _store.SetAsync(Owner, "tripit", "ref-1", """{"cookie":"a"}""", Ct);

        Assert.Single(SessionFiles(Owner));
        Assert.Empty(Vault.Keys);
        Assert.Equal("""{"cookie":"a"}""", await _store.GetAsync(Owner, "tripit", "ref-1", Ct));
    }

    [Fact]
    public async Task Linking_moves_the_persons_sessions_to_Bitwarden_and_later_calls_use_it()
    {
        await _store.SetAsync(Owner, "tripit", "ref-1", """{"cookie":"trip"}""", Ct);
        await _store.SetAsync(Owner, "pushover", "acct-9", """{"cookie":"push"}""", Ct);

        var moved = await _linking.LinkAsync(Owner, Access, Ct);

        Assert.Equal(2, moved);
        Assert.Empty(SessionFiles(Owner));
        Assert.Equal("""{"cookie":"trip"}""", await Vault.GetAsync(SecretKeys.Session("tripit", "ref-1"), Ct));
        Assert.Equal("""{"cookie":"trip"}""", await _store.GetAsync(Owner, "tripit", "ref-1", Ct));

        // A refresh after the link is written to Bitwarden, where the person's PCs read it.
        await _store.SetAsync(Owner, "tripit", "ref-1", """{"cookie":"refreshed"}""", Ct);
        Assert.Empty(SessionFiles(Owner));
        Assert.Equal("""{"cookie":"refreshed"}""", await Vault.GetAsync(SecretKeys.Session("tripit", "ref-1"), Ct));
        Assert.True(await _store.ExistsAsync(Owner, "tripit", "ref-1", Ct));
    }

    [Fact]
    public async Task Each_call_uses_the_store_of_the_person_making_it()
    {
        await _store.SetAsync(Friend, "tripit", "ref-1", """{"cookie":"friend"}""", Ct);
        await _linking.LinkAsync(Owner, Access, Ct);

        await _store.SetAsync(Owner, "tripit", "ref-1", """{"cookie":"owner"}""", Ct);

        Assert.Equal("""{"cookie":"friend"}""", await _store.GetAsync(Friend, "tripit", "ref-1", Ct));
        Assert.Single(SessionFiles(Friend));
        Assert.Equal("""{"cookie":"owner"}""", await _store.GetAsync(Owner, "tripit", "ref-1", Ct));
        Assert.Single(Vault.Keys);
    }

    [Fact]
    public async Task A_token_Bitwarden_refuses_changes_nothing()
    {
        await _store.SetAsync(Owner, "tripit", "ref-1", """{"cookie":"a"}""", Ct);
        var refused = new BitwardenAccess(FakeVaults.RefusedToken, Guid.NewGuid());

        await Assert.ThrowsAsync<SecretVaultException>(() => _linking.LinkAsync(Owner, refused, Ct));

        Assert.False(_links.IsLinked(Owner));
        Assert.Single(SessionFiles(Owner));
        Assert.Equal("""{"cookie":"a"}""", await _store.GetAsync(Owner, "tripit", "ref-1", Ct));
    }

    [Fact]
    public async Task A_copy_that_fails_part_way_leaves_the_person_unlinked_with_their_files()
    {
        await _store.SetAsync(Owner, "tripit", "ref-1", """{"cookie":"a"}""", Ct);
        _vaults.FailWritesAfter = 1; // the write check passes, the first session write fails

        await Assert.ThrowsAsync<SecretVaultException>(() => _linking.LinkAsync(Owner, Access, Ct));

        Assert.False(_links.IsLinked(Owner));
        Assert.Single(SessionFiles(Owner));
    }

    [Fact]
    public async Task Linking_twice_is_refused()
    {
        await _linking.LinkAsync(Owner, Access, Ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _linking.LinkAsync(Owner, Access, Ct));
    }

    [Fact]
    public async Task Unlinking_copies_the_server_sessions_back_and_leaves_them_in_Bitwarden_for_the_PCs()
    {
        await _store.SetAsync(Owner, "tripit", "ref-1", """{"cookie":"a"}""", Ct);
        await _linking.LinkAsync(Owner, Access, Ct);
        await _store.SetAsync(Owner, "tripit", "ref-1", """{"cookie":"refreshed"}""", Ct);
        // A session a module signed in on its own belongs to no server account: it is not copied.
        await Vault.SetAsync(SecretKeys.SessionForHash("tripit", SecretKeys.LocalAccount), """{"cookie":"pc"}""", Ct);

        var copied = await _linking.UnlinkAsync(Owner, copySessions: true, Ct);

        Assert.Equal(1, copied);
        Assert.False(_links.IsLinked(Owner));
        Assert.Single(SessionFiles(Owner));
        Assert.Equal("""{"cookie":"refreshed"}""", await _store.GetAsync(Owner, "tripit", "ref-1", Ct));
        Assert.Equal("""{"cookie":"refreshed"}""", await Vault.GetAsync(SecretKeys.Session("tripit", "ref-1"), Ct));
    }

    [Fact]
    public async Task Unlinking_when_Bitwarden_cannot_be_reached_keeps_the_link_unless_forced()
    {
        await _store.SetAsync(Owner, "tripit", "ref-1", """{"cookie":"a"}""", Ct);
        await _linking.LinkAsync(Owner, Access, Ct);
        Vault.Failure = new SecretVaultException("Bitwarden is down.");

        await Assert.ThrowsAsync<SecretVaultException>(() => _linking.UnlinkAsync(Owner, copySessions: true, Ct));
        Assert.True(_links.IsLinked(Owner));

        Assert.Equal(0, await _linking.UnlinkAsync(Owner, copySessions: false, Ct));
        Assert.False(_links.IsLinked(Owner));
        Assert.Null(await _store.GetAsync(Owner, "tripit", "ref-1", Ct));
    }

    [Fact]
    public async Task A_linked_person_whose_Bitwarden_cannot_be_reached_gets_an_error_not_an_empty_session()
    {
        await _linking.LinkAsync(Owner, Access, Ct);
        Vault.Failure = new SecretVaultException("Bitwarden is down.");

        await Assert.ThrowsAsync<SecretVaultException>(() => _store.GetAsync(Owner, "tripit", "ref-1", Ct));
    }

    [Fact]
    public async Task The_link_is_encrypted_and_bound_to_the_person()
    {
        await _linking.LinkAsync(Owner, Access, Ct);
        var file = _paths.BitwardenLinkFile(Owner);

        Assert.DoesNotContain(Access.AccessToken, System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file)));
        Assert.Equal(Access.OrganizationId, (await _links.GetAccessAsync(Owner, Ct))!.OrganizationId);

        // Copied into another person's folder, it does not read as their link.
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.BitwardenLinkFile(Friend))!);
        File.Copy(file, _paths.BitwardenLinkFile(Friend));
        await Assert.ThrowsAsync<SecretVaultException>(() => _links.GetAccessAsync(Friend, Ct));
    }

    /// <summary>One in-memory vault per access token; a token named <see cref="RefusedToken"/> fails its check.</summary>
    public sealed class FakeVaults : ISecretVaultFactory
    {
        public const string RefusedToken = "0.refused.token:key";

        private readonly Dictionary<string, InMemorySecretVault> _vaults = [];

        /// <summary>When set, the vault fails every write after this many.</summary>
        public int? FailWritesAfter { get; set; }

        public InMemorySecretVault For(BitwardenAccess access)
        {
            lock (_vaults)
            {
                if (!_vaults.TryGetValue(access.AccessToken, out var vault)) _vaults[access.AccessToken] = vault = new InMemorySecretVault();
                return vault;
            }
        }

        public ISecretVault Create(BitwardenAccess access) => FailWritesAfter is { } n ? new FailingWrites(For(access), n) : For(access);

        public Task CheckAsync(ISecretVault vault, CancellationToken ct) =>
            ReferenceEquals(vault, _vaults.GetValueOrDefault(RefusedToken))
                ? throw new SecretVaultException("Bitwarden Secrets Manager could not check the access token (the access token was refused).")
                : Task.CompletedTask;

        private sealed class FailingWrites(ISecretVault inner, int allowed) : ISecretVault
        {
            private int _writes;

            public Task<string?> GetAsync(string key, CancellationToken ct) => inner.GetAsync(key, ct);

            public Task SetAsync(string key, string value, CancellationToken ct) =>
                ++_writes > allowed ? throw new SecretVaultException("write failed") : inner.SetAsync(key, value, ct);

            public Task<bool> RemoveAsync(string key, CancellationToken ct) => inner.RemoveAsync(key, ct);

            public Task<IReadOnlyList<SecretEntry>> ListAsync(string keyPrefix, CancellationToken ct) => inner.ListAsync(keyPrefix, ct);
        }
    }
}
