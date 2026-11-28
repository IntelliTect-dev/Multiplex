using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Tests.Auth;
using Multiplex.Web.Auth;

namespace Multiplex.Tests.Mcp;

/// <summary>
/// A Beta service (#172) may have problems, and the site it wraps may lock the account that uses it. Anyone on the
/// allowlist may connect it, so it says so wherever a person or their assistant meets it: its title, the
/// instructions it gives the assistant, its metadata (which <c>Add-MultiplexConnector</c> prints) and the home page.
/// A Production service says nothing of the kind. Here Amazon is made Beta; Google Flights stays Production.
/// </summary>
public sealed class ServiceStageTests(ServiceStageTests.BetaAmazonApp app) : IClassFixture<ServiceStageTests.BetaAmazonApp>
{
    private const string Warning = "Amazon could lock your account, possibly for good.";
    private const string Notice = "This service is in Beta and may have problems. " + Warning;

    public sealed class BetaAmazonApp : AuthTestApp
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services => services.MarkBeta("amazon", Warning));
        }
    }

    [Fact]
    public async Task A_Beta_service_says_so_in_its_title_and_tells_the_assistant_why()
    {
        var result = await InitializeAsync("amazon");

        Assert.Equal("Amazon (Beta)", result.GetProperty("serverInfo").GetProperty("title").GetString());
        Assert.Equal(Notice, result.GetProperty("instructions").GetString());
    }

    [Fact]
    public async Task A_Production_service_keeps_its_name_and_gives_no_instructions()
    {
        var result = await InitializeAsync("google-flights");

        Assert.Equal("Google Flights", result.GetProperty("serverInfo").GetProperty("title").GetString());
        Assert.False(result.TryGetProperty("instructions", out _));
    }

    [Fact]
    public async Task A_Beta_services_metadata_names_its_stage_and_its_warning()
    {
        using var beta = await MetadataAsync("amazon");
        using var production = await MetadataAsync("google-flights");

        Assert.Equal("beta", beta.RootElement.GetProperty("multiplex_stage").GetString());
        Assert.Equal(Notice, beta.RootElement.GetProperty("multiplex_warning").GetString());
        // The connector keeps the plain name, so it stays right once the service leaves Beta.
        Assert.Equal("Amazon", beta.RootElement.GetProperty("resource_name").GetString());
        Assert.Equal("production", production.RootElement.GetProperty("multiplex_stage").GetString());
        Assert.False(production.RootElement.TryGetProperty("multiplex_warning", out _));
    }

    [Fact]
    public async Task The_home_page_marks_a_Beta_service_and_shows_its_warning()
    {
        var html = await app.Client().GetStringAsync("/");

        var beta = ItemFor(html, "amazon");
        Assert.Contains("""<span class="badge">Beta</span>""", beta);
        Assert.Contains($"""<p class="warning">{WebUtility.HtmlEncode(Notice)}</p>""", beta);

        var production = ItemFor(html, "google-flights");
        Assert.DoesNotContain("Beta", production);
        Assert.DoesNotContain("class=\"warning\"", production);
    }

    [Fact]
    public void A_warning_is_only_for_a_Beta_service()
    {
        var auth = new ServiceCollection().AddMultiplexAuth(new ConfigurationBuilder().Build());

        var error = Assert.Throws<ArgumentException>(() => auth.RequireAuthFor("example", "Example", warning: "It may break."));

        Assert.Equal("warning", error.ParamName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Two\nlines")]
    public void A_Beta_warning_is_one_line_of_text(string warning)
    {
        var auth = new ServiceCollection().AddMultiplexAuth(new ConfigurationBuilder().Build());

        var error = Assert.Throws<ArgumentException>(() => auth.RequireAuthFor("example", "Example", stage: ServiceStage.Beta, warning: warning));

        Assert.Equal("warning", error.ParamName);
    }

    [Fact]
    public void A_Beta_service_needs_no_warning_of_its_own()
    {
        var endpoint = new AuthenticatedEndpoint("example", "Example", "r", "m", Stage: ServiceStage.Beta);

        Assert.Equal("This service is in Beta and may have problems.", endpoint.StageNotice);
        Assert.Equal("Example (Beta)", endpoint.Title);
    }

    [Fact]
    public void A_Production_service_has_no_notice_and_its_plain_name()
    {
        var endpoint = new AuthenticatedEndpoint("example", "Example", "r", "m");

        Assert.Null(endpoint.StageNotice);
        Assert.Equal("Example", endpoint.Title);
    }

    private async Task<JsonElement> InitializeAsync(string slug)
    {
        // Both services act for no one, so a call from this host needs no token.
        var response = await new OAuthDriver(app).InitializeAsync($"/{slug}/mcp", accessToken: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var json = body.TrimStart().StartsWith('{')
            ? body
            : body.Split('\n').First(l => l.StartsWith("data:", StringComparison.Ordinal))["data:".Length..].Trim();
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("result").Clone();
    }

    private async Task<JsonDocument> MetadataAsync(string slug) =>
        JsonDocument.Parse(await app.Client().GetStringAsync($"/.well-known/oauth-protected-resource/{slug}/mcp"));

    private static string ItemFor(string html, string slug)
    {
        var item = Regex.Match(html, $"(?s)<li data-service=\"{Regex.Escape(slug)}\">(.*?)</li>");
        Assert.True(item.Success, $"no list item for {slug}");
        return item.Groups[1].Value;
    }
}
