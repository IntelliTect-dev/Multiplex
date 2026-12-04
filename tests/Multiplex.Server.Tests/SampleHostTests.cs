using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Multiplex.Hosting;
using Multiplex.Server.SignIn;
using Multiplex.Server.Sites;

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
    public async Task A_client_that_connected_through_OAuth_is_served_the_sample_tool()
    {
        var (owner, cookie) = await app.SignInAsync(SampleHostApp.Owner);
        var client = app.Client().WithCookie(cookie);
        var token = await ConnectAsync(client, owner.Owner, new SiteAccount("sample", "acct-owner", ["owner@sample.example"], "Owner on Sample"));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/sample/mcp")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await app.Client().SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"name\":\"sample_echo\"", await response.Content.ReadAsStringAsync());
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

    /// <summary>
    /// Connects the sample service as Claude would, for the person signed in on <paramref name="browser"/>: registers a
    /// client, authorizes with PKCE, finishes the connect page as <paramref name="account"/>, and redeems the code.
    /// Returns the access token.
    /// </summary>
    private async Task<string> ConnectAsync(HttpClient browser, string owner, SiteAccount account)
    {
        const string redirect = "https://claude.ai/api/mcp/auth_callback";
        var registration = await browser.PostAsJsonAsync("/oauth/register", new
        {
            client_name = "Claude",
            redirect_uris = new[] { redirect },
            grant_types = new[] { "authorization_code", "refresh_token" },
            response_types = new[] { "code" },
            token_endpoint_auth_method = "none",
        });
        Assert.Equal(HttpStatusCode.Created, registration.StatusCode);
        var clientId = (await registration.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("client_id").GetString()!;

        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var authorize = await browser.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirect,
            ["state"] = "state-1",
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["resource"] = SampleHostApp.BaseUrl + "/sample/mcp",
            ["scope"] = "sample",
        }));
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var connectPage = authorize.Headers.Location!.OriginalString;
        Assert.StartsWith("/connect/sample?p=", connectPage);
        var pending = QueryHelpers.ParseQuery(new Uri("http://x" + connectPage).Query)["p"].ToString();

        // What the connect page does once the person has signed in to the sample site.
        var back = await app.Services.GetRequiredService<IAuthorizationCompleter>().CompleteAsync(pending, owner, account, CancellationToken.None);
        var code = QueryHelpers.ParseQuery(back.Query)["code"].ToString();

        var token = await browser.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = clientId,
            ["code"] = code,
            ["redirect_uri"] = redirect,
            ["code_verifier"] = verifier,
            ["resource"] = SampleHostApp.BaseUrl + "/sample/mcp",
        }));
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        return (await token.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!;
    }

    private static async Task<JsonDocument> JsonAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }
}
