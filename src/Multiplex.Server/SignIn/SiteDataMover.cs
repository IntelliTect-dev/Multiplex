namespace Multiplex.Server.SignIn;

/// <summary>A service's slug changed from <paramref name="FromSlug"/> to <paramref name="ToSlug"/>: its people's sign-ins follow it.</summary>
public sealed record SiteDataMove(string FromSlug, string ToSlug);

/// <summary>
/// When the server starts, moves each person's stored sign-ins (sessions, account list and browser profiles) from a
/// service's former slug to its new one, <c>users/{owner}/sites/{from}</c> to <c>users/{owner}/sites/{to}</c>
/// (#371). Nothing is ever deleted:
/// <list type="bullet">
/// <item>no folder for the new slug: the old folder is renamed to it;</item>
/// <item>a folder for the new slug holding no sign-in (no <c>accounts.bin</c>, no session): it is moved aside to
/// <c>{to}.moved-aside-{time}</c> and the old folder takes its place;</item>
/// <item>a folder for the new slug holding a sign-in (the person signed in again since): it is kept, and the old folder is
/// moved aside to <c>{from}.moved-aside-{time}</c>.</item>
/// </list>
/// A folder moved aside has a name no slug can have, so nothing reads it again. Running again changes nothing. Grants
/// and tokens are not moved: they were issued for the old address. Never stops the server from starting: a person
/// whose folder cannot be moved now (a file in use) is tried again at the next start.
/// </summary>
public sealed class SiteDataMover(IEnumerable<SiteDataMove> moves, SignInPaths paths, ILogger<SiteDataMover> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var all = moves.ToList();
        if (all.Count == 0 || !Directory.Exists(paths.UsersDirectory)) return Task.CompletedTask;

        foreach (var userDir in Directory.GetDirectories(paths.UsersDirectory))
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
            foreach (var move in all)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Move(owner, move);
            }
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void Move(string owner, SiteDataMove move)
    {
        var from = paths.EnsureInsideDataPath(paths.SiteDirectory(owner, move.FromSlug));
        if (!Directory.Exists(from)) return;
        var to = paths.EnsureInsideDataPath(paths.SiteDirectory(owner, move.ToSlug));
        try
        {
            if (Directory.Exists(to))
            {
                if (HoldsSignIn(to))
                {
                    var aside = Aside(from);
                    Directory.Move(from, aside);
                    logger.LogWarning(
                        "Kept a person's {To} sign-ins and moved their older {From} sign-ins aside to {Aside} instead of over them.",
                        move.ToSlug, move.FromSlug, Path.GetFileName(aside));
                    return;
                }
                var leftover = Aside(to);
                Directory.Move(to, leftover);
                logger.LogWarning("Moved a person's {To} folder, which held no sign-in, aside to {Aside}.", move.ToSlug, Path.GetFileName(leftover));
            }
            Directory.Move(from, to);
            logger.LogInformation("Moved a person's {From} sign-ins to {To}.", move.FromSlug, move.ToSlug);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not move a person's {From} sign-ins to {To} yet ({Error}); trying again at the next start.",
                move.FromSlug, move.ToSlug, ex.GetType().Name);
        }
    }

    /// <summary>Whether a site folder holds anything that is a sign-in: an account list or a stored session.</summary>
    private static bool HoldsSignIn(string siteDir) =>
        File.Exists(Path.Combine(siteDir, "accounts.bin"))
        || (Directory.Exists(Path.Combine(siteDir, "sessions")) && Directory.EnumerateFileSystemEntries(Path.Combine(siteDir, "sessions")).Any());

    private static string Aside(string dir) =>
        $"{dir}.moved-aside-{DateTime.UtcNow:yyyyMMdd'T'HHmmss'Z'}-{Guid.NewGuid().ToString("N")[..6]}";
}
