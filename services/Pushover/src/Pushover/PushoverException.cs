namespace Multiplex.Sites.Pushover;

/// <summary>Why a Pushover call failed, so each front end can say it in its own way.</summary>
public enum PushoverFailureKind
{
    /// <summary>The caller's input was refused before anything was sent (e.g. terms not accepted, a bad name).</summary>
    InvalidArgument,

    /// <summary>The session no longer works: sign in again.</summary>
    SignedOut,

    /// <summary>Pushover refused the request and said why (e.g. a device name already taken).</summary>
    Refused,

    /// <summary>The account's e-mail address is not verified, so Pushover will not create applications.</summary>
    EmailNotVerified,

    /// <summary>Pushover refused or rate-limited the request (403, 429, 503), or the host's request caps stopped it.</summary>
    Blocked,

    /// <summary>Pushover answered with something this client does not understand (its pages may have changed).</summary>
    Unexpected,
}

/// <summary>A Pushover call that failed. The message never holds a password, token, key or cookie.</summary>
public sealed class PushoverException(PushoverFailureKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public PushoverFailureKind Kind { get; } = kind;
}
