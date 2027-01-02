# Multiplex

Many services in one ASP.NET Core app, one per website or subject. Each service
is an MCP server at its own `/{name}/mcp` address, and its tools call that
website's own API. For what it's for, and the list of services, see the
[product overview](spec/product.md).

## At a glance

![Multiplex, page 1 of 2: what it is and what it gives you](docs/infographic/multiplex-1-overview.svg)

![Multiplex, page 2 of 2: the services, what each does and its status](docs/infographic/multiplex-2-services.svg)

For slides or email, use the PNG copies:
[page 1](docs/infographic/multiplex-1-overview.png) and
[page 2](docs/infographic/multiplex-2-services.png). To change the pages, see
[docs/infographic](docs/infographic/README.md).

## Overview

Multiplex hosts [Model Context Protocol](https://modelcontextprotocol.io) tools
over stateless Streamable HTTP. Each tool class names the service it belongs
to, so one deployment serves several separately addressable services, and an
MCP client connects only to the ones it needs.

A service calls the website's own API: the requests the site's pages send to
its server. A browser is only for what the API can't do, such as signing in,
which runs in Chromium (PuppeteerSharp).

The repository also carries the **web-api-discovery** skill, which records a
site's traffic and turns it into an API reference and, optionally, a .NET
wrapper. It's how a developer finds the API a service calls. It is
self-contained; see [`web-api-discovery/README.md`](web-api-discovery/README.md).

## Services

The list of services, with each one's address and status, is the catalog in
the [product overview](spec/product.md#services). Each service's own README
covers its tools and details. `/all/mcp` is one connection for every service, with
a switch for each on the home page (#580). The health check is at `/healthz`.

## Quick Start

Requires the .NET 11 SDK. The tests also need the .NET 10 runtime: the PowerShell modules and
the libraries they load stay on .NET 10, which PowerShell 7.6 runs on.

```powershell
git clone https://github.com/IntelliTect-dev/Multiplex.git
cd Multiplex
git config core.hooksPath .githooks   # once per clone -- see "Working with AI coding agents"
dotnet run --project src/Multiplex.Web --launch-profile http
```

Point an MCP client at a service's address, for example
`http://localhost:5190/amazon/mcp`. The first sign-in to a site downloads a
Puppeteer-managed Chromium unless `Browser:ExecutablePath` is set.

## Configuration

Signing in to a site runs in Chromium. Set this in `appsettings.json`, or as an
environment variable (`Browser__ExecutablePath`).

| Key | Default | Description |
|---|---|---|
| `Browser:ExecutablePath` | unset | A system Chrome/Chromium to drive. Unset downloads one managed by Puppeteer on first use |

### Signing in to Multiplex

Every page and every service needs sign-in, except `/healthz`, the OAuth
discovery and protocol endpoints, and requests made on the host itself
(pages, and services that act for no one, such as Amazon). People sign in with
Microsoft, personal or work account; only an email on the allowlist, verified
by Microsoft, gets in. Its first sign-in binds the address to that Microsoft
account. Claude and ChatGPT still connect through Multiplex's own OAuth
server; each connector belongs to the person who added it.

| Key | Description |
|---|---|
| `Multiplex:Identity:Microsoft:ClientId` | The Microsoft Entra app registration's Application (client) ID |
| `Multiplex:Identity:Microsoft:ClientSecret` | Its client secret. Set it on the host only; never commit it |
| `Multiplex:Identity:AllowedEmails` | Who may sign in, separated by `;` (or a JSON array): addresses (`pat@example.com`), or domains (`example.com` or `*@example.com`), which let in work or school accounts only; a personal account needs its exact address. Empty lets no one in |
| `Multiplex:Identity:SignInLifetime` | Optional. How long a Microsoft sign-in to Multiplex's pages lasts before Microsoft is asked again, as a TimeSpan (`7.00:00:00`, the default; a bare `7` also means 7 days). Fixed, not extended by use. A bad value stops the server at startup |
| `Multiplex:Auth:RefreshTokenLifetime` | Optional. How long a connector may go unused before it has to reconnect, as a TimeSpan (`90.00:00:00`, the default). Each use renews it. A value of zero or less stops the server at startup |

Set them on the host, never in the repository: on Windows as User
environment variables (`Multiplex__Identity__Microsoft__ClientId` and so on;
the installer shows the lines), then run the installer again; on a Linux
server in `~/multiplex/identity.env` (see below).

The app registration, once, in the Microsoft Entra admin center:

1. **Supported account types:** accounts in any organizational directory and
   personal Microsoft accounts.
2. **Authentication > Web:** a redirect URI `<public address>/signin-microsoft`
   for each address the host uses (the installer prints it), and
   `http://localhost:5190/signin-microsoft` for testing on the host.
3. **Token configuration > Add optional claim > ID:** `email` and `xms_edov`.
   A work or school account gets in only when `xms_edov` says its tenant
   verified the address. A personal account's address counts as verified
   (Microsoft proves it at sign-up and never sends `xms_edov` for them).
4. **Certificates & secrets:** a client secret. Note when it expires.

## Running it on a Linux server

`scripts/Deploy-MultiplexLinux.ps1` deploys Multiplex from this PC to a Linux
server over SSH, where it runs as two Docker containers (`deploy/linux`): the
server, with Google Chrome and a virtual display for the sign-in browsers, and
a Tailscale device named `multiplex` that serves it over HTTPS at
`https://multiplex.<your-tailnet>.ts.net`, to your tailnet and, through
Tailscale Funnel, to the internet. On the tailnet, the short address
`http://multiplex` also works: it redirects to the full HTTPS address.

```powershell
./scripts/Deploy-MultiplexLinux.ps1 -Target me@192.168.1.20
```

- **The server** needs an x64 processor (Google Chrome is built for x64 only on
  Linux), Docker with the Compose plugin, and an SSH user that may run `docker`.
  It must accept this PC's SSH key; if it asks for a password, add the key once:

  ```powershell
  Get-Content $HOME\.ssh\id_ed25519.pub | ssh me@192.168.1.20 "mkdir -p ~/.ssh && chmod 700 ~/.ssh && cat >> ~/.ssh/authorized_keys && chmod 600 ~/.ssh/authorized_keys"
  ```

- **The first deploy** prints a Tailscale link: open it and sign in to add the
  `multiplex` device to your tailnet. The tailnet must issue HTTPS certificates
  (Tailscale admin console, DNS page) and let the device use Funnel: the
  `funnel` node attribute, which Tailscale's default access controls give every
  member's devices. The deploy stops and says so when either is missing.
- **Sign-in** ([Signing in to Multiplex](#signing-in-to-multiplex)) is kept on
  the server in `~/multiplex/identity.env`, which you write yourself, mode 0600:
  `Multiplex__Identity__Microsoft__ClientId=...`,
  `Multiplex__Identity__Microsoft__ClientSecret=...` and
  `Multiplex__Identity__AllowedEmails=...`. The deploy never writes, reads or
  uploads it. After editing it, run `cd ~/multiplex && docker compose up -d` on
  the server (`docker compose up -d --force-recreate multiplex` if it does not
  restart). Register `https://multiplex.<your-tailnet>.ts.net/signin-microsoft`
  as a redirect URI. It is a plain file on disk, protected by its mode only.
- **The server's own secrets in Bitwarden** (#567, optional): once you linked your
  Bitwarden Secrets Manager project at `/account/bitwarden`, the server can keep the
  master copy of its own secrets there. Write `~/multiplex/jobs/secrets-sync.json`
  on the server, mode 0600, with your Multiplex email and the settings to keep:
  `{"owner":"you@example.com","files":{"identity.env":["Multiplex__Identity__Microsoft__ClientSecret"],"pushover.env":["PUSHOVER_APP_TOKEN","PUSHOVER_USER_KEY"]}}`.
  An hourly timer (`multiplex-secrets`) then stores each one as
  `multiplex/server/<file>/<setting>`, and writes a value you change in Bitwarden
  back to the file, restarts the server when it needs to, and tells you through
  Pushover. From then on, change these settings in Bitwarden, not in the file: the next
  run puts Bitwarden's value back. The files stay as the working copy, so the server and its jobs go on
  while Bitwarden is down. Without the settings file nothing changes: the files are
  the only store, and Bitwarden is not needed. On a new server, write
  `identity.env` by hand first, because you sign in before you can link Bitwarden.
  This does not protect the secrets from someone who controls the server.
- **Updating** is running the script again. Until the new image has built and the
  Tailscale device is up, the running server is left as it was. The server keeps
  the last three images (`docker image ls multiplex-server`); to go back to one of
  them, set `MULTIPLEX_IMAGE` in `~/multiplex/.env` on the server and run
  `docker compose up -d` in `~/multiplex`.
- **Deploying every build of main by itself** (#328): after the first deploy, run
  `./scripts/Install-MultiplexAutoDeploy.ps1 -Target me@192.168.1.20` once.
  After every green `ci` run on a push to main, the `deploy-image` workflow
  pushes the server image to `ghcr.io/intellitect-dev/multiplex-server` with a
  build-provenance attestation. A timer on the server checks every 5 minutes,
  verifies with cosign that this repository's `deploy-image.yml` on main built
  the new image before running anything from it, checks the installed providers
  with it, starts it, and puts the previous image back if `/healthz` or Chrome
  fails. Nothing reaches into the server. It needs cosign for the SSH user
  (`~/.local/bin/cosign`) and Docker's buildx plugin; the installer lists what
  is missing. Its log: `journalctl --user -u multiplex-auto-deploy`. An
  executable `~/multiplex/notify-failure`, if you add one, is called with a
  one-line message when a deploy fails. An image that fails is not retried
  until main moves on, or until you delete `~/multiplex/.auto-deploy-last`. A
  manual deploy runs until the next image from main. The compose files and the
  job itself come from the verified image, so whoever can push to main decides
  what runs on the server: main's branch protection is the gate. The check
  proves where an image was built, not that it is the newest; only workflows in
  this repository can move the `main` tag.
- **Chrome** is checked at the end of every deploy, started the way the TripIt
  sign-in starts it: as the server's own user, sandboxed, with a window on the
  virtual display (`deploy/linux/check-chrome.sh`). If it cannot start, the deploy
  says so, and how to go back to an earlier image: every site sign-in would fail.
- **Open to the internet, through Funnel.** Claude's web, phone and Desktop
  connectors and ChatGPT call from their own clouds, off your tailnet, so the
  device opens port 443, and only 443, with Tailscale Funnel. Funnel needs no
  incoming port on your network: Tailscale's relays hand each request to the
  device over its own outgoing connection, and the device ends the TLS. Add
  `https://multiplex.<your-tailnet>.ts.net/tripit/mcp` as a custom connector, or
  in Claude Code
  (`claude mcp add --transport http tripit https://multiplex.<your-tailnet>.ts.net/tripit/mcp`).
  On the tailnet or not, a web page sends you to the Microsoft sign-in, and an
  MCP call without a token gets 401.
- **Data** lives in the `multiplex_multiplex-data` Docker volume, readable by the
  container's own user only. Nothing moves over from a Windows install: its keys
  and browser sign-ins are encrypted to that Windows account, so connectors are
  added and sites signed in to again.

## Adding a service

Every service comes from a **provider** (#186). The built-in providers ship
with Multiplex and are served by default. Other providers are built in their
own repository and installed with a command, such as Multiplex Polarsteps,
built in the codi repository.

### A built-in provider

1. Find the website's API first, with the
   [web-api-discovery](web-api-discovery/README.md) skill. A service calls that
   API; the [product overview](spec/product.md) says where a browser fits.
2. Give the service its own folder, `services/<Name>/`: its client library and,
   as its own project, its host piece in `services/<Name>/src/<Name>.Multiplex/`,
   which references `src/Multiplex.Hosting`. Its tests go in
   `tests/Multiplex.Tests/Services/<Name>/`. `services/Amazon/` is the example.
3. Mark its tool class with `[McpServerToolType]` and `[McpEndpoint("<name>")]`.
   The host then serves that class's tools, and only those, at `/<name>/mcp`.
   A tool class without `[McpEndpoint]` stops the server from starting.
4. Write its provider in the host project and name it in
   `src/Multiplex.Web/Services/BuiltInProviders.cs` (and reference the project
   from `src/Multiplex.Web`): an `IMultiplexProvider` whose `MultiplexService` names the slug, display name,
   website and, for a service that acts on a site account, its sign-in
   definition (`NeedsSiteAccount = false` for one that acts for no one, or that also
   works without the sign-in it names), and
   whose `Register` adds what its tools need. Its icon is
   `wwwroot/icons/<name>.png`.
   A service that is not yet proven, such as one whose site may lock the
   account that uses it, sets `Stage = ServiceStage.Beta` and a one-line
   `Warning`. Everyone who connects it is warned first: on the connect page, on
   the home page, in its title ("(Beta)") and in what it tells the assistant.
   Moving it to Production is removing those two.
5. Write a README in its folder covering its tools, their inputs and outputs,
   how it reaches the site (its API, or the browser and why), its quirks, its
   risks and its tests.
6. Add one row for it to the catalog in the [product overview](spec/product.md#services).

### A provider from another repository

The provider references the `Multiplex.Hosting` package (its
[README](src/Multiplex.Hosting/README.md) has an example), names itself with
`[assembly: MultiplexProvider(typeof(...))]`, and gives every tool a name that
starts with its slug and an underscore. The package is published to GitHub
Packages by `.github/workflows/hosting-package.yml`. Reading it needs a token
even though this repository is public: a workflow elsewhere uses a classic
personal access token with `read:packages`. To work on both repositories at
once, `dotnet pack src/Multiplex.Hosting -o <folder>` and add that folder as a
package source.

Build it with `dotnet publish`, then install the output folder:

```powershell
./scripts/Add-MultiplexProvider.ps1 -Path <publish folder>                      # this PC
./scripts/Add-MultiplexProvider.ps1 -Path <publish folder> -Target me@server    # the Linux server
./scripts/Remove-MultiplexProvider.ps1 -Name <folder name> [-Target me@server]
```

The folder is copied to the providers folder beside the app (`~\.multiplex\providers`,
or `~/multiplex/providers` on the Linux server), so a deploy keeps it. Its name
is the provider's name. `Remove-MultiplexProvider.ps1 -Name amazon` removes a
built-in provider instead; it stays off across deploys until
`Add-MultiplexProvider.ps1 -Name amazon` adds it back.

Nothing changes until the server has checked the result. The new set of
providers is staged, the server loads and checks all of them with
`--check-providers`, and only then does it replace the folder in use and
restart. `Install-Multiplex.ps1` and `Deploy-MultiplexLinux.ps1` run the same
check on the new build before replacing the running server. A provider that
does not fit is refused with the reason, for example:

- it was built against a different major version, or a newer version, of
  `Multiplex.Hosting`, `ModelContextProtocol` or `PuppeteerSharp` than this
  Multiplex has;
- a tool's name does not start with its slug, or a tool serves a slug the
  provider did not declare;
- a slug is already served by another provider;
- it names no website or icon, or a service that acts on a site account names
  no sign-in definition.

`dotnet Multiplex.Web.dll --check-providers` prints what is loaded: each
built-in provider, each installed one and each one removed.

## PowerShell modules

Ten services also ship a PowerShell module: Amazon, Delta, GoogleFlights,
GoogleMaps, GoogleRecorder, Grammarly, Pushover, Trakt, TripIt and WhatsApp. Each needs PowerShell 7.6 or later. On a push to `main`,
[`psmodule-packages.yml`](.github/workflows/psmodule-packages.yml) publishes each
module whose sources or build settings changed since its last successful run to
the `IntelliTect-dev` GitHub Packages feed, versioned
`<major>.<minor>.<run number>` from its manifest. CI packs every module on each
pull request without publishing.

The feed needs a token with `read:packages`, even to read:

```powershell
$token = gh auth token   # after: gh auth refresh -s read:packages
$cred = [pscredential]::new('token', (ConvertTo-SecureString $token -AsPlainText -Force))
Register-PSResourceRepository -Name IntelliTect-dev -Uri https://nuget.pkg.github.com/IntelliTect-dev/index.json -Trusted -Priority 10
Install-PSResource -Name TripIt -Repository IntelliTect-dev -Credential $cred
```

To pack them locally: `./scripts/Publish-MultiplexPSModules.ps1 -BuildNumber 0`
(writes `out/psmodules`).

## Hosting Multiplex.Server in your own app

A provider can add only MCP tools. An app that needs more, such as its own
pages or a scheduler, hosts the server itself instead: it references
`src/Multiplex.Server` and gets everything Multiplex's own host machinery does.
That is the OAuth server Claude and ChatGPT connect through, the Microsoft
sign-in with its allowlist, the mirrored live site sign-in, and one MCP
endpoint per service. codi's server is the first such app (#231).

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.AddMultiplexServer()
    .AddService(new MultiplexService("sample", "Sample", "https://www.example.com/") { SignIn = typeof(SampleSignIn) },
        typeof(SampleTools));

var app = builder.Build();
app.MapMultiplexServer();   // the sign-in, OAuth, /healthz and /sample/mcp; the access gate covers the pages below
app.MapGet("/", async (HttpContext context, SiteAccountIndex accounts) =>
    Results.Text($"{(await accounts.ListAsync(context.User, "sample", context.RequestAborted)).Count} account(s)"));
app.Run();
```

`AddService` takes a `MultiplexService` from `Multiplex.Hosting`, the same
record a provider declares, and the tool classes marked
`[McpEndpoint("<slug>")]`. `SiteAccountIndex.ListAsync` gives the signed-in
person's accounts on the app's own sites. The app is configured as Multiplex
is (see [Signing in to Multiplex](#signing-in-to-multiplex)), with its own
`Multiplex:PublicBaseUrl` and `Multiplex:DataPath`; the default data folder is
Multiplex's own, so an app on a machine that also runs Multiplex sets its own.
Its pages get Multiplex's access rule: sign-in from anywhere but this machine.
A reverse proxy or tunnel on the same machine must therefore add
`X-Forwarded-For`, or every request it forwards looks local and needs no
sign-in; the package README's "Who gets in" has the whole rule. The package's
[README](src/Multiplex.Server/README.md) lists its whole public surface, and
`tests/Multiplex.Server.SampleHost` is a complete host: one tool class and one
page, referencing the package and nothing else.

`Multiplex.Web` is the same package plus the built-in services and the
provider loader: its `Program.cs` loads the providers, adds each service with
`AddService`, and calls `MapMultiplexServer`.

## Development and Testing

```powershell
dotnet build
dotnet test
```

| Variable | Effect |
|---|---|
| `MULTIPLEX_CHROMIUM` | Path to Chromium for the browser-driven tests (default `/usr/bin/chromium`). Without one they are skipped |
| `MULTIPLEX_LIVE_TESTS=1` | Also run the tests that call the real websites end to end, over plain HTTP. These are the tests that notice when a site changes its API or its pages |

The default Chromium path is Linux-only, so on Windows a bare `dotnet test`
skips the browser tests (site sign-in). Point it at Chrome:

```powershell
$env:MULTIPLEX_CHROMIUM = 'C:\Program Files\Google\Chrome\Application\chrome.exe'
```

Each service's README describes its own tests.

## Working with AI coding agents

This repository's AI instructions -- `CLAUDE.md`, `.github/copilot-instructions.md`,
`.github/agents/`, `.github/skills/`, `.github/instructions/` -- come from
[IntelliSDLC.ai](https://github.com/IntelliTect-Samples/IntelliSDLC.ai). Claude
Code and GitHub Copilot read them automatically; there is nothing to install.

**Once per clone**, turn on the commit guard:

```powershell
git config core.hooksPath .githooks
```

It refuses commits made on `main` or from the primary checkout. Work goes on a
feature branch in a worktree, linked to an issue, and merges through a pull
request:

```powershell
git worktree add .worktrees/<issue#>-<name> -b <type>/<issue#>-<name> main
```

**Which files you may edit:**

| Edit here | Do not edit here |
|---|---|
| `.github/instructions/project.instructions.md` -- this project's architecture, conventions and glossary | `CLAUDE.md`, `.github/copilot-instructions.md` |
| `CLAUDE.project.md` -- Claude-only additions (create it if you need it) | `.github/agents/*`, `.github/skills/*` |
| `.github/skills/project-<name>/` -- skills for this repository only | the generic `.github/instructions/*.instructions.md` |
| `README.md`, `docs/`, `.gitattributes`, `run.Tests.ps1`, `.github/workflows/copilot-setup-steps.yml` | `Pull-SDLC.ai.ps1`, `Cleanup-Worktree.ps1`, `Consolidate-Specs.ps1`, `Start-IssueAgent.ps1`, `.githooks/*` |

The right-hand files are overwritten by the next sync. (`run.ps1` is synced
too, but once you edit it the sync leaves your copy alone; put local behavior
in `run.project.ps1` instead.) To change one, change it
in IntelliSDLC.ai. To pull the latest shared instructions, run
`./Pull-SDLC.ai.ps1`; it opens a sync pull request.

**Claude Code users -- optional, once per clone:** `.claude/settings.json`
enables the IntelliSDLC.ai Claude Code plugin, which makes the shared skills
invocable here as `/intellisdlc:<skill>` (e.g. `/intellisdlc:behavior-first-testing`)
and adds the IntelliSDLC.ai global rules at session start. The committed
setting alone installs nothing (Claude Code may offer to when you first trust
the folder). To install it yourself, from this repository:

```powershell
claude plugin marketplace add IntelliTect-Samples/IntelliSDLC.ai
claude plugin install intellisdlc@intellisdlc-ai --scope project
```

To update it -- `--scope project`, because that is where it is installed:

```powershell
claude plugin marketplace update intellisdlc-ai
claude plugin update intellisdlc@intellisdlc-ai --scope project
```

If you already have the IntelliSDLC.ai global install (`Install-GlobalSkills.ps1`)
on that machine, do not install or accept the plugin -- it would load the same
skills and rules twice.

## Support

File an [issue](https://github.com/IntelliTect-dev/Multiplex/issues).
