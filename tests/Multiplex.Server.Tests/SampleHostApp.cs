using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Multiplex.Hosting;
using Multiplex.Server.Identity;

namespace Multiplex.Server.Tests;

/// <summary>
/// The sample host as deployed behind a tunnel: its public address, its own data folder, an allowlist of two people
/// and a Microsoft app registration. Microsoft's discovery document is given rather than fetched, so no test reaches
/// the internet.
/// </summary>
public sealed class SampleHostApp : WebApplicationFactory<Program>
{
    public const string BaseUrl = "https://sample.example.test";
    public const string Owner = "owner@example.test";
    public const string Friend = "friend@example.test";
    public const string MicrosoftClientId = "sample-client";
    public const string AuthorizationEndpoint = "https://login.microsoftonline.com/common/oauth2/v2.0/authorize";

    private readonly string _dataPath = Path.Combine(Path.GetTempPath(), "multiplex-sample-" + Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("Multiplex:PublicBaseUrl", BaseUrl);
        builder.UseSetting("Multiplex:DataPath", _dataPath);
        builder.UseSetting(AllowedPeople.Key, $"{Owner};{Friend}");
        builder.UseSetting(MultiplexIdentity.ClientIdKey, MicrosoftClientId);
        builder.UseSetting(MultiplexIdentity.ClientSecretKey, "sample-secret");
        builder.ConfigureTestServices(services =>
            services.Configure<OpenIdConnectOptions>(MultiplexIdentity.MicrosoftScheme, o => o.Configuration = new OpenIdConnectConfiguration
            {
                Issuer = "https://login.microsoftonline.com/{tenantid}/v2.0",
                AuthorizationEndpoint = AuthorizationEndpoint,
                TokenEndpoint = "https://login.microsoftonline.com/common/oauth2/v2.0/token",
            }));
    }

    /// <summary>A client that does not follow redirects, so a sign-in redirect can be inspected.</summary>
    public HttpClient Client() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    /// <summary>
    /// Signs <paramref name="email"/> in as Microsoft would have: admitted through the server's own allowlist check, and
    /// given the cookie the server itself issues. Returns the person and a <c>Cookie</c> header value.
    /// </summary>
    public async Task<(MultiplexPerson Person, string Cookie)> SignInAsync(string email)
    {
        var subject = $"72f988bf-86f1-41af-91ab-2d7cd011db47/{new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(email))):D}";
        var admission = await Services.GetRequiredService<PersonAdmission>()
            .AdmitAsync(new ExternalIdentity(MicrosoftAccounts.Provider, subject, email, EmailVerified: true, PersonalAccount: false), CancellationToken.None);
        var person = admission is Admission.Admitted a ? a.Person : throw new InvalidOperationException($"{email} was not admitted: {admission}");

        var options = Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(MultiplexIdentity.CookieScheme);
        var now = DateTimeOffset.UtcNow;
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(SiteClaims.Owner, person.Owner), new Claim("email", person.Email)], MultiplexIdentity.CookieScheme, "email", null));
        var ticket = new AuthenticationTicket(principal,
            new AuthenticationProperties { IssuedUtc = now, ExpiresUtc = now + options.ExpireTimeSpan, IsPersistent = true },
            MultiplexIdentity.CookieScheme);
        return (person, $"{options.Cookie.Name}={options.TicketDataFormat.Protect(ticket)}");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try
        {
            if (Directory.Exists(_dataPath)) Directory.Delete(_dataPath, recursive: true);
        }
        catch (IOException)
        {
            // A background sweep may still hold a file; the temp folder is cleaned by the OS.
        }
    }
}

public static class SampleHostClients
{
    /// <summary>A client that sends <paramref name="cookie"/> on every request.</summary>
    public static HttpClient WithCookie(this HttpClient client, string cookie)
    {
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        return client;
    }
}
