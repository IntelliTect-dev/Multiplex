namespace Multiplex.Sites.Pushover;

/// <summary>A device on the Pushover account, as its dashboard lists it.</summary>
public sealed record PushoverDevice(string Name, string Status, string Client, string LastSeen);

/// <summary>
/// An application on the Pushover account. <see cref="PageUrl"/> shows its token, and its id is the token's first
/// characters: treat the address like part of the token, and never show it in a chat.
/// </summary>
public sealed record PushoverApplicationSummary(string Name, Uri PageUrl);

/// <summary>What the account's dashboard shows: its devices and applications.</summary>
public sealed record PushoverAccount(string Email, IReadOnlyList<PushoverDevice> Devices, IReadOnlyList<PushoverApplicationSummary> Applications);

/// <summary>
/// A new application. <see cref="Token"/> is its API token: a secret that lets anyone send in its name, so a caller that
/// shows results to others (a chat) leaves it out and points to <see cref="PageUrl"/> instead.
/// </summary>
public sealed record PushoverApplication(string Name, Uri PageUrl, string Token);

/// <summary>
/// A newly registered desktop device. <see cref="DesktopLoginUrl"/> is a one-time sign-in link: the browser that opens
/// it becomes that device, signed in to the account. Treat it like a password.
/// </summary>
public sealed record PushoverDeviceRegistration(string Name, Uri DesktopLoginUrl);

/// <summary>How a sign-in ended.</summary>
public abstract record PushoverSignInResult
{
    private PushoverSignInResult() { }

    /// <summary>Signed in. <see cref="Session"/> is what later calls replay; keep it like a password.</summary>
    public sealed record SignedIn(PushoverSession Session) : PushoverSignInResult;

    /// <summary>Pushover asks for the account's two-factor code: sign in again with it.</summary>
    public sealed record NeedsTwoFactorCode(string Message) : PushoverSignInResult;

    /// <summary>Pushover refused, in its own words when it gave any (never the values typed).</summary>
    public sealed record Failed(string Message) : PushoverSignInResult;
}
