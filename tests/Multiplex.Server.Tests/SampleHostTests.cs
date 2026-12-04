using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Hosting;
using Multiplex.Server.SignIn;

namespace Multiplex.Server.Tests;

/// <summary>
/// An app built on Multiplex.Server alone (#231), the sample host: one service with one tool class, and one page.
/// What it gets from the package is what codi's server will: OAuth for MCP clients, a token on every MCP call, the
/// Microsoft sign-in in front of every page, and the signed-in person's own site accounts.
/// </summary>
public sealed class SampleHostTests(SampleHostApp app) : IClassFixture<SampleHostApp>
{
    /// <summary>What a request through the tunnel looks like to the server: from loopback, the caller in X-Forwarded-For.</summary>
    private const string Internet = "203.0.113.7";

    [Fact]
    public async Task Discovery_names_the_server_as_the_issuer_and_the_sample_service_as_a_protected_resource()
    {
        var client = app.Client();

        using var server = await JsonAsync(client, "/.well-known/oauth-authorization-server");
        using var resource = await JsonAsync(client, "/.well-known/oauth-protected-resource/sample/mcp");

        Assert.Equal(SampleHostApp.BaseUrl, server.RootElement.GetProperty("issuer").GetString());
        Assert.Equal(SampleHostApp.BaseUrl + "/oauth/authorize", server.RootElement.GetProperty("authorization_endpoint").GetString());
        Assert.Equal(SampleHostApp.BaseUrl + "/oauth/token", server.RootElement.GetProperty("token_endpoint").GetString());
        Assert.Equal(SampleHostApp.BaseUrl + "/sample/mcp", resource.RootElement.GetProperty("resource").GetString());
        Assert.Equal([SampleHostApp.BaseUrl],
            resource.RootElement.GetProperty("authorization_servers").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task An_mcp_call_without_a_token_is_refused_with_the_challenge_that_starts_connecting()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/sample/mcp")
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");

        var response = await app.Client().SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var challenge = Assert.Single(response.Headers.WwwAuthenticate);
        Assert.Equal("Bearer", challenge.Scheme);
        Assert.Contains($"resource_metadata=\"{SampleHostApp.BaseUrl}/.well-known/oauth-protected-resource/sample/mcp\"", challenge.Parameter);
        Assert.Contains("scope=\"sample\"", challenge.Parameter);
    }

    [Fact]
    public async Task A_page_sends_a_visitor_who_is_not_signed_in_to_Microsoft()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("X-Forwarded-For", Internet);

        var response = await app.Client().SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var signIn = response.Headers.Location!;
        Assert.StartsWith(SampleHostApp.AuthorizationEndpoint, signIn.AbsoluteUri);
        var query = QueryHelpers.ParseQuery(signIn.Query);
        Assert.Equal(SampleHostApp.MicrosoftClientId, query["client_id"]);
        Assert.Equal(SampleHostApp.BaseUrl + "/signin-microsoft", query["redirect_uri"]);
    }

    [Fact]
    public async Task The_page_lists_the_signed_in_persons_own_site_accounts_and_no_one_elses()
    {
        var (owner, ownerCookie) = await app.SignInAsync(SampleHostApp.Owner);
        var (friend, _) = await app.SignInAsync(SampleHostApp.Friend);
        var index = app.Services.GetRequiredService<SiteAccountIndex>();
        await index.UpsertAsync(owner.Owner, new SiteAccount("sample", "acct-owner", ["owner@sample.example"], "Owner on Sample"), CancellationToken.None);
        await index.UpsertAsync(friend.Owner, new SiteAccount("sample", "acct-friend", ["friend@sample.example"], "Friend on Sample"), CancellationToken.None);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("X-Forwarded-For", Internet);
        request.Headers.Add("Cookie", ownerCookie);
        var response = await app.Client().SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains($"Signed in as {SampleHostApp.Owner}", page);
        Assert.Contains("Owner on Sample (owner@sample.example)", page);
        Assert.DoesNotContain("Friend on Sample", page);
    }

    [Fact]
    public async Task The_health_check_answers_without_sign_in()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MultiplexServerExtensions.HealthPath);
        request.Headers.Add("X-Forwarded-For", Internet);

        var response = await app.Client().SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<JsonDocument> JsonAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }
}
