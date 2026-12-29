using System.Collections.Concurrent;
using Multiplex.Sites.Trakt;

namespace Multiplex.Web.Services.Trakt;

/// <summary>
/// The device sign-ins in progress, one per person and connect page: Trakt's device code is a secret this server keeps,
/// so the page shows only the code the person types at Trakt. Expired ones are dropped as new ones start.
/// </summary>
public sealed class TraktDeviceSignIns(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, TraktDeviceCode> _pending = new(StringComparer.Ordinal);

    public TraktDeviceCode? Get(string key) =>
        _pending.TryGetValue(key, out var code) && code.ExpiresAt > time.GetUtcNow() ? code : null;

    public void Set(string key, TraktDeviceCode code)
    {
        foreach (var stale in _pending.Where(p => p.Value.ExpiresAt <= time.GetUtcNow()).Select(p => p.Key).ToList())
            _pending.TryRemove(stale, out _);
        _pending[key] = code;
    }

    public void Remove(string key) => _pending.TryRemove(key, out _);
}

/// <summary>
/// Trakt's sign-in on the connect page (#426), with no browser and no password: Trakt's OAuth device flow. The first
/// press asks Trakt for a code and shows it; the person enters it at trakt.tv/activate and approves; the next press
/// finishes. The stored session is the access and refresh tokens Trakt issued to this server's API app.
/// </summary>
public sealed class TraktSignInDefinition(TraktClient client, TraktDeviceSignIns pending, IHttpContextAccessor http, TimeProvider time) : ISiteFormSignIn
{
    public string Slug => TraktServiceRegistration.Slug;

    public string DisplayName => "Trakt";

    public Uri RefreshUrl => new("https://trakt.tv/");

    public string? SignInHint =>
        "Press Sign in to Trakt to get a code. Enter it at https://trakt.tv/activate on any device, approve Multiplex, then press Sign in to Trakt again here. Your Trakt password never passes through this server.";

    /// <summary>No fields: the device flow asks for nothing here.</summary>
    public IReadOnlyList<SiteFormField> Fields { get; } = [];

    public async Task<SiteFormSignInResult> SignInAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct)
    {
        if (!client.IsConfigured)
            return new SiteFormSignInResult.Failed("Trakt is not set up on this server yet: its owner must register a Trakt API app and add its client ID.");
        var key = Key();
        try
        {
            if (pending.Get(key) is not { } code)
            {
                code = await client.RequestDeviceCodeAsync(ct).ConfigureAwait(false);
                pending.Set(key, code);
                return Ask(code, null);
            }

            switch (await client.PollDeviceAsync(code.DeviceCode, ct).ConfigureAwait(false))
            {
                case TraktDevicePoll.Approved approved:
                    pending.Remove(key);
                    var s = approved.Session;
                    return new SiteFormSignInResult.SignedIn(
                        new SiteAccount(Slug, s.AccountId, [], string.IsNullOrWhiteSpace(s.Name) ? s.Username : $"{s.Name} ({s.Username})"),
                        s.ToJson());
                case TraktDevicePoll.Ended ended:
                    pending.Remove(key);
                    return new SiteFormSignInResult.Failed(ended.Message + " Press Sign in to Trakt for a new code.");
                default:
                    return Ask(code, "Trakt has not been approved yet.");
            }
        }
        catch (TraktException e)
        {
            return new SiteFormSignInResult.Failed(e.Message);
        }
    }

    private SiteFormSignInResult Ask(TraktDeviceCode code, string? first) =>
        new SiteFormSignInResult.NeedsMore([],
            (first is null ? "" : first + " ") +
            $"Open {code.VerificationUrl} on any device, enter the code {code.UserCode}, and approve Multiplex. Then press Sign in to Trakt here. The code works for {Math.Max(1, (int)Math.Round((code.ExpiresAt - time.GetUtcNow()).TotalMinutes))} minutes.");

    /// <summary>One device sign-in per person and connect page (its <c>p</c>), so two people never share a code.</summary>
    private string Key()
    {
        var context = http.HttpContext;
        var owner = context?.User.FindFirst(SiteClaims.Owner)?.Value ?? "";
        var page = context?.Request.Query["p"].ToString() ?? "";
        return $"{owner}|{page}";
    }

    /// <summary>
    /// True when the session works, false when Trakt refuses it, null when it cannot tell. An access token past its
    /// expiry is null, not false: the next tool call renews it with the refresh token, so the connection must stay.
    /// </summary>
    public async Task<bool?> IsSessionValidAsync(string snapshotJson, CancellationToken ct)
    {
        if (TraktSession.FromJson(snapshotJson) is not { } session) return null;
        if (session.ExpiresWithin(TimeSpan.Zero, time.GetUtcNow())) return null;
        // One of the person's PCs made it with its own Trakt app: a refusal here would not mean that it has ended (#550).
        if (!client.Owns(session)) return null;
        try
        {
            await client.GetAccountAsync(session, ct).ConfigureAwait(false);
            return true;
        }
        catch (TraktException e) when (e.Kind == TraktFailureKind.SignedOut)
        {
            return false;
        }
        catch (TraktException)
        {
            return null;
        }
    }
}
