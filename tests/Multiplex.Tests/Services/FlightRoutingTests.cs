using System.ComponentModel;
using System.Reflection;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using Multiplex.Web.Services.Delta;
using Multiplex.Web.Services.GoogleFlights;
using Multiplex.Web.Services.TripIt;

namespace Multiplex.Tests.Services;

/// <summary>
/// The owner's rules for which connector answers a flight question (#492), as an assistant reads them: in the tool
/// descriptions of Google Flights, Delta and TripIt.
/// </summary>
public sealed partial class FlightRoutingTests
{
    private static readonly Dictionary<string, string> Tools = new[]
        {
            typeof(GoogleFlightsTools), typeof(DeltaTools), typeof(DeltaSkyMilesTools), typeof(TripItReadTools), typeof(TripItWriteTools),
        }
        .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
        .Where(method => method.GetCustomAttribute<McpServerToolAttribute>() is not null)
        .ToDictionary(
            method => method.GetCustomAttribute<McpServerToolAttribute>()!.Name!,
            method => method.GetCustomAttribute<DescriptionAttribute>()!.Description);

    [Theory]
    // Cash and comparing airlines: Google Flights. Miles, awards, certificates and Delta alone: Delta.
    [InlineData("search_flights", "cash fares and to compare airlines", "delta_skymiles_search_flights")]
    [InlineData("delta_skymiles_search_flights", "miles, award seats, upgrade certificates (GUC or RUC)", "search_flights")]
    [InlineData("search_flights", "or else the Delta connector's", "delta_search_flights")]
    [InlineData("delta_search_flights", "prices in miles, award seats and searches of Delta alone", "search_flights")]
    [InlineData("delta_search_flights", "certificate status reads None", "Delta SkyMiles connector")]
    // Flexible dates: Google first when it is available, else Delta.
    [InlineData("get_date_grid", "When this view is not available", "delta_skymiles_flexible_dates")]
    [InlineData("get_price_graph", "When this view is not available", "delta_skymiles_price_calendar")]
    [InlineData("delta_skymiles_flexible_dates", "first when it is connected and they are available", "get_date_grid")]
    [InlineData("delta_skymiles_price_calendar", "first when it is connected and they are available", "get_price_graph")]
    [InlineData("get_date_grid", "or else the Delta connector's", "delta_flexible_dates")]
    [InlineData("get_price_graph", "or else the Delta connector's", "delta_price_calendar")]
    [InlineData("delta_flexible_dates", "first when it is connected and they are available", "get_date_grid")]
    [InlineData("delta_price_calendar", "first when it is connected and they are available", "get_price_graph")]
    // Booking: a Delta flight on Delta, the others through the link.
    [InlineData("get_booking_options", "A Delta flight is bought from Delta itself", "delta.com")]
    [InlineData("get_booking_options", "every other airline's flight is bought through the link", "delta.com")]
    [InlineData("delta_skymiles_search_flights", "A Delta flight is bought from Delta itself", "delta.com")]
    [InlineData("delta_search_flights", "A Delta flight is bought from Delta itself", "delta.com")]
    // Flight status: TripIt for the person's own trips, Delta for any other Delta flight.
    [InlineData("tripit_get_upcoming_itinerary", "status of a flight on the person's own trips", "Use it first for")]
    [InlineData("tripit_lookup_flight", "any other Delta flight, ask Delta", "tripit_get_upcoming_itinerary")]
    [InlineData("tripit_search_trips", "does not search confirmation numbers", "tripit_get_upcoming_itinerary")]
    // A trip by confirmation number: both, Delta wins, differences are told.
    [InlineData("tripit_get_upcoming_itinerary", "every difference", "delta_find_trip")]
    [InlineData("tripit_get_trip", "every difference", "delta_find_trip")]
    [InlineData("delta_find_trip", "every difference", "tripit_get_upcoming_itinerary")]
    [InlineData("tripit_get_upcoming_itinerary", "For a Delta itinerary Delta's details win", "delta_find_trip")]
    [InlineData("tripit_get_trip", "For a Delta itinerary Delta's details win", "delta_find_trip")]
    [InlineData("delta_find_trip", "For a Delta itinerary Delta's details win", "tripit_get_upcoming_itinerary")]
    public void A_description_states_its_rule_and_names_where_else_to_go(string tool, string rule, string other)
    {
        Assert.Contains(rule, Tools[tool], StringComparison.Ordinal);
        Assert.Contains(other, Tools[tool], StringComparison.Ordinal);
    }

    [Fact]
    public void Basic_Economy_is_off_unless_asked_in_both_flight_searches()
    {
        Assert.Contains("Basic Economy is left out unless", Tools["search_flights"], StringComparison.Ordinal);
        Assert.Contains("Basic Economy and refundable-only are off unless asked", Tools["delta_skymiles_search_flights"], StringComparison.Ordinal);
        Assert.Equal(true, Default(typeof(GoogleFlightsTools), "search_flights", "exclude_basic_economy"));
        Assert.Equal(false, Default(typeof(DeltaSkyMilesTools), "delta_skymiles_search_flights", "include_basic"));
        Assert.Contains("Basic Economy and refundable-only are off unless asked", Tools["delta_search_flights"], StringComparison.Ordinal);
        Assert.Equal(false, Default(typeof(DeltaTools), "delta_search_flights", "include_basic"));
        Assert.Equal(false, Default(typeof(DeltaTools), "delta_search_flights", "refundable_only"));
    }

    [Fact]
    public void Every_tool_a_description_sends_the_assistant_to_exists()
    {
        var missing = Tools
            .SelectMany(tool => ToolName().Matches(tool.Value).Select(match => (From: tool.Key, To: match.Value)))
            .Where(reference => !Tools.ContainsKey(reference.To))
            .ToList();

        Assert.Empty(missing);
    }

    private static object? Default(Type type, string tool, string parameter) =>
        type.GetMethods().Single(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name == tool)
            .GetParameters().Single(p => p.Name == parameter).DefaultValue;

    [GeneratedRegex(@"\b(?:delta|tripit)_[a-z_]+[a-z]\b|\b(?:get_date_grid|get_price_graph|search_flights)\b")]
    private static partial Regex ToolName();
}
