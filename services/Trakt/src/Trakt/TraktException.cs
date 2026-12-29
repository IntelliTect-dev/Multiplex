namespace Multiplex.Sites.Trakt;

/// <summary>Why a Trakt call failed, so each front end can say it in its own way.</summary>
public enum TraktFailureKind
{
    /// <summary>The caller's input was refused before anything was sent (an unknown type, list or genre).</summary>
    InvalidArgument,

    /// <summary>The server has no Trakt API app (client ID) configured.</summary>
    NotConfigured,

    /// <summary>The session no longer works and cannot be renewed: sign in again.</summary>
    SignedOut,

    /// <summary>The session belongs to another Trakt API app, so this one must not renew it. The session itself may be fine.</summary>
    OtherApp,

    /// <summary>Trakt has nothing at that address (an unknown title, list or user).</summary>
    NotFound,

    /// <summary>Trakt refused or rate-limited the request (403, 420, 429, 503), or the host's request caps stopped it.</summary>
    Blocked,

    /// <summary>Trakt answered with something this client does not understand.</summary>
    Unexpected,
}

/// <summary>A Trakt call that failed. The message never holds a token or the client secret.</summary>
public sealed class TraktException(TraktFailureKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public TraktFailureKind Kind { get; } = kind;
}
