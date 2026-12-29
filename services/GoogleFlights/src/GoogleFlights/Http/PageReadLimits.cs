using System.Text.Json;

namespace Multiplex.Sites.GoogleFlights.Http;

/// <summary>
/// The limits on browser reads of Google's page (#469): at most one per interval, and none for hours after Google turns
/// one away. They are kept in a file when one is named, because Google judges the network, not the process: a server
/// restarted during a pause must not open the page at once. They never touch search's own cool-down.
/// </summary>
internal sealed class PageReadLimits
{
    private sealed record State(DateTimeOffset PausedUntil, int RefusalsInARow, DateTimeOffset NextReadAt);

    private readonly Lock _lock = new();
    private readonly RefusalGate _gate;
    private readonly TimeProvider _time;
    private readonly string? _file;
    private DateTimeOffset _nextReadAt = DateTimeOffset.MinValue;

    public PageReadLimits(GoogleFlightsClientOptions options, TimeProvider time)
    {
        _time = time;
        _file = options.CalendarLimitsFile;
        Interval = options.CalendarPageInterval;
        _gate = new RefusalGate(options.CalendarRefusalCooldown, options.MaxCalendarRefusalCooldown, time);
        if (Load() is not { } saved)
        {
            // A file that cannot be read may hold a pause: wait one interval rather than open the page at once.
            if (_file is not null && File.Exists(_file))
                _nextReadAt = time.GetUtcNow() + Interval;
            return;
        }
        // A damaged time must not stop the views for good.
        var now = time.GetUtcNow();
        _gate.Restore(Earlier(saved.PausedUntil, now + options.MaxCalendarRefusalCooldown), saved.RefusalsInARow);
        _nextReadAt = Earlier(saved.NextReadAt, now + Interval);
    }

    public TimeSpan Interval { get; }

    /// <summary>When the pause after a refusal ends, or null when there is none.</summary>
    public DateTimeOffset? PausedUntil => _gate.CoolingDownUntil;

    /// <summary>When the next read may be made, or null when it may be made now.</summary>
    public DateTimeOffset? HeldUntil
    {
        get
        {
            lock (_lock)
            {
                var next = PausedUntil is { } paused && paused > _nextReadAt ? paused : _nextReadAt;
                return _time.GetUtcNow() < next ? next : null;
            }
        }
    }

    /// <summary>Takes the one read of this interval; false when it is held. Checked and taken together.</summary>
    public bool TryTake()
    {
        lock (_lock)
        {
            if (HeldUntil is not null)
                return false;
            _nextReadAt = _time.GetUtcNow() + Interval;
            Save();
            return true;
        }
    }

    public void Refused()
    {
        lock (_lock)
        {
            _gate.Refused();
            Save();
        }
    }

    public void Answered()
    {
        lock (_lock)
        {
            _gate.Answered();
            Save();
        }
    }

    private static DateTimeOffset Earlier(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    private State? Load()
    {
        try
        {
            return _file is not null && File.Exists(_file) ? JsonSerializer.Deserialize<State>(File.ReadAllText(_file)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void Save()
    {
        if (_file is null)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_file))!);
            var (until, inARow) = _gate.Snapshot();
            var fresh = _file + ".new";
            File.WriteAllText(fresh, JsonSerializer.Serialize(new State(until, inARow, _nextReadAt)));
            File.Move(fresh, _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The limits still hold in this process; only a restart would forget them.
        }
    }
}
