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
    private readonly PersonalSecretStore _agent;
    private readonly BitwardenLinking _linking;

    public BitwardenStoreTests()
    {
        _paths = new SignInPaths(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Multiplex:DataPath"] = _dataPath }).Build());
        _protection = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_dataPath, "keys")));
        _links = new BitwardenLinks(_protection, _paths, _vaults, NullLogger<BitwardenLinks>.Instance);
        _store = new SiteSessionStore(_protection, _paths, NullLogger<SiteSessionStore>.Instance, _links);
        _agent = new PersonalSecretStore(new PersonalSecret("helper", "Tests.Helper.v1", Path.Combine("agents", "helper", "session.bin")),
            _protection, _paths, _links, NullLogger<PersonalSecretStore>.Instance);
        _linking = new BitwardenLinking(_links, _store, _paths, _vaults, NullLogger<BitwardenLinking>.Instance, [_agent]);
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

        Assert.Equal(new LinkResult(2, 0), moved);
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

    /// <summary>Session data that does not compress: too large for Secrets Manager even gzip-compressed.</summary>
    private static string Oversized() =>
        "{\"cookie\":\"" + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(30_000)) + "\"}";

    [Fact]
    public async Task A_session_too_large_for_Bitwarden_stays_on_the_server_when_linking()
    {
        var large = Oversized();
        await _store.SetAsync(Owner, "google", "acct-big", large, Ct);
        await _store.SetAsync(Owner, "tripit", "ref-1", """{"cookie":"trip"}""", Ct);

        var result = await _linking.LinkAsync(Owner, Access, Ct);

        Assert.Equal(new LinkResult(1, 1), result);
        Assert.True(_links.IsLinked(Owner));
        Assert.Single(SessionFiles(Owner));
        Assert.Equal(large, await _store.GetAsync(Owner, "google", "acct-big", Ct));
        Assert.True(await _store.ExistsAsync(Owner, "google", "acct-big", Ct));
        Assert.Equal("""{"cookie":"trip"}""", await _store.GetAsync(Owner, "tripit", "ref-1", Ct));
    }

    [Fact]
    public async Task A_refreshed_session_too_large_for_Bitwarden_is_kept_on_the_server_not_lost()
    {
        await _linking.LinkAsync(Owner, Access, Ct);
        await _store.SetAsync(Owner, "google", "acct-big", """{"cookie":"small"}""", Ct);

        var large = Oversized();
        await _store.SetAsync(Owner, "google", "acct-big", large, Ct);

        // The older, smaller copy is gone from Bitwarden, so no holder reads a stale session.
        Assert.Null(await Vault.GetAsync(SecretKeys.Session("google", "acct-big"), Ct));
        Assert.Equal(large, await _store.GetAsync(Owner, "google", "acct-big", Ct));

        // Once it fits again it goes back to Bitwarden, and the server copy goes.
        await _store.SetAsync(Owner, "google", "acct-big", """{"cookie":"small again"}""", Ct);
        Assert.Empty(SessionFiles(Owner));
        Assert.Equal("""{"cookie":"small again"}""", await _store.GetAsync(Owner, "google", "acct-big", Ct));

        await _store.RemoveAsync(Owner, "google", "acct-big", Ct);
        Assert.Null(await _store.GetAsync(Owner, "google", "acct-big", Ct));
    }

    [Fact]
    public async Task Relinking_with_a_session_that_grew_too_large_does_not_go_back_to_Bitwardens_older_copy()
    {
        await _linking.LinkAsync(Owner, Access, Ct);
        await _store.SetAsync(Owner, "google", "acct-big", """{"cookie":"old"}""", Ct);
        await _linking.UnlinkAsync(Owner, copySessions: true, Ct);
        var large = Oversized();
        await _store.SetAsync(Owner, "google", "acct-big", large, Ct);

        await _linking.LinkAsync(Owner, Access, Ct);

        Assert.Equal(large, await _store.GetAsync(Owner, "google", "acct-big", Ct));
    }

    [Fact]
    public async Task An_oversized_save_that_cannot_clear_Bitwardens_older_copy_fails_and_writes_nothing()
    {
        await _linking.LinkAsync(Owner, Access, Ct);
        await _store.SetAsync(Owner, "google", "acct-big", """{"cookie":"old"}""", Ct);
        _vaults.FailRemoves = true;

        await Assert.ThrowsAsync<SecretVaultException>(() => _store.SetAsync(Owner, "google", "acct-big", Oversized(), Ct));

        Assert.Empty(SessionFiles(Owner));
        Assert.Equal("""{"cookie":"old"}""", await _store.GetAsync(Owner, "google", "acct-big", Ct));
    }

    [Fact]
    public async Task A_file_left_behind_by_the_link_never_comes_back_once_Bitwarden_has_the_session()
    {
        await _store.SetAsync(Owner, "tripit", "ref-1", """{"cookie":"left behind"}""", Ct);
        var file = SessionFiles(Owner).Single();
        var bytes = await File.ReadAllBytesAsync(file);
        await _linking.LinkAsync(Owner, Access, Ct);
        await File.WriteAllBytesAsync(file, bytes); // as if it could not be deleted

        Assert.Equal("""{"cookie":"left behind"}""", await _store.GetAsync(Owner, "tripit", "ref-1", Ct));
        await Vault.RemoveAsync(SecretKeys.Session("tripit", "ref-1"), Ct); // a module signed out

        Assert.Null(await _store.GetAsync(Owner, "tripit", "ref-1", Ct));
    }

    [Fact]
    public async Task An_assistant_sign_in_moves_to_Bitwarden_with_the_link_and_back_with_the_unlink()
    {
        var file = Path.Combine(_paths.UserDirectory(Owner), "agents", "helper", "session.bin");
        await _agent.SetAsync(Owner, "token-1", Ct);
        Assert.True(File.Exists(file));

        Assert.Equal(new LinkResult(1, 0), await _linking.LinkAsync(Owner, Access, Ct));

        Assert.False(File.Exists(file));
        Assert.Equal("token-1", await Vault.GetAsync("multiplex/agents/helper", Ct));
        Assert.Equal("token-1", await _agent.GetAsync(Owner, Ct));
        await _agent.SetAsync(Owner, "token-2", Ct);
        Assert.False(File.Exists(file));

        Assert.Equal(1, await _linking.UnlinkAsync(Owner, copySessions: true, Ct));

        Assert.Equal("token-2", await _agent.GetAsync(Owner, Ct));
        Assert.DoesNotContain("multiplex/agents/helper", Vault.Keys); // no PC uses it, so it does not wait there to come back
    }

    [Fact]
    public async Task An_assistant_sign_in_forgotten_while_unlinked_does_not_come_back_with_the_next_link()
    {
        await _agent.SetAsync(Owner, "token-1", Ct);
        await _linking.LinkAsync(Owner, Access, Ct);
        await _linking.UnlinkAsync(Owner, copySessions: false, Ct); // Bitwarden was not reached, so its copy is still there
        await _agent.RemoveAsync(Owner, Ct);

        await _linking.LinkAsync(Owner, Access, Ct);

        Assert.Null(await _agent.GetAsync(Owner, Ct));
    }

    [Fact]
    public async Task A_read_returns_its_value_when_only_the_clean_up_after_it_fails()
    {
        await _store.SetAsync(Owner, "tripit", "ref-1", """{"cookie":"a"}""", Ct);
        var file = SessionFiles(Owner).Single();
        var bytes = await File.ReadAllBytesAsync(file);
        await _linking.LinkAsync(Owner, Access, Ct);
        await File.WriteAllBytesAsync(file, bytes);
        _vaults.FailReadsAfter = 1;

        Assert.Equal("""{"cookie":"a"}""", await _store.GetAsync(Owner, "tripit", "ref-1", Ct));
    }

    [Fact]
    public async Task An_assistant_sign_in_from_before_the_link_still_works_and_goes_to_Bitwarden_when_saved()
    {
        // A person who linked Bitwarden before assistants were covered has the link and the old file (#550).
        await _linking.LinkAsync(Owner, Access, Ct);
        var protector = _protection.CreateProtector("Tests.Helper.v1").CreateProtector(Owner);
        var file = Path.Combine(_paths.UserDirectory(Owner), "agents", "helper", "session.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllBytesAsync(file, protector.Protect("old-token"u8.ToArray()));

        Assert.Equal("old-token", await _agent.GetAsync(Owner, Ct));

        await _agent.SetAsync(Owner, "new-token", Ct);
        Assert.False(File.Exists(file));
        Assert.Equal("new-token", await Vault.GetAsync("multiplex/agents/helper", Ct));
        await _agent.RemoveAsync(Owner, Ct);
        Assert.Null(await _agent.GetAsync(Owner, Ct));
        Assert.Empty(Vault.Keys);
    }

    [Fact]
    public async Task Unlinking_does_not_wait_for_a_Bitwarden_call_in_flight()
    {
        await _linking.LinkAsync(Owner, Access, Ct);
        using var release = new ManualResetEventSlim();
        _vaults.DisposeWaitsFor = release;
        await _store.SetAsync(Owner, "tripit", "ref-1", """{"cookie":"a"}""", Ct);

        await _linking.UnlinkAsync(Owner, copySessions: true, Ct).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(_links.IsLinked(Owner));
        release.Set();
    }

    [Fact]
    public async Task A_read_that_meets_an_unlink_tries_once_more_instead_of_failing()
    {
        await _store.SetAsync(Owner, "tripit", "ref-1", """{"cookie":"trip"}""", Ct);
        _vaults.DisposedOnFirstRead = true;
        await _linking.LinkAsync(Owner, Access, Ct);

        Assert.Equal("""{"cookie":"trip"}""", await _store.GetAsync(Owner, "tripit", "ref-1", Ct));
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

        /// <summary>When set, the next vault made throws <see cref="ObjectDisposedException"/> on its first read, as a vault does that an unlink disposed.</summary>
        public bool DisposedOnFirstRead { get; set; }

        /// <summary>When set, every vault made fails to remove a secret from then on.</summary>
        public bool FailRemoves { get; set; }

        /// <summary>When set, the vaults made fail every read after this many more.</summary>
        public int? FailReadsAfter { get; set; }

        /// <summary>When set, disposing a vault made blocks until it is set, as Bitwarden's client does during a call.</summary>
        public ManualResetEventSlim? DisposeWaitsFor { get; set; }

        public ISecretVault Create(BitwardenAccess access)
        {
            if (FailWritesAfter is { } n) return new FailingWrites(For(access), n);
            return DisposedOnFirstRead ? new DisposedOnce(For(access)) : new Watched(For(access), this);
        }

        private sealed class Watched(ISecretVault inner, FakeVaults options) : ISecretVault, IDisposable
        {
            public ISecretVault Inner => inner;

            public Task<string?> GetAsync(string key, CancellationToken ct) =>
                options.FailReadsAfter is { } left && (options.FailReadsAfter = left - 1) < 0 ? throw new SecretVaultException("read failed") : inner.GetAsync(key, ct);

            public Task SetAsync(string key, string value, CancellationToken ct) => inner.SetAsync(key, value, ct);

            public Task<bool> RemoveAsync(string key, CancellationToken ct) =>
                options.FailRemoves ? throw new SecretVaultException("remove failed") : inner.RemoveAsync(key, ct);

            public Task<IReadOnlyList<SecretEntry>> ListAsync(string keyPrefix, CancellationToken ct) => inner.ListAsync(keyPrefix, ct);

            public void Dispose() => options.DisposeWaitsFor?.Wait(TimeSpan.FromSeconds(30));
        }

        private sealed class DisposedOnce(ISecretVault inner) : ISecretVault
        {
            private int _reads;

            public Task<string?> GetAsync(string key, CancellationToken ct) =>
                ++_reads == 1 ? throw new ObjectDisposedException(nameof(BitwardenSecretVault)) : inner.GetAsync(key, ct);

            public Task SetAsync(string key, string value, CancellationToken ct) => inner.SetAsync(key, value, ct);

            public Task<bool> RemoveAsync(string key, CancellationToken ct) => inner.RemoveAsync(key, ct);

            public Task<IReadOnlyList<SecretEntry>> ListAsync(string keyPrefix, CancellationToken ct) => inner.ListAsync(keyPrefix, ct);
        }

        public Task CheckAsync(ISecretVault vault, CancellationToken ct) =>
            vault is Watched { Inner: var inner } && ReferenceEquals(inner, _vaults.GetValueOrDefault(RefusedToken))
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
