using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Web.Auth;

namespace Multiplex.Tests.Providers;

/// <summary>
/// A provider built in another repository and installed in a folder (#186) is served like a built-in one: its own
/// endpoint, its own tools only, its stage, website and icon. The fake provider stands in for Polarsteps, which this
/// repository's CI cannot build.
/// </summary>
public sealed class InstalledProviderTests(GoodProviderApp app) : IClassFixture<GoodProviderApp>
{
    [Fact]
    public async Task Its_tools_are_served_at_its_own_endpoint_and_nowhere_else()
    {
        var fake = await app.Mcp("fake").ListToolsAsync();
        var amazon = await app.Mcp("amazon").ListToolsAsync();

        Assert.Equal(["fake_echo"], fake.Select(t => t.GetProperty("name").GetString()));
        Assert.DoesNotContain(amazon, t => t.GetProperty("name").GetString() == "fake_echo");
    }

    [Fact]
    public async Task Its_tools_use_what_it_registered()
    {
        var (isError, text) = await app.Mcp("fake").CallAsync("fake_echo", new { text = "hello" });

        Assert.False(isError, text);
        Assert.Equal("echo: hello", text);
    }

    [Fact]
    public async Task It_says_it_is_in_Beta_with_its_own_warning()
    {
        var result = await app.Mcp("fake").InitializeAsync();

        Assert.Equal("Fake (Beta)", result.GetProperty("serverInfo").GetProperty("title").GetString());
        Assert.Equal($"{AuthenticatedEndpoint.BetaNotice} It only echoes.", result.GetProperty("instructions").GetString());
    }

    [Fact]
    public async Task Its_icon_comes_from_its_own_folder_and_is_served_to_anyone()
    {
        var serverInfo = (await app.Mcp("fake").InitializeAsync()).GetProperty("serverInfo");
        var icon = Assert.Single(serverInfo.GetProperty("icons").EnumerateArray());

        var response = await app.CreateClient().GetAsync("/icons/fake.png");

        Assert.Equal($"{Auth.AuthTestApp.BaseUrl}/icons/fake.png", icon.GetProperty("src").GetString());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(
            await File.ReadAllBytesAsync(Path.Combine(ProviderTestApp.Good, "fake", "icons", "fake.png")),
            await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public void It_is_registered_next_to_the_built_in_services()
    {
        var endpoints = app.Services.GetRequiredService<AuthenticatedEndpoints>();

        Assert.Equal(["tripit", "linkedin", "amazon", "google-flights", "fake"],
            endpoints.All.Select(e => e.Slug).Where(s => s != "other"));
        Assert.False(endpoints.FindBySlug("fake")!.NeedsSiteAccount);
    }
}
