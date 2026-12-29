namespace TripIt.Auth;

/// <summary>
/// Cookie + CSRF pair representing an authenticated TripIt session.
/// </summary>
public sealed record SessionCredentials(string Cookie, string CsrfToken);

/// <summary>
/// Persists and retrieves <see cref="SessionCredentials"/> on the local machine.
/// Implementations: <c>UserSecretsSessionStore</c>, <c>DpapiSessionStore</c>, <c>BitwardenSessionStore</c> (shared by every machine and the server).
/// </summary>
public interface ISessionStore
{
    /// <summary>Human-readable description of where credentials are stored.</summary>
    string Description { get; }

    /// <summary>Attempts to load saved credentials. Returns false if none are present.</summary>
    bool TryLoad(out SessionCredentials credentials);

    /// <summary>
    /// Loads the whole snapshot, browser headers included. A store that keeps only the cookie and CSRF token uses
    /// <see cref="TryLoad"/>.
    /// </summary>
    bool TryLoadSession(out TripItSession session)
    {
        session = TripItSession.Empty;
        if (!TryLoad(out var credentials)) return false;
        session = new TripItSession(credentials.Cookie, credentials.CsrfToken, source: Description);
        return true;
    }

    /// <summary>Persists credentials, overwriting any existing entry.</summary>
    void Save(SessionCredentials credentials);

    /// <summary>Removes any stored credentials.</summary>
    void Clear();
}
