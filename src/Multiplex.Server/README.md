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
  encrypted session per person and site account. Passkeys (WebAuthn) are switched off in the sign-in browser, which
  cannot reach the person's own device, so sites fall back to a password with a phone prompt or code. The **account index** lists the accounts a person has connected;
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
app.MapMultiplexServer();                       // middleware and endpoints; the pages below are behind the access gate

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
| `MultiplexServerBuilder.AddCombinedConnection(slug, displayName, stage)` | Opt-in (#580): also serves one connection that holds every service, by default at `/all/mcp`. See "One connection for every service" |
| `CombinedConnection` | Each service as a person's combined connection sees it (`ServicesAsync`), and their switches (`SwitchAsync`), for the app's own page |
| `PersonSiteAccounts.OfAsync(owner, site, ct)` | Which of a person's accounts a service acts on when its connection names none: the one they last chose, else their only one |
| `DirectSignIn.PathFor(slug)` | The page where a person signs in to a served service's site with no client being connected. It returns to `/#service-{slug}` |
| `MultiplexServerBuilder.MoveSiteData(fromSlug, toSlug)` | A service's slug changed: when the server starts, moves each person's stored sign-ins (`users/{owner}/sites/{from}`) to the new slug, never deleting anything (a folder in the way is moved aside), and doing nothing when run again. Grants, tokens and pending authorizations for the old slug are revoked at start; the old address is 404, and its answer names the new one. A sign-in link (`DirectSignIn.PathFor`) with the old slug redirects. Startup fails unless the new slug is served, the old one is not, and no move chains or cycles |
| `MultiplexServerBuilder.UseIconFile(slug, file)` | Serves another PNG as a service's icon. By default it is `wwwroot/icons/{slug}.png` |
| `MultiplexServerBuilder.Services`, `.Configuration`, `.Mcp` | The app's services and configuration, and the MCP server for anything `AddService` does not cover |
| `app.MapMultiplexServer()` | Adds WebSockets, routing, the sign-in cookie, rate limits, the access gate and authorization, then maps `/healthz`, the OAuth endpoints, sign-out, each `/{slug}/mcp`, the icons, the connect pages, the Bitwarden settings pages and the hand-over pages. Call it after the app's exception handler and before its own pages |
| `MultiplexIdentity.PersonOf(user)` | The person signed in on a web request (`MultiplexPerson`: `Owner`, the stable user ID, and `Email`), or null |
| `SiteAccountIndex.ListAsync(user, site, ct)` | On a web request: the site accounts the signed-in person has connected on one of the app's services; none when no one is signed in. A tool call's user is its token, not a web sign-in, so a tool or a background job passes the owner (a tool call's `SiteClaims.Owner` claim) to `ListAsync(owner, site, ct)`; `FindAsync` takes it too |
| `ServedServices` | The services served, their MCP paths and their icon files |
| `ServiceRules.ProblemsOf(service)` | Everything wrong with a `MultiplexService` on its own, the rules `AddService` enforces |

## Who gets in

`MapMultiplexServer` puts one access gate in front of every request, the app's own pages included:

- **Open to anyone:** `/healthz`, `/.well-known/*`, `/oauth/register`, `/oauth/token`, `/oauth/revoke`, the
  Microsoft callback `/signin-microsoft`, `/signout`, and the service icons under `/icons`.
- **Every `/{slug}/mcp`** needs a bearer token for that endpoint, issued to a person still on the allowlist.
- **Every other path,** the app's own pages included, needs a person signed in with Microsoft; a browser is sent to
  sign in.
- **A request from the same machine is exempt** for pages, and for a service that needs no site account
  (`NeedsSiteAccount = false` and no `UsesSites`), which then acts on none. Same machine means a loopback connection with no `X-Forwarded-For` or `Forwarded`
  header, a loopback `Host`, and no `Origin` other than a loopback one. That is what lets a person use Multiplex on
  their own PC without signing in. So **a reverse proxy or tunnel on the same machine must add `X-Forwarded-For`**:
  without it, every request it forwards looks local and gets in. Connecting a service, and calling one that acts on
  a site account, always need sign-in.

A tool reaches the person and account it acts for, and their session, through `Multiplex.Hosting`:
`SiteClaims.AccountOf(user)`, `ISiteSessionStore` and `ISiteSessionRefresher`. `ConfirmTokens` is registered too.

A service whose tools act on several sites names them in `UsesSites` (#367). Its connect page lists those sites, each
signed in to on that site's own connect page, and offers "Allow" once every one has a session. Its tools read the
calling person's accounts and sessions on the declared sites, and no others, through `IUsedSiteSessions`. Startup fails
when a used site is not served or has no sign-in. Such a service acts for a person, so every call needs a token.

Every capture the host stores (a live sign-in, "Continue as", a refresh) passes its kind (`SiteCaptureKind`: `SignIn`,
`ContinueAs`, `Renewal`, `Requested`) to the site's `CaptureSnapshotAsync`, and is merged with the snapshot stored
before by the site's `MergeSnapshot` (default: the capture as it is; a merge that throws stores the capture as it is).
Both are default interface members since `Multiplex.Hosting` 1.2, so an older provider is unchanged.

Since 1.3, a sign-in may also name a `SignInGroup` (#439). Sites in one group share the person's browser profile
per account, as one browser would: a sign-in on one is offered as "Continue as" on the others, and a sign-out found
by one signs the account out of all. Every site in a group must give an account the same id. Every Google service
uses the group `google` (`GoogleSignIn` in Google.Web).

## One connection for every service

`AddCombinedConnection` serves `/all/mcp` beside the services' own addresses (#580). An agent adds it once and signs in
to Multiplex once. Its tools are those of the services the person has on:

- A service nobody switched is on when it can work: it needs no site sign-in, or the person is signed in to its site.
- Each call runs as it would on the service's own address, with claims for that one service and the person's own account.
- With several accounts on a site, the call is refused until the person chooses one. A chosen account that is gone is never
  replaced by another.
- A call to a service that is off, or whose site ended the sign-in, does nothing and answers with the page to open. The
  grant names no site account, so a site sign-out never ends the agent's connection.
- Site sessions come from the same store as the services' own connections: the person's Bitwarden project, or this server's
  encrypted files.

The server is stateless and cannot tell an agent that its tools changed, so a switch shows in the agent's next session.

## Sessions in a person's own Bitwarden

A person can keep their site sessions, and their sign-ins to assistants, in their own Bitwarden Secrets Manager project instead of on the server (#472).
It is an option per person, at `/account/bitwarden`. Everyone else keeps the server's store; nothing changes for them.
It covers every service at once. Each connect page says where the session is kept and links to the setting (#563).

- The person makes a project and a machine account with read and write access to it, in their own Bitwarden
  organization, and enters the machine account's access token and the organization id (or
  `<organization id>/<project id>` when the machine account sees more than one project). Bitwarden's US cloud only.
- The server checks the token with a test write, copies the person's sessions to the project, saves the link, and only
  then deletes the copied files. A failure changes nothing.
- The link is encrypted like the sessions and bound to the person. The access token is never shown again or logged.
- `ISiteSessionStore` then reads and writes that person's sessions in Bitwarden, as
  `multiplex/sessions/{slug}/{SHA-256 of the account id}`, on every call. A tool or service needs no change. A project
  that cannot be reached is an error, not a missing session, so the person is not sent to sign in again for nothing.
- Unlinking copies the sessions back to the server and leaves them in Bitwarden, where the person's PCs may use them.
  If Bitwarden cannot be reached, the person can unlink without copying and sign in to each site again.
- A value over Secrets Manager's 25,000-character limit is stored gzip-compressed (`multiplex-gzip:` and Base64).
- A sign-in that is not a site session, such as the one to an assistant (#550), is kept the same way: register it with
  `AddPersonalSecret` and read it with the keyed `PersonalSecretStore`. In Bitwarden it is `multiplex/agents/{agent}`,
  which no PowerShell module reads. Unlinking copies it back and removes it from Bitwarden, because no PC uses it.
- Secrets of the server itself (#567): an app that runs `ServerSecretsSync` for `--sync-secrets <owner's email> <set>`
  keeps them in that person's project as `multiplex/server/{set}/{NAME}`. It reads `NAME=value` lines and prints the
  lines with Bitwarden's values, so the host's files stay the working copy. The files alone work too.

## Configuration

| Key | Description |
|---|---|
| `Multiplex:PublicBaseUrl` | The public origin clients reach the app at, such as `https://codi.tailnet.ts.net`. It is the OAuth issuer and the prefix of every resource. Required outside Development |
| `Multiplex:DataPath` | Folder for the encrypted stores and the key ring (in `keys`). Default `Multiplex/data` in the user's local application data folder, the same folder Multiplex itself uses: an app on a machine that also runs Multiplex sets its own, or the two share sign-ins, sessions and keys |
| `Multiplex:Identity:Microsoft:ClientId`, `ClientSecret` | The Microsoft Entra app registration. Register `<PublicBaseUrl>/signin-microsoft` as its redirect URI |
| `Multiplex:Identity:AllowedEmails` | Who may sign in, separated by `;`. Empty lets no one in |
| `Multiplex:Identity:SignInLifetime`, `Multiplex:Auth:*` | Sign-in and connector lifetimes and rate limits |
| `SignIn:*` | The live sign-in browser: `Headless`, `MaxLiveBrowsers`, `AttemptTimeout`, `NoSandbox` and the rest |
| `Browser:ExecutablePath` | A system Chrome or Chromium for the live sign-in; unset downloads one |

Multiplex's README, "Signing in to Multiplex", covers the app registration and the allowlist in full.

## What it never does

- **It serves no service without sign-in.** A `/{slug}/mcp` that `AddService` did not add is refused (404), and a
  service served without a token registration, or whose sign-in definition signs in to another site, stops the app
  at startup.
- **It never authorizes an MCP call with a web sign-in.** MCP calls need a bearer token for that endpoint, issued to a
  person still on the allowlist.
- **It keeps no per-session state.** A tool call works on any instance.
