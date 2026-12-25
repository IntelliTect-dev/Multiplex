using Multiplex.Server.SignIn;
using Multiplex.Tests.Identity;
using Xunit;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// Moving and deleting browser profiles on every system (#535): <see cref="ProfilePromotionTests"/> covers files that are
/// still open, which only block a move on Windows, so none of its tests run where CI does.
/// </summary>
public sealed class ProfileFolderTests : IAsyncLifetime
{
    private const string Account = "account-1";
    private static readonly string Owner = TestPeople.OwnerOf();

    private readonly SignInTestHost _host = new();
    private SiteBrowserManager Manager => _host.Get<SiteBrowserManager>();
    private string AccountProfile => Manager.Paths.AccountProfile(Owner, StubSignInDefinition.SiteSlug, Account);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private static void Fill(string folder, string file)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, file), file);
    }

    [Fact]
    public async Task A_new_sign_in_replaces_the_accounts_profile_and_leaves_no_copy_of_the_old_one()
    {
        Fill(AccountProfile, "old");
        var temp = Manager.Paths.NewTempProfile(Owner, StubSignInDefinition.SiteSlug);
        Fill(temp, "new");

        var target = await Manager.PromoteProfileAsync(Owner, StubSignInDefinition.SiteSlug, temp, Account);

        Assert.Equal(AccountProfile, target);
        Assert.Equal(["new"], Directory.GetFiles(target).Select(Path.GetFileName));
        Assert.Equal([target], Directory.GetDirectories(Manager.Paths.ProfilesDirectory(Owner, StubSignInDefinition.SiteSlug)));
    }

    [Fact]
    public async Task A_new_profile_that_cannot_move_in_leaves_the_account_its_old_one()
    {
        Fill(AccountProfile, "old");
        var missing = Manager.Paths.NewTempProfile(Owner, StubSignInDefinition.SiteSlug);
        if (Directory.Exists(missing)) Directory.Delete(missing);

        await Assert.ThrowsAnyAsync<IOException>(() =>
            Manager.PromoteProfileAsync(Owner, StubSignInDefinition.SiteSlug, missing, Account));

        Assert.True(File.Exists(Path.Combine(AccountProfile, "old")));
    }

    [Fact]
    public async Task A_folder_outside_the_data_folder_is_never_moved_or_deleted()
    {
        var outside = Directory.CreateTempSubdirectory("multiplex-outside").FullName;
        try
        {
            Fill(outside, "mine");

            await Assert.ThrowsAsync<InvalidOperationException>(() => Manager.DeleteProfileAsync(outside));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Manager.DiscardProfileAsync(outside));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Manager.PromoteProfileAsync(Owner, StubSignInDefinition.SiteSlug, outside, Account));

            Assert.True(File.Exists(Path.Combine(outside, "mine")));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task Deleting_a_profile_removes_it_and_deleting_it_again_is_no_error()
    {
        Fill(AccountProfile, "old");

        await Manager.DeleteProfileAsync(AccountProfile);
        await Manager.DeleteProfileAsync(AccountProfile);

        Assert.False(Directory.Exists(AccountProfile));
    }
}
