using System.Management.Automation;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Multiplex.Hosting;
using Multiplex.PowerShell;
using Multiplex.Sites.GoogleMaps.PowerShell;
using Multiplex.Tests.Services.GoogleMaps;
using Multiplex.Web.Services.GoogleMaps;
using PS = System.Management.Automation.PowerShell;

namespace Multiplex.Sites.GoogleMaps.Tests;

/// <summary>The commands share one process-wide client, so they run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CmdletCollection
{
    public const string Name = "Google Maps cmdlets";
}

/// <summary>
/// The PowerShell commands (#473), run in-process against the stand-in Google the client's own tests use: the same
/// signed-out client the MCP tools use.
/// </summary>
[Collection(CmdletCollection.Name)]
public sealed class GoogleMapsCmdletTests : IDisposable
{
    private const string Rockwood = "0x549e22816021bae3:0x9f2980aa46d621c1";

    private readonly FakeGoogleMaps _google = new();

    public GoogleMapsCmdletTests()
    {
        var gate = new GoogleMapsGate(new SiteGate(
            new SiteGateOptions { Site = "Google Maps", PageSpacing = TimeSpan.Zero, PageJitter = TimeSpan.Zero }, TimeProvider.System));
        GoogleMapsCmdlet.ClientFactory = () => new GoogleMapsClient(new Clients(_google), gate, TimeProvider.System,
            NullLogger<GoogleMapsClient>.Instance);
        GoogleMapsCmdlet.ResetClient();
    }

    public void Dispose() => GoogleMapsCmdlet.ResetClient();

    private static (List<PSObject> Output, List<ErrorRecord> Errors, List<string> Warnings) Run(string script)
    {
        using var ps = PS.Create();
        ps.AddScript($"Import-Module '{typeof(GoogleMapsCmdlet).Assembly.Location}'\n" + script);
        var output = ps.Invoke().ToList();
        return (output, ps.Streams.Error.ToList(), ps.Streams.Warning.Select(w => w.Message).ToList());
    }

