# Multiplex.Server

The host machinery of a [Multiplex](https://github.com/IntelliTect-dev/Multiplex) server, as a package. An ASP.NET Core
app references it to serve its own MCP services, with the same sign-in and OAuth that Multiplex uses. Multiplex itself
(`Multiplex.Web`) is this package plus its built-in services and the provider loader.

The package gives an app:

- **an OAuth 2.1 authorization server** for MCP clients such as Claude and ChatGPT: discovery, dynamic client
  registration, client ID metadata documents, PKCE, refresh-token rotation and revocation;
- **sign-in to the app itself** with Microsoft (personal or work accounts), an email allowlist, and one access gate
  in front of every request;
- **mirrored live site sign-in:** the person signs in on the site's own page, shown live, and the server keeps the
  encrypted session per person and site account. The **account index** lists the accounts a person has connected;
- **an MCP server per service** at `/{slug}/mcp`, stateless over Streamable HTTP, each listing only its own tools,
  with its own name, website and icon;
- **one Data Protection key ring** under `Multiplex:DataPath`, shared by everything above.

## A minimal host

```csharp
using Multiplex.Hosting;
using Multiplex.Server;
using Multiplex.Server.Identity;
using Multiplex.Server.SignIn;

var builder = WebApplication.CreateBuilder(args);

builder.AddMultiplexServer()
    .AddService(new MultiplexService("polarsteps", "Polarsteps", "https://www.polarsteps.com/")
        {
            SignIn = typeof(PolarstepsSignIn),   // an ISiteSignInDefinition
            Stage = ServiceStage.Beta,
            Warning = "Polarsteps may lock an account it sees automated.",
        },
        typeof(PolarstepsTools));               // [McpServerToolType] [McpEndpoint("polarsteps")]
builder.Services.AddSingleton<PolarstepsClient>(); // what the tools need

var app = builder.Build();
app.UseExceptionHandler("/error");
app.MapMultiplexServer();                       // middleware and endpoints; every page below needs sign-in

app.MapGet("/", async (HttpContext context, SiteAccountIndex accounts) =>
{
    var person = MultiplexIdentity.PersonOf(context.User);              // who is signed in
    var connected = await accounts.ListAsync(context.User, "polarsteps", context.RequestAborted);
    return Results.Text($"{person?.Email}: {connected.Count} Polarsteps account(s)");
});

app.Run();
```

`tests/Multiplex.Server.SampleHost` in the Multiplex repository is this, with one tool class and one page, and
`tests/Multiplex.Server.Tests` drives it.

## Public surface

| Member | What it does |
|---|---|
| `builder.AddMultiplexServer()` (also on `IServiceCollection`, with the configuration) | Registers everything above. Call it once. Returns a `MultiplexServerBuilder` |
| `MultiplexServerBuilder.AddService(service, toolTypes)` | Serves a `MultiplexService` (from `Multiplex.Hosting`) at `/{slug}/mcp`: requires a token there, adds its sign-in definition, and serves its tool classes. Refuses a service or tool class that does not fit, naming every problem |
| `MultiplexServerBuilder.UseIconFile(slug, file)` | Serves another PNG as a service's icon. By default it is `wwwroot/icons/{slug}.png` |
| `MultiplexServerBuilder.Services`, `.Configuration`, `.Mcp` | The app's services and configuration, and the MCP server for anything `AddService` does not cover |
| `app.MapMultiplexServer()` | Adds WebSockets, routing, the sign-in cookie, rate limits, the access gate and authorization, then maps `/healthz`, the OAuth endpoints, sign-out, each `/{slug}/mcp`, the icons, the connect pages and the hand-over pages. Call it after the app's exception handler and before its own pages |
| `MultiplexIdentity.PersonOf(user)` | The person signed in on a web request (`MultiplexPerson`: `Owner`, the stable user ID, and `Email`), or null |
| `SiteAccountIndex.ListAsync(user, site, ct)` | The site accounts that person has connected on one of the app's services; none when no one is signed in. `ListAsync(owner, site, ct)` and `FindAsync` take the user ID |
| `ServedServices` | The services served, their MCP paths and their icon files |
| `ServiceRules.ProblemsOf(service)` | Everything wrong with a `MultiplexService` on its own, the rules `AddService` enforces |

A tool reaches the person and account it acts for, and their session, through `Multiplex.Hosting`:
`SiteClaims.AccountOf(user)`, `ISiteSessionStore` and `ISiteSessionRefresher`. `ConfirmTokens` is registered too.

## Configuration

| Key | Description |
|---|---|
| `Multiplex:PublicBaseUrl` | The public origin clients reach the app at, such as `https://codi.tailnet.ts.net`. It is the OAuth issuer and the prefix of every resource. Required outside Development |
| `Multiplex:DataPath` | Folder for the encrypted stores and the key ring (in `keys`). Default `%LOCALAPPDATA%\Multiplex\data` |
| `Multiplex:Identity:Microsoft:ClientId`, `ClientSecret` | The Microsoft Entra app registration. Register `<PublicBaseUrl>/signin-microsoft` as its redirect URI |
| `Multiplex:Identity:AllowedEmails` | Who may sign in, separated by `;`. Empty lets no one in |
| `Multiplex:Identity:SignInLifetime`, `Multiplex:Auth:*` | Sign-in and connector lifetimes and rate limits |
| `SignIn:*` | The live sign-in browser: `Headless`, `MaxLiveBrowsers`, `AttemptTimeout`, `NoSandbox` and the rest |
| `Browser:ExecutablePath` | A system Chrome or Chromium for the live sign-in; unset downloads one |

Multiplex's README, "Signing in to Multiplex", covers the app registration and the allowlist in full.

## What it never does

- **It serves no service without sign-in.** A `/{slug}/mcp` that `AddService` did not add is refused (404), and a
  service served without a token registration stops the app at startup.
- **It never authorizes an MCP call with a web sign-in.** MCP calls need a bearer token for that endpoint, issued to a
  person still on the allowlist.
- **It keeps no per-session state.** A tool call works on any instance.
