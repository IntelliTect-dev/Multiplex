using System.ComponentModel;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using Multiplex.Sites.Delta;
using Multiplex.Sites.Delta.Shop;
using Docs = Multiplex.Sites.Delta.DeltaDocs;

namespace Multiplex.Web.Services.Delta;

/// <summary>
/// The flight search both Delta connectors share (#496): the arguments read, Delta's page asked (<see cref="IDeltaSearchPage"/>),
/// and Delta's answer shaped for the tool caller. The Delta connector searches as a guest; the Delta SkyMiles connector
/// searches in the person's saved browser profile, so a page still signed in prices as the member.
/// </summary>
public static class DeltaSearch
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>The search for the tool's arguments; a bad one is refused before any browser opens.</summary>
    public static FlightSearch Build(SearchLegInput[]? flights, bool miles, int adults, string brand, bool basic, bool refundable,
        bool nonstop, int page)
    {
        if (flights is not { Length: > 0 } || flights.Any(f => f is null))
            throw new McpException("Give at least one flight, each with origin, destination and date.");
        var legs = flights.Select((f, i) => new SearchLeg(f.Origin, f.Destination,
            DateOnly.TryParseExact(f.Date?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? d
                : throw new McpException($"Flight {i + 1}: the date must be yyyy-MM-dd."))).ToList();
        var search = new FlightSearch(legs, miles ? PriceIn.Miles : PriceIn.Cash, adults, brand, basic, refundable, nonstop, Page: page);
        try
        {
            DeltaShop.Validate(search);
        }
        catch (DeltaValidationException e)
        {
            throw new McpException(e.Message + " Nothing was sent to Delta.");
        }
        return search;
    }

    /// <summary>Delta shows upgrade-certificate offers only to a signed-in member: a guest answer says None (#509).</summary>
    internal const string GuestNote =
        "Priced as a guest: upgrade-certificate (GUC/RUC) status needs a Delta sign-in, so every certificate here reads " +
        "None, even where a signed-in member would see an offer. Use the Delta SkyMiles connector, signed in, to check them.";

    public static Task<string> FlightsAsync(IDeltaSearchPage page, FlightSearch search, DeltaPageProfile? profile, CancellationToken ct) =>
        RunAsync(page, search, DeltaPageView.Search, profile, (root, member) =>
        {
            var r = DeltaShop.ParseSearch(root, search);
            // The results page's Nonstop filter works on the answer it has: keep the nonstop itineraries.
            var itineraries = search.NonstopOnly ? r.Itineraries.Where(i => i.Trips.All(t => t.Stops == 0)) : r.Itineraries;
            return new
            {
                priced_as = PricedAs(member),
                note = member ? null : GuestNote,
                trip = r.Kind,
                priced_in = r.PriceIn,
                page = r.Page,
                itineraries = itineraries.Select(i => new
                {
                    trips = i.Trips.Select(t => new
                    {
                        origin = t.Origin,
                        destination = t.Destination,
                        departs = t.Departs,
                        arrives = t.Arrives,
                        stops = t.Stops,
                        duration_minutes = t.DurationMinutes,
                        flights = t.Legs.Select(l => new
                        {
                            flight = l.Airline + l.FlightNumber,
                            operated_by = l.OperatedBy,
                            origin = l.Origin,
                            destination = l.Destination,
                            departs = l.Departs,
                            arrives = l.Arrives,
                            aircraft = l.Aircraft,
                            duration_minutes = l.DurationMinutes,
                        }),
                    }),
                    upgrade_certificates = i.UpgradeCertificates.Select(Certificate),
                    fares = i.Fares.Select(f => new
                    {
                        brand = f.Brand,
                        brand_name = DeltaShop.BrandNames.TryGetValue(f.Brand, out var n) ? n : null,
                        fare_tier = f.Tier,
                        price = f.Price.ToString(),
                        cash = f.Price.Cash,
                        currency = f.Price.Currency,
                        miles = f.Price.Miles,
                        before_discount = f.PriceBeforeDiscount?.ToString(),
                        refundable = f.Refundable,
                        sold_out = f.SoldOut ? true : (bool?)null,
                        seats_left = f.SeatsLeft,
                        fare_classes = f.FareClasses,
                        upgrade_certificates_by_flight = f.LegUpgradeCertificates.Select(Certificate),
                    }),
                }),
            };
        }, ct);

    public static Task<string> CalendarAsync(IDeltaSearchPage page, FlightSearch search, DeltaPageProfile? profile, CancellationToken ct) =>
        RunAsync(page, search, DeltaPageView.PriceCalendar, profile, (root, member) => new
        {
            priced_as = PricedAs(member),
            days = DeltaShop.ParseCalendar(root).Select(d => new
            {
                date = d.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                price = d.Price?.ToString(),
                miles = d.Price?.Miles,
                cash = d.Price?.Cash,
                available = d.Available,
                stops = d.Stops,
                lowest = d.Lowest ? true : (bool?)null,
            }),
        }, ct);

    public static Task<string> FlexibleDatesAsync(IDeltaSearchPage page, FlightSearch search, DeltaPageProfile? profile, CancellationToken ct) =>
        RunAsync(page, search, DeltaPageView.FlexibleDates, profile, (root, member) => new
        {
            priced_as = PricedAs(member),
            fares = DeltaShop.ParseFlexibleDates(root).Select(c => new
            {
                departs = c.Departs.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                returns = c.Returns?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                price = c.Price?.ToString(),
                miles = c.Price?.Miles,
                cash = c.Price?.Cash,
                available = c.Available,
                lowest = c.Lowest ? true : (bool?)null,
            }),
        }, ct);

    private static string PricedAs(bool member) => member ? "member" : "guest";

    private static object Certificate(UpgradeCertificate c) => new { status = c.Status, code = c.Code.Length > 0 ? c.Code : null, brand = c.Brand, fare_tier = c.Tier };

    private static async Task<string> RunAsync(IDeltaSearchPage page, FlightSearch search, DeltaPageView view, DeltaPageProfile? profile,
        Func<JsonElement, bool, object> shape, CancellationToken ct)
    {
        try
        {
            // Refuses what Delta's form cannot take (multi-city, a later page) before any browser opens.
            DeltaFormPlan.For(search, view);
            var answer = await page.ReadAsync(search, view, profile, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(answer.Json);
            return JsonSerializer.Serialize(shape(doc.RootElement, answer.AsMember), Json);
        }
        catch (DeltaPageException e)
        {
            throw new McpException(e.Message);
        }
        catch (JsonException)
        {
            throw new McpException("Delta's page got an answer that was not in the expected shape; try again later.");
        }
        catch (Exception e) when (DeltaFailure.From(e) is { } failure)
        {
            throw new McpException(failure.Message);
        }
    }
}

/// <summary>One flight of a search, as a tool caller sends it.</summary>
public sealed class SearchLegInput
{
    [Description(Docs.SearchOrigin)]
    [JsonPropertyName("origin")]
    public string Origin { get; set; } = "";

    [Description(Docs.SearchDestination)]
    [JsonPropertyName("destination")]
    public string Destination { get; set; } = "";

    [Description(Docs.SearchDate)]
    [JsonPropertyName("date")]
    public string Date { get; set; } = "";
}

/// <summary>Stands in for <see cref="DeltaSearchPage"/> on a host that runs no site browsers.</summary>
internal sealed class NoDeltaSearchPage : IDeltaSearchPage
{
    public Task<DeltaPageAnswer> ReadAsync(FlightSearch search, DeltaPageView view, DeltaPageProfile? profile, CancellationToken ct) =>
        throw new DeltaPageException("This server runs no browser, so it cannot search Delta.");
}
