using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using Multiplex.Sites.Delta;
using Multiplex.Sites.Delta.Booking;

namespace Multiplex.Web.Services.Delta;

/// <summary>The hand-off tool's answer (#516): what Delta will sell for a Google Flights link, and the link to finish with.</summary>
public static class DeltaHandoffAnswers
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public const string Finish =
        "Nothing was booked or paid; Delta's page started a shopping cart, as it does for anyone who opens the link. Open the link in your own browser, signed in to Delta, to choose seats and pay. " +
        "Seat maps, upgrades and the payment page come after Delta's trip summary.";

    public static async Task<string> PrepareAsync(IDeltaBookingPage page, string deltaLink, DeltaPageProfile profile, CancellationToken ct)
    {
        HandoffLink link;
        try
        {
            link = DeltaHandoff.Link(deltaLink);
        }
        catch (Exception e) when (e is ArgumentException or FormatException or OverflowException)
        {
            throw new McpException(e is ArgumentException ? e.Message : DeltaHandoff.NotALink);
        }
        try
        {
            var answer = await page.PrepareAsync(link, profile, ct).ConfigureAwait(false);
            using var offerDoc = JsonDocument.Parse(answer.Offer.Json);
            using var totalDoc = answer.Total is { } total ? TryParse(total.Json) : null;
            var offer = DeltaHandoff.Offer(offerDoc.RootElement, totalDoc?.RootElement);
            var price = offer.TotalDue ?? offer.Price;
            return JsonSerializer.Serialize(new
            {
                prepared = true,
                signed_in = answer.Offer.AsMember,
                trips = offer.Trips.Select(t => new
                {
                    origin = t.Origin,
                    destination = t.Destination,
                    departs = t.Departs,
                    arrives = t.Arrives,
                    flights = t.Flights.Select(f => new
                    {
                        flight = f.Flight,
                        operated_by = f.OperatedBy,
                        origin = f.Origin,
                        destination = f.Destination,
                        departs = f.Departs,
                        arrives = f.Arrives,
                        stops = f.Stops > 0 ? f.Stops : (int?)null,
                        booking_class = f.BookingClass,
                        brand = f.Brand,
                        aircraft = f.Aircraft,
                    }),
                }),
                fare_basis = offer.FareBasis,
                refundable = offer.Refundable,
                changeable = offer.Changeable,
                seats_left = offer.SeatsLeft,
                price = price is null ? null : new
                {
                    total = price.Amount,
                    currency = price.Currency,
                    base_fare = offer.BaseFare?.Amount,
                    taxes_and_fees = offer.Taxes?.Amount,
                    passengers = link.Passengers,
                },
                // Google's price is compared only where it is surely the same thing: one passenger, one currency.
                price_changed = price is not null && link.Passengers == 1 && price.Currency == link.Currency && price.Amount != link.Price
                    ? $"Google Flights showed {link.Price:0.00} {link.Currency}; Delta now asks {price.Amount:0.00} {price.Currency}."
                    : null,
                link = link.Address.AbsoluteUri,
                note = Finish,
            }, Json);
        }
        catch (DeltaPageException e)
        {
            throw new McpException(e.Message);
        }
        catch (DeltaHandoffException e)
        {
            throw new McpException(e.Message);
        }
        catch (JsonException)
        {
            throw new McpException("Delta's page got an answer for the link that was not in the expected shape; try a fresh link later.");
        }
    }

    private static JsonDocument? TryParse(string json)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
