using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Multiplex.Sites.WhatsApp;
using PuppeteerSharp;

namespace Multiplex.Web.Services.WhatsApp;

/// <summary>
/// WhatsApp Web's own page with its QR code in the mirrored live browser (approved by the owner for this service on
/// 2027-01-02). The browser profile itself is the sign-in, one of the account's linked devices; nothing of it is copied out.
/// </summary>
public sealed class WhatsAppSignInDefinition : ISiteSignInDefinition
{
    private static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long a new link may take to copy the chats before the browser closes; the rest arrives when it opens again.</summary>
    internal TimeSpan SyncTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public string Slug => WhatsAppServiceRegistration.Slug;

    public string DisplayName => WhatsAppServiceRegistration.DisplayName;

    public Uri SignInStartUrl { get; } = new(WhatsAppPage.Origin + "/");

    public Uri RefreshUrl => SignInStartUrl;

    public string? SignInHint =>
        "On your phone, open WhatsApp, Settings, Linked devices, Link a device, and scan the code. If this page is on that same phone, "
        + "choose Log in with phone number instead. This server then shows in Linked devices, where you can log it out.";

    public IReadOnlyCollection<string> AllowedNavigationHosts { get; } = ["web.whatsapp.com"];

    public async Task<SiteAccount?> TryGetSignedInAccountAsync(IPage page, CancellationToken ct) =>
        await StateAsync(page, ct).ConfigureAwait(false) is { SignedIn: true, Phone: { } phone }
            ? new SiteAccount(Slug, AccountIdOf(phone), [], phone)
            : null;

    public async Task<bool> IsSignedOutAsync(IPage page) =>
        await StateAsync(page, CancellationToken.None).ConfigureAwait(false) is { SignedOut: true, SignedIn: false };

    public async Task<string> CaptureSnapshotAsync(IPage page, CancellationToken ct)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            var state = await StateAsync(page, ct).ConfigureAwait(false);
            if (state is { Ready: true, Phone: not null } || TimeProvider.System.GetElapsedTime(started) >= SyncTimeout)
            {
                return state is { SignedIn: true, Phone: { } phone }
                    ? JsonSerializer.Serialize(new { account = AccountIdOf(phone) })
                    : throw new InvalidOperationException("WhatsApp Web no longer shows a signed-in account.");
            }
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The account in folder names, grants and logs: made from the phone number, and never the number itself.</summary>
    public static string AccountIdOf(string phone) =>
        "wa-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(phone)))[..16];

    /// <summary>Whether a page shows this account, and not another one that was linked in its place.</summary>
    public static bool IsAccount(WhatsAppState state, string accountId) => state.Phone is { } phone && AccountIdOf(phone) == accountId;

    /// <summary>What the page shows, or null while it is still loading.</summary>
    private static async Task<WhatsAppState?> StateAsync(IPage page, CancellationToken ct)
    {
        try
        {
            return await new WhatsAppClient(new WhatsAppPage(page)).GetStateAsync(ct).WaitAsync(PageTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SiteException or TimeoutException)
        {
            return null;
        }
    }
}
