# Multiplex.Hosting

The contracts a **Multiplex provider** builds on. A provider adds one or more services to
[Multiplex](https://github.com/IntelliTect-dev/Multiplex), each an MCP server for one website at `/{slug}/mcp`.

```csharp
[assembly: MultiplexProvider(typeof(ExampleProvider))]

public sealed class ExampleProvider : IMultiplexProvider
{
    public IReadOnlyList<MultiplexService> Services { get; } =
    [
        new("example", "Example", "https://www.example.com/")
        {
            SignIn = typeof(ExampleSignInDefinition),
            Stage = ServiceStage.Beta,
            Warning = "Example may lock an account it thinks is automated.",
            IconFile = "icons/example.png",
        },
    ];

    public void Register(IServiceCollection services, IConfiguration configuration) =>
        services.AddSingleton<ExampleClient>();
}

[McpServerToolType, McpEndpoint("example")]
public static class ExampleTools
{
    [McpServerTool(Name = "example_list_things")]
    public static Task<string> ListThings(ExampleClient client, CancellationToken ct) => client.ListAsync(ct);
}
```

A service that works without its site sign-in, but does more with one, sets `NeedsSiteAccount = false` and names its
`SignIn` (since 1.6). Connecting it offers the sign-in and "Use without signing in". `SiteClaims.AccountOf(user)` is null
until the person has signed in to the site, on any of their apps or on the home page, and the sign-in page says that
every app they connected can then use the account. A tool that needs the account
answers with `{IMultiplexAddress.BaseUrl}/connect/{slug}?p=direct`, where the person signs in without connecting again.
When the site ends the sign-in, the connection stays. Such a sign-in is on the site's own page, not a form
(`ISiteFormSignIn`).

A service whose tools act on several sites at once names them in `UsesSites` (since 1.5), such as
`UsesSites = ["polarsteps", "facebook"]` with `NeedsSiteAccount = false`. Each must be served by some provider.
Connecting the service asks the person to sign in to each site first, on that site's own page. The tools read those
sessions through `IUsedSiteSessions`, which gives only the calling person's accounts, and only on the declared sites.

A provider that reads a website's pages over plain HTTP also finds the shared pieces here: `SiteGate`
(one request in flight, spacing and daily caps), `RobotsRules`, `CircuitBreaker`, the site errors
(`SiteBlockedException`, ...), the robot-check hand-over contract (`ISiteHandOver`), `IMultiplexAddress` (this
server's public address, for links in a tool's answer) and `AddMultiplexDataProtection`. The built-in providers'
host pieces use them from `services/<Name>/src/<Name>.Multiplex/`.

Build it with `dotnet publish`, then install the output folder with Multiplex's `scripts/Add-MultiplexProvider.ps1`.
Multiplex refuses to start with a provider that breaks a rule, and says which and why:

- it references the same major version of `Multiplex.Hosting`, `ModelContextProtocol` and `PuppeteerSharp` as
  Multiplex, and no newer one;
- its tools serve only slugs it declares, and every tool name starts with its slug and an underscore;
- no slug is served by two providers;
- a service that acts on a site account names its sign-in definition; every service names its website and icon;
- every site a service uses (`UsesSites`) is served and has a sign-in of its own. So removing a built-in service that another one uses stops startup too.

The package is published to GitHub Packages (`https://nuget.pkg.github.com/IntelliTect-dev/index.json`).
