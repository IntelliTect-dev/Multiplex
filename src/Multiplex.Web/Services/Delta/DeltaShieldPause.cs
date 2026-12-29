using System.Globalization;

namespace Multiplex.Web.Services.Delta;

/// <summary>
/// The server-wide pause after Delta's bot shield refuses its browser (#509, #512): for <see cref="CoolDown"/>, no Delta
/// page is opened, for a search or a trip. One per server, because Delta sees one browser.
/// </summary>
public sealed class DeltaShieldPause(TimeProvider clock)
{
    public static readonly TimeSpan CoolDown = TimeSpan.FromMinutes(30);

    private readonly Lock _gate = new();
    private DateTimeOffset? _until;

    /// <summary>When the pause ends, or null when there is none now.</summary>
    public DateTimeOffset? Until
    {
        get
        {
            lock (_gate) return _until is { } until && clock.GetUtcNow() < until ? until : null;
        }
    }

    /// <summary>Starts the pause now and returns when it ends.</summary>
    public DateTimeOffset Start()
    {
        lock (_gate) return (_until = clock.GetUtcNow() + CoolDown).Value;
    }

    /// <summary>The time, as messages show it: <c>HH:mm UTC</c>.</summary>
    public static string Utc(DateTimeOffset time) => time.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture) + " UTC";
}
