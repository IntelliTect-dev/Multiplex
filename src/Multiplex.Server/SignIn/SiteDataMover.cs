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
/// moved aside to <c>{from}.moved-aside-{time}</c>, from where it can be merged by hand.</item>
/// </list>
/// A folder moved aside has a name no slug can have, so nothing reads it again. Running again changes nothing. Grants
/// and tokens are not moved: they were issued for the old address (<see cref="Auth.MovedSiteGrantRevoker"/> revokes
/// them). Never stops the server from starting: what cannot be moved now (a file in use, a folder it may not read) is
/// left where it is and tried again at the next start.
/// </summary>
public sealed class SiteDataMover(IEnumerable<SiteDataMove> moves, SignInPaths paths, ILogger<SiteDataMover> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var all = moves.ToList();
        if (all.Count == 0) return Task.CompletedTask;

        string[] userDirs;
        try
        {
            if (!Directory.Exists(paths.UsersDirectory)) return Task.CompletedTask;
            userDirs = Directory.GetDirectories(paths.UsersDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not list people's folders to move renamed services' sign-ins ({Error}); trying again at the next start.",
                ex.GetType().Name);
            return Task.CompletedTask;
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
            foreach (var move in all)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Move(owner, move);
            }
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// What is wrong with <paramref name="moves"/> on a server serving <paramref name="servedSlugs"/>: each must move to
    /// a served slug, from one no longer served, at most once, and no slug may be both moved to and moved from (a
    /// chain or a cycle).
    /// </summary>
    internal static IReadOnlyList<string> ProblemsOf(IEnumerable<SiteDataMove> moves, IEnumerable<string> servedSlugs)
    {
        var all = moves.ToList();
        var served = servedSlugs.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        foreach (var move in all)
        {
            if (!served.Contains(move.ToSlug)) problems.Add($"'{move.ToSlug}' is not a service this server serves (moved to from '{move.FromSlug}')");
            if (served.Contains(move.FromSlug)) problems.Add($"'{move.FromSlug}' is still served, so its sign-ins cannot move to '{move.ToSlug}'");
        }
        problems.AddRange(all.GroupBy(m => m.FromSlug, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => $"'{g.Key}' is moved twice"));
        var targets = all.Select(m => m.ToSlug).ToHashSet(StringComparer.OrdinalIgnoreCase);
        problems.AddRange(all.Select(m => m.FromSlug).Where(targets.Contains).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(s => $"'{s}' is both moved to and moved from (a chain or a cycle)"));
        return problems;
    }

    private void Move(string owner, SiteDataMove move)
    {
        try
        {
            var from = paths.EnsureInsideDataPath(paths.SiteDirectory(owner, move.FromSlug));
            if (!Directory.Exists(from)) return;
            var to = paths.EnsureInsideDataPath(paths.SiteDirectory(owner, move.ToSlug));
            if (Directory.Exists(to))
            {
                if (HoldsSignIn(to))
                {
                    var aside = Aside(from);
                    Directory.Move(from, aside);
                    logger.LogWarning(
                        "Kept a person's {To} sign-ins and moved their older {From} sign-ins aside to {Aside} instead of over them. " +
                        "Merge that folder into {To} by hand to keep any of its accounts.",
                        move.ToSlug, move.FromSlug, Path.GetFileName(aside), move.ToSlug);
                    return;
                }
                var leftover = Aside(to);
                Directory.Move(to, leftover);
                logger.LogWarning("Moved a person's {To} folder, which held no sign-in, aside to {Aside}.", move.ToSlug, Path.GetFileName(leftover));
            }
            Directory.Move(from, to);
            logger.LogInformation("Moved a person's {From} sign-ins to {To}.", move.FromSlug, move.ToSlug);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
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
