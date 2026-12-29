namespace Multiplex.Server.SignIn;

/// <summary>
/// When the server starts, moves the browser profiles a site kept in its own folder before it joined a sign-in group
/// (<see cref="ISiteSignInDefinition.SignInGroup"/>, #439) into the group's shared folder, so the person's sign-in carries
/// over and every site of the group can use it:
/// <c>users/{owner}/sites/{slug}/profiles/{account}</c> to <c>users/{owner}/signin-groups/{group}/profiles/{account}</c>.
/// <list type="bullet">
/// <item>no profile for the account in the group's folder yet: the site's profile is moved there;</item>
/// <item>the group's folder already has one (another site of the group signed in to the account since): the group's is
/// kept, and the site's own copy, which holds the same account's cookies, is deleted;</item>
/// <item>a half-finished sign-in's leftover (<c>temp-*</c>, <c>*.old-*</c>) is deleted, as the startup sweep would.</item>
/// </list>
/// Runs after <see cref="SiteDataMover"/> (a renamed service's folder is in place first) and before the sweeps. Never
/// stops the server from starting: a profile that cannot be moved now is left where it is and tried again at the next start. Running again changes nothing.
/// </summary>
public sealed class SignInGroupProfileMover(
    IEnumerable<ISiteSignInDefinition> definitions,
    SiteBrowserManager manager,
    ILogger<SignInGroupProfileMover> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var paths = manager.Paths;
        var grouped = definitions.Where(d => paths.GroupOf(d.Slug) is not null).Select(d => d.Slug).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (grouped.Count == 0) return;

        string[] userDirs;
        try
        {
            if (!Directory.Exists(paths.UsersDirectory)) return;
            userDirs = Directory.GetDirectories(paths.UsersDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not list people's folders to move sign-in profiles into their groups ({Error}); trying again at the next start.",
                ex.GetType().Name);
            return;
        }

        foreach (var userDir in userDirs)
        {
            string owner;
            try
            {
                owner = SignInPaths.CheckOwner(Path.GetFileName(userDir));
            }
            catch (ArgumentException)
            {
                continue;
            }
            foreach (var site in grouped)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await MoveAsync(owner, site);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    logger.LogWarning("Could not move a person's {Site} sign-in profiles into its group yet ({Error}); until it moves, that sign-in cannot renew. Trying again at the next start.",
                        site, ex.GetType().Name);
                }
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task MoveAsync(string owner, string site)
    {
        var paths = manager.Paths;
        var from = paths.EnsureInsideDataPath(paths.SiteProfilesDirectory(owner, site));
        if (!Directory.Exists(from)) return;
        var to = paths.EnsureInsideDataPath(paths.ProfilesDirectory(owner, site));
        var group = paths.GroupOf(site);

        foreach (var profile in Directory.GetDirectories(from))
        {
            var name = Path.GetFileName(profile);
            // No lock check: no browser of this server runs before it starts, and on Linux a killed Chrome leaves a
            // SingletonLock link behind that would hold the profile back at every start. A folder something really holds
            // fails the move below and is tried again at the next start.
            var target = Path.Combine(to, name);
            if (SignInPaths.IsTransientProfileName(name) || Directory.Exists(target))
            {
                if (await manager.DiscardProfileAsync(profile))
                    logger.LogInformation("Deleted {Site} sign-in profile {Profile}: the {Group} sign-in group already keeps this account's profile, or it is a leftover.",
                        site, name, group);
                continue;
            }
            Directory.CreateDirectory(to);
            Directory.Move(profile, target);
            logger.LogInformation("Moved {Site} sign-in profile {Profile} into the {Group} sign-in group, shared by its sites.", site, name, group);
        }

        if (Directory.GetFileSystemEntries(from).Length == 0) Directory.Delete(from);
    }
}
