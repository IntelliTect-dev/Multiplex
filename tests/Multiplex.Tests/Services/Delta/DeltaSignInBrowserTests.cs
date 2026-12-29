using System.Text.Json;

namespace Multiplex.Tests.Services.Delta;

/// <summary>
/// Delta's bot shield answers a headless Chrome ("HeadlessChrome" in its user agent) with "Access Denied", as TripIt and
/// LinkedIn refuse it too. The shipped settings must give the Delta SkyMiles sign-in (issue #343) and Delta's guest
/// search page (#496) a windowed Chrome.
/// </summary>
public sealed class DeltaSignInBrowserTests
{
    [Theory]
    [InlineData(Multiplex.Web.Services.Delta.DeltaServiceRegistration.SkyMilesSlug)]
    [InlineData(Multiplex.Web.Services.Delta.DeltaServiceRegistration.Slug)]
    [InlineData("tripit")]
    [InlineData("linkedin")]
    [InlineData(Multiplex.Web.Services.GoogleFlights.GoogleFlightsServiceRegistration.Site)]
    public void The_shipped_settings_give_the_site_a_windowed_browser(string site)
    {
        using var settings = JsonDocument.Parse(File.ReadAllText(ShippedSettings()));

        var headless = settings.RootElement.GetProperty("Multiplex").GetProperty("Sites").GetProperty(site).GetProperty("Headless");

        Assert.Equal(JsonValueKind.False, headless.ValueKind);
    }

    private static string ShippedSettings()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Multiplex.Web", "appsettings.json");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("src/Multiplex.Web/appsettings.json was not found above the test folder.");
    }
}
