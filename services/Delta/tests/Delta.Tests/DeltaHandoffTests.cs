using System.Text.Json;
using Multiplex.Sites.Delta.Booking;

namespace Multiplex.Sites.Delta.Tests;

public class DeltaHandoffTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void A_google_flights_link_is_read_flight_by_flight()
    {
        var link = DeltaHandoff.Link(HandoffFixtures.Link);

        Assert.Equal(3, link.Segments.Count);
        Assert.Equal(new HandoffSegment(1, "Y", "JFK", "MSP", "DL", "9102", new DateOnly(2027, 2, 24), "06P"), link.Segments[1]);
        Assert.Equal((412.30m, "USD", 1, "roundTrip"), (link.Price, link.Currency, link.Passengers, link.TripType));
    }

    [Fact]
    public void The_link_is_rebuilt_from_its_known_parameters_alone()
    {
        var link = DeltaHandoff.Link(HandoffFixtures.Link.Replace("&numOfSegments=3", "&numOfSegments=3&next=https%3A%2F%2Fevil.example&extra=1"));
        var query = System.Web.HttpUtility.ParseQueryString(link.Address.Query);

        Assert.Equal("www.delta.com", link.Address.Host);
        Assert.Equal("/flight-search/search", link.Address.AbsolutePath);
        Assert.Null(query["next"]);
        Assert.Null(query["extra"]);
        Assert.Equal("1:Y:MSP:SEA:DL:9103:FEB:24:2027:10P", query["itinSegment[2]"]);
        Assert.Equal("ZFAKE1:YFAKE2", query["fareBasis"]);
        Assert.Equal("Google", query["vendorID"]);
    }

    [Theory]
    [InlineData("https://www.google.com/travel/flights/booking?tfs=abc")]
    [InlineData("http://www.delta.com/flight-search/search?numOfSegments=1")]
    [InlineData("https://www.delta.com.evil.example/flight-search/search")]
    [InlineData("https://www.delta.com/my-trips/trip-details")]
    [InlineData("not a link")]
    [InlineData("https://www.delta.com@evil.example/flight-search/search")]
    [InlineData("https://user@www.delta.com/flight-search/search")]
    [InlineData("https://www.delta.com:8443/flight-search/search")]
    public void Anything_but_a_delta_flight_search_link_is_refused(string link) =>
        Assert.Contains("Book with Delta", Assert.Throws<ArgumentException>(() => DeltaHandoff.Link(link)).Message);

    [Theory]
    [InlineData("itinSegment%5B1%5D=1:Y:JFK:MSP:DL:9102:FEB:24:2027:06P", "itinSegment%5B1%5D=1:Y:JFK:MSP:DL:9102:FEB:31:2027:06P")]
    [InlineData("itinSegment%5B1%5D=1:Y:JFK:MSP:DL:9102:FEB:24:2027:06P", "itinSegment%5B1%5D=1:Y:JFK:MSP:DL:9102:FEB:24:2027:06P%27")]
    [InlineData("&numOfSegments=3", "&numOfSegments=4")]
    [InlineData("price=412.30", "price=free")]
    [InlineData("&fareBasis=ZFAKE1:YFAKE2", "")]
    [InlineData("exitCountry=ZZ", "exitCountry=ZZ%0A")]
    [InlineData("price=412.30", "price=%D9%A4%D9%A1%D9%A2")]
    [InlineData(":DL:9102:", ":DL:%D9%A9102:")]
    [InlineData("&numOfSegments=3", "&numOfSegments=%D9%A3")]
    public void A_link_with_a_broken_part_is_refused_before_any_page_opens(string part, string broken) =>
        Assert.Throws<ArgumentException>(() => DeltaHandoff.Link(HandoffFixtures.Link.Replace(part, broken)));

    [Fact]
    public void Deltas_older_address_is_accepted_and_a_bad_campaign_id_dropped()
    {
        var link = DeltaHandoff.Link(HandoffFixtures.Link.Replace("/flight-search/search", "/flightsearch/search").Replace("test-campaign-1", "x%22y"));
        var query = System.Web.HttpUtility.ParseQueryString(link.Address.Query);

        Assert.Equal("/flight-search/search", link.Address.AbsolutePath);
        Assert.Null(query["mkcpgn"]);
        Assert.Equal("test-campaign-1", System.Web.HttpUtility.ParseQueryString(DeltaHandoff.Link(HandoffFixtures.Link).Address.Query)["mkcpgn"]);
    }

    [Fact]
    public void Deltas_offer_lists_each_flight_with_its_brand_and_the_price()
    {
        var offer = DeltaHandoff.Offer(Parse(HandoffFixtures.Deeplink), Parse(HandoffFixtures.Total));

        Assert.Equal(2, offer.Trips.Count);
        var back = offer.Trips[1];
        Assert.Equal(("JFK", "SEA", "2027-02-24T18:00"), (back.Origin, back.Destination, back.Departs));
        Assert.Equal(
            [("DL9102", "Example Air", "Y", "Delta Main Classic", "Boeing 737-900"), ("DL9103", null, "Y", "Delta Main Classic", "Airbus A220-300")],
            back.Flights.Select(f => (f.Flight, f.OperatedBy, f.BookingClass, f.Brand, f.Aircraft)));
        Assert.Equal(["ZFAKE1", "YFAKE2"], offer.FareBasis);
        Assert.Equal((false, true, 4), (offer.Refundable, offer.Changeable, offer.SeatsLeft));
        Assert.Equal(new HandoffMoney(412.30m, "USD"), offer.TotalDue);
        Assert.Equal(new HandoffMoney(355.00m, "USD"), offer.BaseFare);
        Assert.Equal(new HandoffMoney(57.30m, "USD"), offer.Taxes);
    }

    [Fact]
    public void Without_the_trip_total_the_offer_still_has_deltas_fare_price()
    {
        var offer = DeltaHandoff.Offer(Parse(HandoffFixtures.Deeplink), null);

        Assert.Equal(new HandoffMoney(412.30m, "USD"), offer.Price);
        Assert.Null(offer.TotalDue);
    }

    [Theory]
    [InlineData("""{"status":"FAILED"}""")]
    [InlineData("""{"selectedItinerary":{"trip":[]}}""")]
    public void An_answer_without_an_itinerary_says_the_fare_may_be_gone(string json) =>
        Assert.Throws<DeltaHandoffException>(() => DeltaHandoff.Offer(Parse(json), null));
}
