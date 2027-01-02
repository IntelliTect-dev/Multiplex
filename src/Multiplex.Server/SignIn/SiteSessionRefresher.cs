using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Multiplex.Server.Sites;
using PuppeteerSharp;

namespace Multiplex.Server.SignIn;

/// <summary>A refresh that could not tell whether the person is signed in (blocked, timed out, no profile). Nothing was changed.</summary>
public sealed class SiteRefreshException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// <see cref="ISiteSessionRefresher"/>: relaunches the person's persistent profile for the account, loads the
/// site's refresh page and re-reads the session. Three outcomes, never more:
/// signed in → new snapshot stored and returned; on the site's login page → session removed,
/// grants revoked, browser profile deleted, <c>null</c>; anything else (block page, timeout, launch failure) →
/// <see cref="SiteRefreshException"/> with nothing touched. One refresh per person and account at a time,
/// and a repeat within <see cref="SignInOptions.RefreshCooldown"/> returns the last result.
/// </summary>
public sealed class SiteSessionRefresher(
    IEnumerable<ISiteSignInDefinition> definitions,
    SiteBrowserManager manager,
    SiteSessionStore store,
    SiteAccountIndex index,
    IOptions<SignInOptions> options,
    IServiceProvider services,
    TimeProvider time,
    ILogger<SiteSessionRefresher> logger) : ISiteSessionRefresher
{
    private readonly ConcurrentDictionary<string, LastRefresh> _last = new(StringComparer.Ordinal);

    public Task<string?> RefreshAsync(string owner, string site, string accountId, CancellationToken ct) =>
        RefreshAsync(owner, site, accountId, SiteCaptureKind.Renewal, ct);

    public async Task<string?> RefreshAsync(string owner, string site, string accountId, SiteCaptureKind kind, CancellationToken ct)
    {
        var definition = definitions.FirstOrDefault(d => string.Equals(d.Slug, site, StringComparison.OrdinalIgnoreCase))
            ?? throw new SiteRefreshException($"No sign-in definition for site '{site}'.");
        var key = SignInPaths.CheckOwner(owner) + "\n" + definition.Slug + "\n" + accountId;

        using (await manager.LockAccountAsync(owner, definition.Slug, accountId, ct))
        {
            if (_last.TryGetValue(key, out var last) && time.GetUtcNow() - last.At < options.Value.RefreshCooldown)
            {
                if (last.Failure is not null)
                    throw new SiteRefreshException("The last refresh for this account failed moments ago; try again shortly.", last.Failure);
                // Nothing stored since: a group sign-out may have removed it, and a sign-in on another site of the group may
                // have signed the profile in again since (#439), so look once more rather than repeat the old answer.
                var stored = await store.GetAsync(owner, definition.Slug, accountId, ct);
                if (stored is not null || manager.Paths.GroupOf(definition.Slug) is null
                    || !Directory.Exists(manager.Paths.AccountProfile(owner, definition.Slug, accountId)))
                    return stored;
            }

            try
            {
                var snapshot = await RefreshLockedAsync(owner, definition, accountId, kind, ct);
                _last[key] = new LastRefresh(time.GetUtcNow(), null);
                return snapshot;
            }
            catch (SiteRefreshException ex)
            {
                _last[key] = new LastRefresh(time.GetUtcNow(), ex);
                throw;
            }
        }
    }

    private async Task<string?> RefreshLockedAsync(string owner, ISiteSignInDefinition definition, string accountId, SiteCaptureKind kind,
        CancellationToken ct)
    {
        var site = definition.Slug;
        if (definition is ISiteFormSignIn form) return await RefreshFormLockedAsync(owner, form, accountId, ct);
        var profile = manager.Paths.AccountProfile(owner, site, accountId);
        if (!Directory.Exists(profile))
            throw new SiteRefreshException($"No browser profile is kept for this {definition.DisplayName} account.");

        IBrowser? browser = null;
        var signedOut = false;
        try
        {
            try
            {
                browser = await manager.LaunchAsync(site, profile, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new SiteRefreshException("The site browser could not be started.", ex);
            }

            var page = (await browser.PagesAsync()).FirstOrDefault() ?? await browser.NewPageAsync();
            var outcome = await SignInProbe.WaitForOutcomeAsync(definition, page, options.Value.RefreshTimeout, ct);

            if (outcome.Account is { } account)
            {
                if (account.AccountId != accountId && manager.Paths.GroupOf(site) is not null)
                {
                    // In a sign-in group, one site's answer must not sign every site out: a site that names the account
                    // differently would wipe the others' sign-ins (#439). Nothing is touched; the site's id is at fault.
                    logger.LogError("The {Site} profile for account {AccountId} names the account {Other}; its sign-in group shares the profile, so nothing was changed.",
                        site, accountId, account.AccountId);
                    throw new SiteRefreshException($"{definition.DisplayName} named the signed-in account differently from the rest of its sign-in group.");
                }

                if (account.AccountId != accountId)
                {
                    logger.LogWarning("The {Site} profile for account {AccountId} is now signed in as {Other}; treating {AccountId} as signed out.",
                        site, accountId, account.AccountId, accountId);
                    await SignedOutAsync(owner, site, accountId, ct);
                    signedOut = true;
                    return null;
                }

                var captured = await definition.CaptureSnapshotAsync(page, kind, ct);
                var snapshot = SnapshotMerge.Merge(definition, await store.GetAsync(owner, site, accountId, ct), captured, logger);
                await store.SetAsync(owner, site, accountId, snapshot, ct);
                await index.UpsertAsync(owner, account, ct);
                logger.LogInformation("Refreshed the {Site} session for account {AccountId}.", site, accountId);
                return snapshot;
            }

            if (outcome.SignedOut)
            {
                await SignedOutAsync(owner, site, accountId, ct);
                signedOut = true;
                return null;
            }

            throw new SiteRefreshException(
                $"{definition.DisplayName} showed neither a signed-in page nor its sign-in page (it may be blocking the browser).");
        }
        finally
        {
            await manager.CloseAsync(browser);
            // Only once Chrome has exited can its profile go; it is of no use to a signed-out account.
            if (signedOut) await DeleteProfileAsync(site, accountId, profile);
        }
    }

    /// <summary>
    /// A form sign-in keeps no browser profile: the stored session is asked whether it still works. Signed out removes it
    /// and revokes its grants, as for a browser sign-in; a site that cannot tell changes nothing.
    /// </summary>
    private async Task<string?> RefreshFormLockedAsync(string owner, ISiteFormSignIn form, string accountId, CancellationToken ct)
    {
        var site = form.Slug;
        var snapshot = await store.GetAsync(owner, site, accountId, ct);
        if (snapshot is null)
            throw new SiteRefreshException($"No {form.DisplayName} session is kept for this account.");
        bool? valid;
        try
        {
            valid = await form.IsSessionValidAsync(snapshot, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new SiteRefreshException($"{form.DisplayName} could not be asked whether the session still works.", ex);
        }
        switch (valid)
        {
            case true:
                return snapshot;
            case false:
                await SignedOutAsync(owner, site, accountId, ct);
                return null;
            default:
                throw new SiteRefreshException($"{form.DisplayName} did not say whether the session still works.");
        }
    }

    /// <summary>Best effort: the sign-out itself (session removed, grants revoked) already stands.</summary>
    private async Task DeleteProfileAsync(string site, string accountId, string profile)
    {
        try
        {
            if (!await manager.DiscardProfileAsync(profile))
                logger.LogWarning("Could not delete the browser profile of signed-out {Site} account {AccountId} yet.", site, accountId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogWarning("Could not delete the browser profile of signed-out {Site} account {AccountId}: {Error}",
                site, accountId, ex.GetType().Name);
        }
    }

    /// <summary>
    /// The account is signed out of the site's browser profile. Every site that shares that profile (its sign-in group,
    /// #439) is signed out of the account with it: their sessions and grants go too, since the profile they renew from
    /// is about to be deleted.
    /// </summary>
    private async Task SignedOutAsync(string owner, string site, string accountId, CancellationToken ct)
    {
        foreach (var member in manager.Paths.SitesSharingSignIn(site))
        {
            logger.LogWarning("The {Site} account {AccountId} is signed out; removing its session and ending its use by connected apps.", member, accountId);
            await store.RemoveAsync(owner, member, accountId, ct);
            await index.RemoveAsync(owner, member, accountId, ct);
            if (services.GetService<IGrantRevoker>() is { } revoker)
                await revoker.RevokeAccountAsync(owner, member, accountId, ct);
            else
                logger.LogWarning("No IGrantRevoker is registered; grants for {Site} account {AccountId} were not revoked.", member, accountId);
        }
    }

    private sealed record LastRefresh(DateTimeOffset At, Exception? Failure);
}

/// <summary>The site's <see cref="ISiteSignInDefinition.MergeSnapshot"/>, guarded: a merge that throws keeps the capture as it is.</summary>
internal static class SnapshotMerge
{
    public static string Merge(ISiteSignInDefinition definition, string? previous, string captured, ILogger logger)
    {
        if (previous is null) return captured;
        try
        {
            return definition.MergeSnapshot(previous, captured);
        }
        catch (Exception ex)
        {
            // The type only: a message could carry snapshot content.
            logger.LogWarning("Merging the stored {Site} session into the new capture failed ({Error}); storing the capture as it is.",
                definition.Slug, ex.GetType().Name);
            return captured;
        }
    }
}

/// <summary>Loads a site's refresh page in a profile and waits until it shows signed in or signed out.</summary>
internal static class SignInProbe
{
    public sealed record Outcome(SiteAccount? Account, bool SignedOut);

    public static async Task<Outcome> WaitForOutcomeAsync(ISiteSignInDefinition definition, IPage page, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await page.GoToAsync(definition.RefreshUrl.AbsoluteUri,
                new NavigationOptions { Timeout = (int)timeout.TotalMilliseconds, WaitUntil = [WaitUntilNavigation.DOMContentLoaded] });
        }
        catch (Exception ex) when (ex is NavigationException or TimeoutException)
        {
            // Judge by what the page shows below.
        }

        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await definition.TryGetSignedInAccountAsync(page, ct) is { } account) return new Outcome(account, false);
                if (await definition.IsSignedOutAsync(page)) return new Outcome(null, true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A navigation (e.g. the site's own redirect to its login page) replaced the page context.
            }
            await Task.Delay(500, ct);
        }
        return new Outcome(null, false);
    }
}