    private static void NoErrors(List<ErrorRecord> errors) =>
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.FullyQualifiedErrorId}: {e.ErrorDetails?.Message ?? e.Exception.Message}")));

    [Fact]
    public void A_search_writes_each_place_signed_out()
    {
        var (output, errors, _) = Run("Find-GoogleMapsPlace 'coffee shops in Spokane WA' -Limit 5");

        NoErrors(errors);
        var places = output.Select(o => Assert.IsType<GoogleMapsPlace>(o.BaseObject)).ToList();
        Assert.InRange(places.Count, 1, 5);
        Assert.Equal("First Avenue Coffee", places[0].Name);
        var request = Assert.Single(_google.Requests);
        Assert.Contains("!7i5!", Uri.UnescapeDataString(request.Url.Query));
        Assert.False(request.Headers.ContainsKey("Cookie"));
        Assert.Contains("Multiplex-GoogleMaps", request.Headers["User-Agent"]);
    }

    [Fact]
    public void A_place_from_a_search_pipes_into_its_details_and_reviews()
    {
        var (output, errors, _) = Run($"[pscustomobject]@{{ PlaceId = '{Rockwood}' }} | Get-GoogleMapsPlace; '{Rockwood}' | Get-GoogleMapsReview");

        NoErrors(errors);
        Assert.Equal("Rockwood Bakery", Assert.IsType<GoogleMapsPlace>(output[0].BaseObject).Name);
        Assert.All(output.Skip(1), o => Assert.IsType<GoogleMapsReview>(o.BaseObject));
        Assert.True(output.Count > 1);
    }

    [Fact]
    public void Latitude_without_longitude_is_refused_before_Google_is_asked()
    {
        var (output, errors, _) = Run("Find-GoogleMapsPlace 'pizza' -Latitude 47.6");

        Assert.Empty(output);
        var error = Assert.Single(errors);
        Assert.Equal("GoogleMaps.InvalidArgument,Multiplex.Sites.GoogleMaps.PowerShell.FindGoogleMapsPlaceCommand", error.FullyQualifiedErrorId);
        Assert.Equal(ErrorCategory.InvalidArgument, error.CategoryInfo.Category);
        Assert.Equal("pizza", error.TargetObject);
        Assert.Empty(_google.Requests);
    }

    [Fact]
    public void A_stay_that_ends_before_it_starts_is_refused_before_Google_is_asked()
    {
        var (output, errors, _) = Run("Find-GoogleMapsHotel 'hotels in Boise' -CheckIn 2099-03-05 -CheckOut 2099-03-01");

        Assert.Empty(output);
        var error = Assert.Single(errors);
        Assert.StartsWith("GoogleMaps.InvalidArgument", error.FullyQualifiedErrorId);
        Assert.Contains("checkOut", error.Exception.Message);
        Assert.Empty(_google.Requests);
    }

    [Fact]
    public void A_hotel_search_writes_the_priced_hotels_for_the_dates()
    {
        var (output, errors, _) = Run("Find-GoogleMapsHotel 'Boise' -CheckIn 2099-02-05 -CheckOut 2099-02-08");

        NoErrors(errors);
        Assert.NotEmpty(output);
        Assert.All(output, o => Assert.NotNull(Assert.IsType<GoogleMapsHotelSummary>(o.BaseObject).LowestNightlyPrice));
    }

    private static string Sent(GoogleMapsDirectionsRequest request) => GoogleMapsRequests.Directions(request).PathAndQuery;

    [Theory]
    [InlineData("'2099-12-07T09:00'")]
    [InlineData("(Get-Date -Year 2099 -Month 12 -Day 7 -Hour 9 -Minute 0 -Second 0 -Millisecond 0)")]
    [InlineData("([datetime]::SpecifyKind([datetime]'2099-12-07T09:00', 'Utc'))")]
    public void Directions_read_a_time_as_the_clock_time_given(string departAt)
    {
        var (output, errors, _) = Run($"Get-GoogleMapsDirections 'Spokane, WA', 'Seattle, WA' -TravelMode Transit -DepartAt {departAt}");

        NoErrors(errors);
        Assert.NotEmpty(Assert.IsType<GoogleMapsDirectionsAnswer>(Assert.Single(output).BaseObject).Routes);
        Assert.Equal(Sent(new GoogleMapsDirectionsRequest(["Spokane, WA", "Seattle, WA"], GoogleMapsTravelMode.Transit,
            new DateTime(2099, 12, 7, 9, 0, 0))), Assert.Single(_google.Requests).Url.PathAndQuery);
    }

    [Theory]
    [InlineData("Get-GoogleMapsDirections 'A', 'B' -ArriveBy '2099-12-07T09:00Z'")]
    [InlineData("Find-GoogleMapsRestaurant 'restaurants in Spokane' -OpenAt '2099-02-05T19:00+02:00'")]
    public void A_time_with_a_zone_is_refused_rather_than_converted(string script)
    {
        var (output, errors, _) = Run(script);

        Assert.Empty(output);
        var error = Assert.Single(errors);
        Assert.StartsWith("GoogleMaps.InvalidArgument", error.FullyQualifiedErrorId);
        Assert.Contains("no time zone", error.Exception.Message);
        Assert.Empty(_google.Requests);
    }

    [Fact]
    public void Directions_send_arrive_by_and_what_to_avoid()
    {
        var (_, errors, _) = Run("Get-GoogleMapsDirections 'Spokane, WA', 'Medical Lake, WA' -ArriveBy 2099-12-07T17:30 -AvoidHighways -AvoidTolls");

        NoErrors(errors);
        Assert.Equal(Sent(new GoogleMapsDirectionsRequest(["Spokane, WA", "Medical Lake, WA"], GoogleMapsTravelMode.Driving, null,
            new DateTime(2099, 12, 7, 17, 30, 0), AvoidHighways: true, AvoidTolls: true)), Assert.Single(_google.Requests).Url.PathAndQuery);
    }

    [Fact]
    public void Restaurants_keep_only_those_rated_at_least_the_minimum()
    {
        var (all, errors, _) = Run("Find-GoogleMapsRestaurant 'restaurants in Spokane WA' -MinRating 0");
        var (best, _, _) = Run("Find-GoogleMapsRestaurant 'restaurants in Spokane WA' -MinRating 4.7");

        NoErrors(errors);
        var rated = best.Select(o => Assert.IsType<GoogleMapsPlace>(o.BaseObject)).ToList();
        Assert.All(rated, p => Assert.True(p.Rating >= 4.7));
        Assert.True(all.Count > rated.Count);
    }

    [Fact]
    public void Restaurants_open_at_a_time_leave_out_those_closed_then()
    {
        var (all, _, _) = Run("Find-GoogleMapsRestaurant 'restaurants in Spokane WA' -MinRating 0");
        var (open, errors, _) = Run("Find-GoogleMapsRestaurant 'restaurants in Spokane WA' -MinRating 0 -OpenAt 2099-12-21T03:00");

        NoErrors(errors);
        Assert.True(open.Count < all.Count);
    }

    [Fact]
    public void Things_to_do_are_written_with_their_summary()
    {
        var (output, errors, _) = Run("Find-GoogleMapsThingToDo 'Leavenworth, WA'");

        NoErrors(errors);
        Assert.NotEmpty(output);
        Assert.Contains(output, o => Assert.IsType<GoogleMapsPlace>(o.BaseObject).Summary is not null);
        Assert.Contains("things to do in Leavenworth", Uri.UnescapeDataString(Assert.Single(_google.Requests).Url.Query));
    }

    [Fact]
    public void A_hotel_pipes_into_its_prices_for_the_same_stay()
    {
        var (output, errors, _) = Run("[pscustomobject]@{ PlaceId = '0x1111111111111111:0x1' } | " +
            "Get-GoogleMapsHotelPrice -CheckIn 2099-02-05 -CheckOut ([datetime]'2099-02-08')");

        NoErrors(errors);
        var answer = Assert.IsType<GoogleMapsHotelPricesAnswer>(Assert.Single(output).BaseObject);
        Assert.Equal("2099-02-05", answer.CheckIn);
        Assert.NotEmpty(answer.Offers);
    }

    [Fact]
    public void Reviews_are_asked_for_in_the_sort_given_and_the_note_is_verbose()
    {
        var (output, errors, warnings) = Run($"Get-GoogleMapsReview '{Rockwood}' -Sort Newest -Verbose 4>&1");

        NoErrors(errors);
        Assert.Empty(warnings);
        Assert.Contains(output, o => o.BaseObject is VerboseRecord);
        Assert.Contains(output, o => o.BaseObject is GoogleMapsReview);
        var sent = Assert.Single(_google.Requests).Body;
        Assert.Equal(GoogleMapsRequests.ReviewsBody(Rockwood, GoogleMapsReviewSort.Newest), sent);
    }

    [Fact]
    public void A_search_that_finds_nothing_warns_with_its_note()
    {
        _google.When = r => r.RequestUri!.AbsolutePath == "/search"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(GoogleMapsFixture.StripPrices(GoogleMapsFixture.Read("hotels-search.json"))) }
            : null;

        var (output, errors, warnings) = Run("Find-GoogleMapsHotel 'Boise' -CheckIn 2099-02-05 -CheckOut 2099-02-08");

        NoErrors(errors);
        Assert.Empty(output);
        Assert.NotEmpty(Assert.Single(warnings));
    }

    [Fact]
    public void A_refusal_pauses_every_command_and_says_so()
    {
        _google.Next = () => new HttpResponseMessage(HttpStatusCode.TooManyRequests);

        var (_, first, _) = Run("Find-GoogleMapsPlace 'pizza in Boise'");
        var (_, second, _) = Run($"Get-GoogleMapsPlace '{Rockwood}'");

        Assert.Single(first);
        var paused = Assert.Single(second);
        Assert.StartsWith("GoogleMaps.Paused", paused.FullyQualifiedErrorId);
        Assert.Equal(ErrorCategory.LimitsExceeded, paused.CategoryInfo.Category);
        Assert.Single(_google.Requests);
    }

    [Fact]
    public void Committed_help_is_what_the_module_generates()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "GoogleMaps.PowerShell", "en-US", GoogleMapsHelp.FileName);
        Assert.True(File.Exists(path), $"Generate the help first: {path}");
        Assert.Equal(GoogleMapsHelp.Generate(), File.ReadAllText(path));
    }

    [Fact]
    public void Every_command_has_a_description_and_the_manifest_exports_them_all()
    {
        var commands = MamlHelp.Commands(typeof(GoogleMapsCmdlet).Assembly).ToList();
        var manifestPath = Path.Combine(Path.GetDirectoryName(typeof(GoogleMapsCmdlet).Assembly.Location)!, "GoogleMaps.psd1");
        var state = System.Management.Automation.Runspaces.InitialSessionState.CreateDefault2();
        // Windows runs the format file only under a policy that allows it; elsewhere there is no policy to set.
        if (OperatingSystem.IsWindows()) state.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
        using var ps = PS.Create(state);
        ps.AddScript($"Import-Module '{manifestPath}' -PassThru | Out-Null; (Get-Command -Module GoogleMaps).Name");
        var output = ps.Invoke().ToList();
        NoErrors(ps.Streams.Error.ToList());

        Assert.Equal(8, commands.Count);
        Assert.Equal(commands.Count, output.Count);
        Assert.All(commands, c => Assert.False(string.IsNullOrWhiteSpace(
            ((System.ComponentModel.DescriptionAttribute?)Attribute.GetCustomAttribute(c, typeof(System.ComponentModel.DescriptionAttribute)))?.Description)));
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
