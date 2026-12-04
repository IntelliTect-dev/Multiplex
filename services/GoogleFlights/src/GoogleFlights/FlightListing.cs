namespace Multiplex.Sites.GoogleFlights;

/// <summary>A flight as listed: the option, and whether it is one of Google's best for its leg.</summary>
public sealed record ListedFlight(FlightOption Flight, bool Best);

/// <summary>
/// One leg's flights in the one order every front end lists them (#232), so the MCP tools and the PowerShell commands
/// never disagree about which flight comes first. Google's best come first. In Google's own order the rest follow by
/// fewest stops, then price, then departure time: Google ranks them by price alone, so slow cheap connections came
/// before pricier nonstops (owner's decision, #134). A sort asked for is kept as the page gives it.
/// </summary>
public sealed class FlightListing
{
    /// <summary>
    /// The most flights one AI answer lists (owner's decision, #134). Search pages carry every flight. Measured on live
    /// answers, a flight is about 0.8-1.1 KB of JSON, so SEA-DEN's 98 are about 105 KB (roughly 30k tokens), past an
    /// AI's limit for one tool answer; 30 are about 32 KB. The PowerShell commands list every flight.
    /// </summary>
    public const int MostInOneAnswer = 30;

    private FlightListing(FlightSearchResult result, IReadOnlyList<ListedFlight> flights, int totalFlights, bool inGooglesOrder)
    {
        Result = result;
        Flights = flights;
        TotalFlights = totalFlights;
        InGooglesOrder = inGooglesOrder;
    }

    /// <summary>Lists a leg's flights in order: all of them, or the first <paramref name="mostFlights"/>.</summary>
    /// <param name="mostFlights">The most to list (<see cref="MostInOneAnswer"/> for an AI answer); <c>null</c> lists every flight.</param>
    public static FlightListing Of(FlightSearchResult result, int? mostFlights = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        CheckMost(mostFlights);

        var inGooglesOrder = result.Request.Sort == FlightSort.Best;
        var others = inGooglesOrder
            ? result.OtherFlights.OrderBy(f => f.Stops).ThenBy(f => f.Price?.Amount ?? decimal.MaxValue).ThenBy(f => f.DepartsLocal)
            : result.OtherFlights.AsEnumerable();
        var all = result.BestFlights.Select(f => new ListedFlight(f, Best: true))
            .Concat(others.Select(f => new ListedFlight(f, Best: false)))
            .ToArray();
        return new FlightListing(result, mostFlights is { } most ? all.Take(most).ToArray() : all, all.Length, inGooglesOrder);
    }

    /// <summary>Refuses a cap that would list no flights; the operations call it before asking Google.</summary>
    internal static void CheckMost(int? mostFlights)
    {
        if (mostFlights is < 1)
            throw new ArgumentOutOfRangeException(nameof(mostFlights), mostFlights, "List at least one flight.");
    }

    /// <summary>The search answer the flights come from: its request, leg, link, and when Google answered.</summary>
    public FlightSearchResult Result { get; }

    /// <summary>The flights listed, in order.</summary>
    public IReadOnlyList<ListedFlight> Flights { get; }

    /// <summary>How many flights the leg has, listed or not.</summary>
    public int TotalFlights { get; }

    /// <summary>Whether the leg has flights beyond those listed.</summary>
    public bool HasMore => Flights.Count < TotalFlights;

    /// <summary>Whether this is the trip's last leg, so there is no further flight to choose.</summary>
    public bool IsLastLeg => Result.Leg == Result.Request.Legs.Count - 1;

    /// <summary>Whether the list is in Google's own order (no sort asked for), where the stops rule applies.</summary>
    public bool InGooglesOrder { get; }

    /// <summary>The order of the list, in words, e.g. for a note that not every flight is listed.</summary>
    public string Order => InGooglesOrder
        ? "Google's best, then the rest by fewest stops, price and departure time"
        : "in the order asked for";
}
