namespace Multiplex.Sites.Delta.Shop;

/// <summary>How a search prices fares: in cash, or in SkyMiles (award fares, with taxes in cash).</summary>
public enum PriceIn
{
    Cash,
    Miles,
}

/// <summary>One flight of a search: from, to and the day it leaves (local to the origin).</summary>
/// <param name="Origin">A three-letter airport code, such as SEA.</param>
/// <param name="Destination">A three-letter airport code, such as ICN.</param>
public sealed record SearchLeg(string Origin, string Destination, DateOnly Date);

/// <summary>
/// A Delta flight search. One leg is one way; two legs where the second returns to the first's origin are a round
/// trip; anything else is multi-city. Basic Economy and refundable-only are off by default, as the owner asked.
/// </summary>
/// <param name="Adults">1 to 9 adults.</param>
/// <param name="Brand">The cabin brand to sort by and price first: MAIN, DCP (Comfort), FIRST, DPPS (Premium Select)
/// or D1 (Delta One). MAIN by default.</param>
/// <param name="IncludeBasic">Show Basic Economy fares too. Off by default.</param>
/// <param name="RefundableOnly">Only refundable fares. Off by default.</param>
/// <param name="NonstopOnly">Only nonstop flights.</param>
/// <param name="ShowUpgradeCertificates">Ask Delta which flights take Global or Regional Upgrade Certificates. On by default.</param>
/// <param name="Page">The page of results, from 1.</param>
public sealed record FlightSearch(
    IReadOnlyList<SearchLeg> Legs,
    PriceIn PriceIn = PriceIn.Cash,
    int Adults = 1,
    string Brand = "MAIN",
    bool IncludeBasic = false,
    bool RefundableOnly = false,
    bool NonstopOnly = false,
    bool ShowUpgradeCertificates = true,
    int Page = 1)
{
    /// <summary>One way, round trip or multi-city, from the legs.</summary>
    public TripKind Kind => Legs.Count switch
    {
        1 => TripKind.OneWay,
        2 when string.Equals(Legs[1].Destination?.Trim(), Legs[0].Origin?.Trim(), StringComparison.OrdinalIgnoreCase)
               && string.Equals(Legs[1].Origin?.Trim(), Legs[0].Destination?.Trim(), StringComparison.OrdinalIgnoreCase) => TripKind.RoundTrip,
        _ => TripKind.MultiCity,
    };
}

/// <summary>The shape of a trip.</summary>
public enum TripKind
{
    OneWay,
    RoundTrip,
    MultiCity,
}

/// <summary>What Delta says about using an upgrade certificate on a trip or a flight leg.</summary>
public enum UpgradeCertificateStatus
{
    /// <summary>Delta sent no status.</summary>
    None,

    /// <summary>Available with a Regional or a Global Upgrade Certificate (Delta's UCF).</summary>
    RegionalOrGlobal,

    /// <summary>Available with a Global Upgrade Certificate only (UCFNO).</summary>
    GlobalOnly,

    /// <summary>The dominant leg can be upgraded with a Global Upgrade Certificate (UCFNOCX).</summary>
    GlobalDominantLeg,

    /// <summary>The dominant leg cannot be upgraded with a Global Upgrade Certificate (UCFNONDOM).</summary>
    NotOnDominantLeg,

    /// <summary>Not available (UCNO).</summary>
    NotAvailable,

    /// <summary>Unknown: a partner airline operates the flight (UCOA).</summary>
    UnknownPartner,

    /// <summary>A code this client does not know; see the raw code.</summary>
    Other,
}

/// <summary>An upgrade-certificate status with Delta's own code.</summary>
public sealed record UpgradeCertificate(UpgradeCertificateStatus Status, string Code, string? Brand = null)
{
    /// <summary>Delta's fare tier of <see cref="Brand"/>, "Classic" or "Extra", when Delta names one.</summary>
    public string? Tier { get; init; }
}

/// <summary>A price in cash, miles, or miles plus cash (an award fare's taxes).</summary>
/// <param name="Cash">The cash part, in <paramref name="Currency"/>; for an award fare, the taxes and fees.</param>
/// <param name="Miles">The miles part, for an award fare.</param>
public sealed record Price(decimal? Cash, string? Currency, long? Miles)
{
    public override string ToString() =>
        Miles is { } m
            ? $"{m:N0} miles" + (Cash is { } c and > 0 ? $" + {c:0.00} {Currency}" : "")
            : Cash is { } cash ? $"{cash:0.00} {Currency}" : "";
}

/// <summary>One flight leg of an itinerary.</summary>
/// <param name="Airline">The marketing airline code, such as DL.</param>
/// <param name="OperatedBy">The operating airline, when it differs from <paramref name="Airline"/>.</param>
public sealed record FlightLegInfo(
    string Airline,
    string FlightNumber,
    string Origin,
    string Destination,
    string Departs,
    string Arrives,
    string? Aircraft,
    string? OperatedBy,
    int? DurationMinutes);

/// <summary>One direction of an itinerary (for a round trip, the outbound or the return).</summary>
public sealed record ItineraryTrip(
    string Origin,
    string Destination,
    string Departs,
    string Arrives,
    int Stops,
    int? DurationMinutes,
    IReadOnlyList<FlightLegInfo> Legs);

/// <summary>A fare for an itinerary in one cabin brand.</summary>
/// <param name="OfferId">Delta's id for this fare: the one a booking step selects.</param>
/// <param name="Brand">The brand id, such as MAIN, DCP, FIRST, DPPS or D1, as the search's brand input names it: Delta's
/// tier ids (CMAIN, EMAIN, CD1) read as their brand, with the tier in <paramref name="Tier"/>. Other ids are kept.</param>
/// <param name="Tier">Delta's fare tier of the brand, "Classic" or "Extra", when Delta names one.</param>
/// <param name="FareClasses">The booking class of each leg, in leg order.</param>
/// <param name="SeatsLeft">Seats left at this fare, when Delta says.</param>
/// <param name="LegUpgradeCertificates">Per leg, in leg order: what Delta says about upgrade certificates.</param>
public sealed record FareOffer(
    string OfferId,
    string Brand,
    Price Price,
    Price? PriceBeforeDiscount,
    bool Refundable,
    bool SoldOut,
    int? SeatsLeft,
    IReadOnlyList<string> FareClasses,
    IReadOnlyList<UpgradeCertificate> LegUpgradeCertificates,
    string? Tier = null);

/// <summary>One itinerary with its fares in each brand Delta offers for it.</summary>
/// <param name="UpgradeCertificates">Trip-level upgrade-certificate status, per brand.</param>
public sealed record ItineraryOption(
    IReadOnlyList<ItineraryTrip> Trips,
    IReadOnlyList<FareOffer> Fares,
    IReadOnlyList<UpgradeCertificate> UpgradeCertificates);

/// <summary>A page of search results.</summary>
/// <param name="ResponseId">Delta's id for this search: later steps (select, book) name it.</param>
public sealed record FlightSearchResult(
    string? ResponseId,
    TripKind Kind,
    PriceIn PriceIn,
    int Page,
    IReadOnlyList<ItineraryOption> Itineraries);

/// <summary>The lowest fare on one day of the price calendar.</summary>
public sealed record CalendarDay(DateOnly Date, Price? Price, bool Available, int? Stops, bool Lowest);

/// <summary>A cell of the flexible-dates grid: an outbound and return date pair and its lowest fare.</summary>
public sealed record FlexibleDateFare(DateOnly Departs, DateOnly? Returns, Price? Price, bool Available, bool Lowest);
