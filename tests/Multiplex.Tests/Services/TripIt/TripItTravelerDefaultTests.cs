using System.Reflection;
using Multiplex.Web.Services.TripIt;

namespace Multiplex.Tests.Services.TripIt;

/// <summary>
/// #325: the hosted trip tools default to the signed-in person's own trips. The parameter's default is what the MCP
/// SDK publishes in each tool's schema and uses when a client leaves <c>traveler</c> out.
/// </summary>
public class TripItTravelerDefaultTests
{
    [Theory]
    [InlineData(nameof(TripItReadTools.ListTrips))]
    [InlineData(nameof(TripItReadTools.SearchTrips))]
    [InlineData(nameof(TripItReadTools.GetUpcomingItinerary))]
    public void A_hosted_trip_tool_left_without_traveler_reads_only_the_persons_own_trips(string tool)
    {
        var traveler = typeof(TripItReadTools).GetMethod(tool, BindingFlags.Public | BindingFlags.Instance)!
            .GetParameters().Single(p => p.Name == "traveler");

        Assert.True(traveler.HasDefaultValue);
        Assert.Equal("mine", traveler.DefaultValue);
    }
}
