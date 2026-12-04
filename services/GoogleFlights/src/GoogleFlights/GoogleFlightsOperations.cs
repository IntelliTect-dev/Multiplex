namespace Multiplex.Sites.GoogleFlights;

/// <summary>
/// What every front end does with Google Flights, done once (#232): the MCP tools and the PowerShell commands call these
/// and only map their arguments in and the result out. A leg's flights come back as a <see cref="FlightListing"/>, in
/// the one order every front end lists them. It holds no state of its own, so making one per call costs nothing.
/// </summary>
public sealed class GoogleFlightsOperations(GoogleFlightsClient client)
{
    /// <summary>A one-way or round-trip search's first leg, listed in order.</summary>
    /// <param name="mostFlights">The most to list (<see cref="FlightListing.MostInOneAnswer"/> for an AI answer); <c>null</c> lists every flight.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mostFlights"/> is below 1; nothing is sent.</exception>
    public async Task<FlightListing> SearchFlightsAsync(
        FlightSearchRequest request, bool verify = false, int? mostFlights = null, CancellationToken ct = default)
    {
        FlightListing.CheckMost(mostFlights);
        return FlightListing.Of(await client.SearchAsync(request, verify, ct).ConfigureAwait(false), mostFlights);
    }

    /// <summary>A round trip's return flights after its outbound is chosen, listed in order.</summary>
    /// <param name="mostFlights">The most to list (<see cref="FlightListing.MostInOneAnswer"/> for an AI answer); <c>null</c> lists every flight.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mostFlights"/> is below 1; nothing is sent.</exception>
    public async Task<FlightListing> GetReturnFlightsAsync(
        FlightSelection selection, bool verify = false, int? mostFlights = null, CancellationToken ct = default)
    {
        FlightListing.CheckMost(mostFlights);
        return FlightListing.Of(await client.GetReturnFlightsAsync(selection, verify, ct).ConfigureAwait(false), mostFlights);
    }
}
