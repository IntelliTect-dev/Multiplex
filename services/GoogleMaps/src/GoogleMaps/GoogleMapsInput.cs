using System.Globalization;

namespace Multiplex.Web.Services.GoogleMaps;

/// <summary>
/// The checks and readings of a caller's text inputs that every front end shares (the MCP tools and the PowerShell
/// commands, #473): each refusal is a <see cref="GoogleMapsInputException"/> made before anything is sent.
/// </summary>
public static class GoogleMapsInput
{
    public static GoogleMapsPoint? Near(double? latitude, double? longitude)
    {
        if (latitude is null != longitude is null) throw new GoogleMapsInputException("Give latitude and longitude together, or neither.");
        return latitude is { } lat && longitude is { } lng ? new GoogleMapsPoint(lat, lng) : null;
    }

    /// <summary>A stay from the tool's text dates, checked before anything is sent.</summary>
    public static GoogleMapsStay Stay(string? checkIn, string? checkOut)
    {
        var stay = new GoogleMapsStay(Date(checkIn, nameof(checkIn)), Date(checkOut, nameof(checkOut)));
        GoogleMapsRequests.RequireStay(stay);
        return stay;
    }

    private static DateOnly Date(string? text, string name) =>
        string.IsNullOrWhiteSpace(text)
            ? throw new GoogleMapsInputException(
                $"{name} is required (yyyy-MM-dd, such as 2027-02-05): Google Maps prices hotels, and so shows which have rooms, only for given dates.")
            : DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date
                : throw new GoogleMapsInputException($"{name} '{text}' is not a date: give it as yyyy-MM-dd, such as 2027-02-05.");

    /// <summary>A restaurant search's openAt: blank is no filter, "now" is now where the place is, else a local date and time.</summary>
    public static GoogleMapsOpenAt? OpenAt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (string.Equals(text.Trim(), "now", StringComparison.OrdinalIgnoreCase)) return new GoogleMapsOpenAt(null);
        string[] formats = ["yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm"];
        return DateTime.TryParseExact(text.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? new GoogleMapsOpenAt(at)
            : throw new GoogleMapsInputException(
                $"openAt '{text}' is not a local date and time: give the clock time where the restaurant is, with no time zone, such as 2027-02-05T19:00, or \"now\".");
    }

    public static DateTime? LocalTime(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string[] formats = ["yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm"];
        return DateTime.TryParseExact(text.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? at
            : throw new GoogleMapsInputException(
                $"{name} '{text}' is not a local date and time: give a local time with no time zone, such as 2026-12-07T09:00, the clock time where the trip {(name == "arriveBy" ? "ends" : "starts")}.");
    }
}
