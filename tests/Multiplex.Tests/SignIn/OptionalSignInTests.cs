using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Server;
using Multiplex.Server.Auth;
using Multiplex.Tests.Identity;

namespace Multiplex.Tests.SignIn;

/// <summary>Connecting a service whose site sign-in is optional (#579): the person signs in, or goes on without.</summary>
public sealed class OptionalSignInTests
{
    private const string Slug = StubSignInDefinition.SiteSlug;
    private const string Composite = "both";

    private static SignInTestHost NewHost(bool optional) => new(new SignInTestOptions
    {
        ExecutablePath = Path.Combine(Path.GetTempPath(), "no-such-chrome.exe"),
        Services = services =>
        {
            var served = (ServedServices)services.Last(d => d.ServiceType == typeof(ServedServices)).ImplementationInstance!;
            served.Add(new MultiplexService(Slug, "Stub Site", "https://stub.example.test/") { SignIn = typeof(StubSignInDefinition), NeedsSiteAccount = !optional });
            served.Add(new MultiplexService(Composite, "Both", "https://both.example.test/") { NeedsSiteAccount = false, UsesSites = [Slug] });
            services.AddMultiplexAuth(new ConfigurationBuilder().Build())
                .RequireAuthFor(Slug, "Stub Site", needsSiteAccount: !optional, siteAccountOptional: optional)
                .RequireAuthFor(Composite, "Both", needsSiteAccount: false, usesOtherSites: true);
        },
    });

    private static async Task<(ConnectClient Client, string Page)> ConnectingAsync(SignInTestHost host, string service = Slug)
    {
        host.Completer.Add("p1", service, serviceName: "Stub Site");
        var client = host.NewClient();
        await client.SignInAsync();
        var (response, page) = await client.GetAsync($"/connect/{Slug}?p=p1");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (client, page);
    }

    [Fact]
    public async Task The_connect_page_offers_both_the_sign_in_and_going_on_without_it()
    {
        await using var host = NewHost(optional: true);

        var (client, page) = await ConnectingAsync(host);
        var (allowed, _) = await client.PostAsync($"/connect/{Slug}/allow?p=p1", page);

        Assert.Contains(">Sign in to Stub Site<", page);
        Assert.Contains(">Use without signing in<", page);
        Assert.Contains("every app you connected to Stub Site", page);
        Assert.StartsWith("https://client.example.test/callback?code=", allowed.Headers.Location!.AbsoluteUri);
        Assert.Equal(("p1", TestPeople.OwnerOf(), null), Assert.Single(host.Completer.Completed));
    }

    /// <summary>The page a tool's answer links to (#580): no app is being connected, so there is nothing to go on without.</summary>
    [Fact]
    public async Task The_sign_in_page_with_no_app_says_which_apps_will_use_the_account()
    {
        await using var host = NewHost(optional: true);
        var client = host.NewClient();
        await client.SignInAsync();

        var (_, page) = await client.GetAsync($"/connect/{Slug}?p=direct");
        var (allowed, _) = await client.PostAsync($"/connect/{Slug}/allow?p=direct", page);

        Assert.Contains(">Sign in to Stub Site<", page);
        Assert.Contains("every app you connected to Stub Site", page);
        Assert.DoesNotContain("Use without signing in", page);
        Assert.Equal(HttpStatusCode.BadRequest, allowed.StatusCode);
    }

    [Fact]
    public async Task A_service_that_needs_its_sign_in_offers_no_way_around_it()
    {
        await using var host = NewHost(optional: false);

        var (client, page) = await ConnectingAsync(host);
        var (allowed, _) = await client.PostAsync($"/connect/{Slug}/allow?p=p1", page);

        Assert.DoesNotContain("Use without signing in", page);
        Assert.DoesNotContain("every app you connected", page);
        Assert.Equal(HttpStatusCode.BadRequest, allowed.StatusCode);
        Assert.Empty(host.Completer.Completed);
    }

    [Fact]
    public async Task A_service_that_uses_the_site_still_needs_the_sign_in()
    {
        await using var host = NewHost(optional: true);

        var (client, page) = await ConnectingAsync(host, Composite);
        var (allowed, _) = await client.PostAsync($"/connect/{Slug}/allow?p=p1", page);

        Assert.DoesNotContain("Use without signing in", page);
        Assert.Equal(HttpStatusCode.BadRequest, allowed.StatusCode);
        Assert.Empty(host.Completer.Completed);
    }
}
