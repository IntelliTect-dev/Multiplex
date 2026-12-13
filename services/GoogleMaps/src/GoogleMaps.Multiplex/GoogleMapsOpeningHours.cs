namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>Whether a place is open at a given time, from the opening hours in Google's search answer.</summary>
public static class GoogleMapsOpeningHours
{
    private const int MinutesPerDay = 24 * 60;

    /// <summary>
    /// Whether <paramref name="place"/> is open at <paramref name="localTime"/>, the clock time where it is; null when its
    /// hours are not known. The day's own date wins (Google lists the coming week, holidays included); past that week,
    /// the same weekday. An opening that runs past midnight counts on the next day too.
    /// </summary>
    public static bool? IsOpenAt(GoogleMapsPlace place, DateTime localTime)
    {
        if (place.OpeningDays is not { Count: > 0 } days) return null;
        var date = DateOnly.FromDateTime(localTime);
        var minute = localTime.Hour * 60 + localTime.Minute;
        var today = Day(days, date);
        var yesterday = Day(days, date.AddDays(-1));
        if (today is null && yesterday is null) return null;
        return (today?.Openings.Any(o => o.Open <= minute && minute < End(o)) ?? false)
               || (yesterday?.Openings.Any(o => minute < End(o) - MinutesPerDay) ?? false);
    }

    /// <summary>
    /// Whether <paramref name="place"/> is open now: the clock time in its own time zone, or Google's own text ("Open",
    /// "Closes soon", "Closed", "Opens soon") when the time zone or the hours are not known.
    /// </summary>
    public static bool? IsOpenNow(GoogleMapsPlace place, DateTimeOffset utcNow)
    {
        if (place.TimeZone is { Length: > 0 } zone && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var tz)
            && IsOpenAt(place, TimeZoneInfo.ConvertTime(utcNow, tz).DateTime) is { } open)
            return open;
        return place.OpenNow switch
        {
            { } s when s.StartsWith("Opens", StringComparison.Ordinal) => false,
            { } s when s.StartsWith("Closes", StringComparison.Ordinal) => true,
            { } s when s.StartsWith("Closed", StringComparison.Ordinal) => false,
            { } s when s.StartsWith("Open", StringComparison.Ordinal) => true,
            _ => null,
        };
    }

    /// <summary>Whether Google lists hours for <paramref name="date"/> itself, rather than only for its weekday.</summary>
    public static bool ListsDate(GoogleMapsPlace place, DateOnly date) => place.OpeningDays?.Any(d => d.Date == date) == true;

    private static GoogleMapsOpeningDay? Day(IReadOnlyList<GoogleMapsOpeningDay> days, DateOnly date) =>
        days.FirstOrDefault(d => d.Date == date) ?? days.FirstOrDefault(d => d.Weekday == Weekday(date));

    private static int Weekday(DateOnly date) => date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek;

    private static int End(GoogleMapsOpening o) => o.Close <= o.Open ? o.Close + MinutesPerDay : o.Close;
}
