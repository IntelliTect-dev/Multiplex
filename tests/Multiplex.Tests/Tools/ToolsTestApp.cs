using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Server;
using Multiplex.Server;
using Multiplex.Server.Auth;
using Multiplex.Server.SignIn;
using Multiplex.Server.Sites;
using Multiplex.Tests.Auth;

namespace Multiplex.Tests.Tools;

/// <summary>
/// The app with two test services the tools page can run (#410): <c>echo</c>, which acts on a person's site account,
/// and <c>echo-open</c>, which acts for no one. Their tools say whom they ran for, so a test sees which person and
/// account a run used.
/// </summary>
public sealed class ToolsTestApp : AuthTestApp
{
    public const string Slug = "echo";
    public const string OpenSlug = "echo-open";

    /// <summary>In place of Bitwarden, for a person who links it.</summary>
    internal SignIn.BitwardenStoreTests.FakeVaults Vaults { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<ISecretVaultFactory>();
            services.AddSingleton<ISecretVaultFactory>(Vaults);
            var served = (ServedServices)services.Single(d => d.ServiceType == typeof(ServedServices)).ImplementationInstance!;
            served.Add(new MultiplexService(Slug, "Echo", "https://echo.example.test/") { NeedsSiteAccount = true });
            served.Add(new MultiplexService(OpenSlug, "Echo Open", "https://echo.example.test/") { NeedsSiteAccount = false });
            services.AddMultiplexAuth(new ConfigurationBuilder().Build())
                .RequireAuthFor(Slug, "Echo", needsSiteAccount: true, websiteUrl: "https://echo.example.test/")
                .RequireAuthFor(OpenSlug, "Echo Open", needsSiteAccount: false, websiteUrl: "https://echo.example.test/");
            services.AddMcpServer().WithTools((IEnumerable<Type>)[typeof(EchoTools), typeof(EchoOpenTools)]);
        });
    }

    /// <summary>Gives <paramref name="owner"/> a saved <c>echo</c> account, as a sign-in to the site would.</summary>
    public Task AddAccountAsync(string owner, string accountId, string name = "Echo Account") =>
        Services.GetRequiredService<SiteAccountIndex>()
            .UpsertAsync(owner, new SiteAccount(Slug, accountId, [$"{accountId}@example.test"], name), CancellationToken.None);
}

public enum Shade
{
    Red,
    Green,
    Blue,
}

[McpServerToolType]
[McpEndpoint(ToolsTestApp.Slug)]
public static class EchoTools
{
    /// <summary>Whom the call ran for, as a tool reads it from the request (the way Multiplex's tools do).</summary>
    public static object? Caller(IHttpContextAccessor http) =>
        SiteClaims.AccountOf(http.HttpContext?.User) is { } a ? new { owner = a.Owner, site = a.Site, account = a.AccountId } : null;

    [McpServerTool(Name = "echo_whoami"), Description("Says whom it runs as.")]
    public static string WhoAmI(IHttpContextAccessor http, [Description("Said back.")] string note) =>
        JsonSerializer.Serialize(new { caller = Caller(http), note });

    [McpServerTool(Name = "echo_fail"), Description("Always fails.")]
    public static string Fail() => throw new InvalidOperationException("broken");

    [McpServerTool(Name = "echo_session"), Description("Says the stored session of the account it runs as.")]
    public static async Task<string> Session(IHttpContextAccessor http, ISiteSessionStore sessions, CancellationToken ct)
    {
        var a = SiteClaims.AccountOf(http.HttpContext?.User) ?? throw new ModelContextProtocol.McpException("No account.");
        return await sessions.GetAsync(a.Owner, a.Site, a.AccountId, ct) ?? "none";
    }

    [McpServerTool(Name = "echo_ended"), Description("Finds the account signed out, as a site's refresh does.")]
    public static async Task<string> Ended(IHttpContextAccessor http, SiteAccountIndex accounts, IGrantRevoker grants, CancellationToken ct)
    {
        var a = SiteClaims.AccountOf(http.HttpContext?.User) ?? throw new ModelContextProtocol.McpException("No account.");
        await accounts.RemoveAsync(a.Owner, a.Site, a.AccountId, ct);
        await grants.RevokeAccountAsync(a.Owner, a.Site, a.AccountId, ct);
        throw new ModelContextProtocol.McpException("Your Echo session has ended. Reconnect the Echo connector.");
    }

    [McpServerTool(Name = "echo_shapes"), Description("Says its arguments back.")]
    public static string Shapes(
        [Description("Some text.")] string text,
        int count,
        double ratio,
        bool flag,
        Shade shade,
        Shade[] shades,
        string[] tags,
        bool? maybe = null,
        Dictionary<string, int>? extra = null) =>
        JsonSerializer.Serialize(new { text, count, ratio, flag, shade = shade.ToString(), shades = shades.Select(s => s.ToString()), tags, maybe, extra });

    [McpServerTool(Name = "echo_delete"), Description("Deletes a thing, after a preview and a confirm.")]
    public static string Delete(IHttpContextAccessor http, ConfirmTokens tokens, string target, string? confirm_token = null)
    {
        var a = SiteClaims.AccountOf(http.HttpContext?.User) ?? throw new ModelContextProtocol.McpException("No account.");
        var key = $"{a.Owner}/{a.AccountId}";
        var arguments = new Dictionary<string, string?> { ["target"] = target };
        if (string.IsNullOrEmpty(confirm_token))
        {
            return JsonSerializer.Serialize(new
            {
                confirmation_required = true,
                nothing_changed = true,
                preview = $"Would delete {target}.",
                confirm_token = tokens.Issue(key, "echo_delete", arguments),
            });
        }
        tokens.Redeem(confirm_token, key, "echo_delete", arguments);
        return $"Deleted {target} for {a.AccountId}.";
    }
}

[McpServerToolType]
[McpEndpoint(ToolsTestApp.OpenSlug)]
public static class EchoOpenTools
{
    [McpServerTool(Name = "echo_open_whoami"), Description("Says whom it runs as, on a service that uses no site account.")]
    public static string WhoAmI(IHttpContextAccessor http) =>
        JsonSerializer.Serialize(new
        {
            owner = http.HttpContext?.User.FindFirst(SiteClaims.Owner)?.Value,
            account = http.HttpContext?.User.FindFirst(SiteClaims.AccountId)?.Value,
        });
}
