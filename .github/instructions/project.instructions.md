---
description: 'Project-specific instructions and conventions. Edit this file in the consuming project; it is never overwritten by Pull-SDLC.ai.ps1.'
applyTo: '**/*'
---

# Project Instructions

## Project Overview

Multiplex is an ASP.NET Core web app that hosts several **services**, one per
website, each a Model Context Protocol (MCP) server at its own `/{slug}/mcp`
endpoint. A service calls its website's own (undocumented) API, found with the
`web-api-discovery` skill; a browser is only for what the API can't do, such as
signing in. One service reads pages instead: Amazon, which has no data calls for search
or product details, reads Amazon's pages over plain HTTPS with no browser. The repository also carries the self-contained
`web-api-discovery` skill under `web-api-discovery/`. The product overview,
with the catalog of services, is `spec/product.md`.

## Architecture

- `src/Multiplex.Web/Program.cs` -- composition root: Razor Pages, the
  providers, and `Multiplex.Server` (`AddMultiplexServer`, then
  `MapMultiplexServer`). It holds no host machinery of its own.
- `src/Multiplex.Server/` (#231) -- the host machinery, as a package another
  ASP.NET Core app can host (codi's server is the first): `Auth/` (the OAuth 2.1
  server), `Identity/` (Microsoft sign-in, the allowlist and `AccessGate`),
  `SignIn/` (mirrored live site sign-in, the encrypted sessions and the public
  `SiteAccountIndex`), `Mcp/` (per-slug routing and `serverInfo`), `HtmlSites/`
  (the hand-over pages), the health check at `/healthz`, and the MCP server over
  **stateless** Streamable HTTP (no `Mcp-Session-Id`, so it runs behind a load
  balancer without sticky sessions). Entry points: `AddMultiplexServer`,
  `MultiplexServerBuilder.AddService` and `MapMultiplexServer`
  (`MultiplexServer.cs`); its README lists the public surface.
  `tests/Multiplex.Server.SampleHost` is a host built on it alone, driven by
  `tests/Multiplex.Server.Tests`.
- **Providers (#186).** Every service comes from a provider: an
  `IMultiplexProvider` named by `[assembly: MultiplexProvider(typeof(...))]`.
  The built-in ones are in `Services/BuiltInProviders.cs`; installed ones are
  the subfolders of `Multiplex:Providers:Path` (each one `dotnet publish`
  output), built in other repositories: Polarsteps in codi, Google Photos in
  MemoryVault (#445; it builds against `services/Google/src/Google.Web` from this
  repository's source, so keep Google.Web backward compatible). `Providers/ProviderCatalog.cs` loads
  both kinds, checks them (`Providers/ProviderRules.cs`, and
  `Multiplex.Server`'s `ServiceRules` for each service) and registers each
  service with `MultiplexServerBuilder.AddService` (its sign-in and sign-in
  definition), then the provider's own services and its tools. `Providers/ProviderAssemblies.cs` loads an installed provider into the
  default load context with one resolver per folder, so the host's copy of a
  shared library always wins. `--check-providers` loads and checks them all and
  exits; the scripts and deploys run it before changing the running server.
- `src/Multiplex.Hosting/` -- the contracts a provider builds on, published as
  the `Multiplex.Hosting` package (`.github/workflows/hosting-package.yml`):
  `IMultiplexProvider`, `MultiplexService`, `McpEndpointAttribute`,
  `ISiteSignInDefinition`, `SiteAccount`, `ISiteSessionStore`,
  `ISiteSessionRefresher`, `SiteCaptureKind`, `SiteClaims`, `ConfirmTokens`, `ServiceStage`
  (1.2: the capture kind and `ISiteSignInDefinition.MergeSnapshot`, #370; 1.6: a `SignIn` that is optional, #579). Its
  assembly version is what the version rule compares: raise the minor version
  when the contracts gain something, the major one for a breaking change.
- `src/Multiplex.Server/Mcp/McpEndpointRouting.cs` -- every service added is mapped to
  `/<slug>/mcp`, and each request's tool list is scoped to the tools whose
  `[McpEndpoint("<slug>")]` is the endpoint it arrived on.
  `Mcp/CombinedConnection.cs` (#580) serves `/all/mcp`, every service a person has on: a call there runs with the claims of
  the tool's own service, and `SignIn/PersonSiteAccounts.cs` is the one rule for which of the person's accounts it uses.
  `Mcp/ServiceIdentity.cs` gives each endpoint its own `serverInfo`: title,
  website and icon (`wwwroot/icons/<slug>.png`, served at `/icons/<slug>.png`
  and open without sign-in).
- `Services/<Name>/` -- the host piece (tool class, registration, README) of a
  built-in service not yet moved to `services/<Name>/`: Google Flights and Delta.
  Its tests and saved pages are in `tests/Multiplex.Tests/Services/<Name>/`.
- `services/<Name>/` -- one folder per provider (the owner's decision in #83):
  its client library, PowerShell module, scrubbed references, protocol docs and
  tests, and its host piece as its own project, `services/<Name>/src/<Name>.Multiplex/`:
  tool classes, registration, sign-in definition, provider class, README, and for a
  service that reads pages a `*Page` class holding that site's DOM knowledge, e.g.
  `services/Amazon/src/Amazon.Multiplex/AmazonSearchPage.cs`. TripIt, LinkedIn,
  Amazon, Google Maps, Google Recorder, Google Takeout, Grammarly and WhatsApp are laid out this way; Multiplex.Web references their projects and names
  their providers in `Services/BuiltInProviders.cs`. Their tests are still in
  `tests/Multiplex.Tests/Services/<Name>/`. Google Flights, Delta and Pushover have their
  libraries here and their host pieces still in the web app.
- `tests/Multiplex.Tests/` -- xUnit: `WebApplicationFactory<Program>`
  integration tests, HTML-fixture parsing tests, and opt-in browser and live
  tests. `tests/Multiplex.FakeProvider/` and `tests/Multiplex.BadProvider/`
  stand in for providers from other repositories (CI cannot build codi or MemoryVault); the
  test build copies them to `test-providers/good/fake` and `test-providers/bad/bad`.
- `web-api-discovery/` -- PowerShell + Node skill with its own Pester suites and
  its own CI workflow (`.github/workflows/web-api-discovery.yml`), which runs
  from that folder.

## Tech Stack

| Layer | Technology |
|---|---|
| Language/Runtime | C# / .NET 11 for the server and its tests; .NET 10 for the PowerShell modules, the libraries they load and the published packages (`Multiplex.Server` is built for both), because PowerShell 7.6 and providers in other repositories run on it (#508) |
| Web framework | ASP.NET Core, Razor Pages |
| MCP | `ModelContextProtocol.AspNetCore` |
| Browser automation | PuppeteerSharp (Chromium) |
| HTML parsing | AngleSharp |
| Testing | xUnit, `Microsoft.AspNetCore.Mvc.Testing` |
| Skill tooling | PowerShell 7 + Pester, Node.js 20 (`web-api-discovery/`) |

## Build, Test, Format

```bash
dotnet build
dotnet test
dotnet format
```

- Browser-driven tests (`[ChromiumFact]`) need Chromium: set
  `MULTIPLEX_CHROMIUM` to its path (default `/usr/bin/chromium`). Without it they
  are skipped.
- Live tests (`[LiveHttpFact]`, or a service's own such as `[GoogleFlightsLiveFact]`)
  hit the real site over plain HTTP and run only with `MULTIPLEX_LIVE_TESTS=1`.
- `web-api-discovery/` suites run from that folder; see its README.
- Each test process gets its own temp folder,
  `<temp>/multiplex-test-runs/<run>-<pid>-<id>`, and `Path.GetTempPath()` returns
  it. The next run deletes it, so a failed run's files stay until then (#524).
  See `tests/Shared/TestRunTempFolder.cs`.

## Run / Debug

```bash
dotnet run --project src/Multiplex.Web --launch-profile http
```

Serves on `http://localhost:5190`; MCP endpoints at `/<slug>/mcp`.

Browser-driven tests need `MULTIPLEX_CHROMIUM` on Windows (the default path is
Linux-only), e.g. `C:\Program Files\Google\Chrome\Application\chrome.exe`.

## Push, PR and Merge -- Owner's Standing Rule

The owner's standing instruction for every agent in this repository: **push,
open the pull request, and merge once CI is green, without asking first.**
This restates the standing authorization in `CLAUDE.md` and keeps all of its
gates; do not ask per PR.

1. **Push** the feature branch (from a worktree, never `main`) once the work is
   committed and local build and tests pass.
2. **Open the PR** right away, ready for review (not a draft), linked to its
   issue with `Closes #<n>`.
3. **Merge when CI is green** and the independent review in `CLAUDE.md`
   (**Reviewer != Author Model**) has passed, with the reviewer's model recorded
   and every review thread resolved:
   `gh pr merge <n> --rebase --delete-branch`. Then close the issue, clean up
   the worktree, and report. The report replaces the permission prompt.
   Record the review in the PR first, in a command of its own. Then run the
   merge alone, and say in the command's description which conditions hold:
   that CI passed on the latest commit (hosted, or the Local CI Fallback run)
   and that the review is recorded. Say only what is true, because a permission
   check refuses a merge whose conditions it cannot see. The owner's answer of
   2027-01-02 to "May I merge?" covers every later PR that meets this rule and
   none of the exceptions below: "always, don't ask."

The exceptions still apply. **Stop and ask only when:**

- the PR or its issue carries the `hold` label, or is otherwise explicitly held;
- hosted CI ran and failed (that is red, not green), unless the identical
  failure is shown in the PR to be pre-existing on `main`. When hosted CI cannot
  run at all, follow **Merging a Finished PR Is Pre-Authorized** in `CLAUDE.md`
  and **Local CI Fallback** below;
- the reviewer's model is not recorded;
- the PR belongs to another session or another author;
- the change is outside the approved design and needs an owner decision.

## Local CI Fallback

When hosted CI cannot run at all (billing block, quota, outage), run the
checks on these machines, in this order, and merge on a passing run. The
passing run satisfies the CI gate; the independent review and the other gates
in the standing rule above still apply. The owner set this list (issue #443).
It is the committed developer confirmation that **Hosted CI that cannot run is
not "CI red"** in `CLAUDE.md` asks for, so do not ask again each time.

1. xr12 (`xr12-claude`).
2. Dakar -- report-on-use. Use it only when xr12 is blocked. The owner expects
   this to be rare.

On each machine:

- Check out the PR's head commit cleanly.
- Run every step of the `ci / build and test` job in
  `.github/workflows/ci.yml`, in its order. Do not copy the steps into this
  file; the job is the list.
- Make sure the job's guards hold, because a hand run can skip them silently:
  - `MULTIPLEX_CHROMIUM` points at an installed browser, and
    `& $env:MULTIPLEX_CHROMIUM --version` succeeds. Without it the
    `[ChromiumFact]` tests skip and still pass.
  - pwsh is 7.6 or later.
  - The Pester step fails on any failed or skipped test, or on zero passed.

Then:

- Name the machine in the PR and paste its output, with real counts. Quote the
  error GitHub showed for this PR's head commit.
- When a run used Dakar, pass or fail, say so in a numbered Results item of the
  end-of-turn report and in the PR next to that run's output.
- A machine is blocked when the run cannot start or cannot finish there. A run
  that finishes with failures is a failed check: fix it, do not move to Dakar.
- If both machines are blocked: do not merge. List the PR under **Needs you**
  with what blocked each machine.

## Key Conventions

- **Call the site's API, not its pages.** Find the API with the
  `web-api-discovery` skill first; use the browser only for what the API can't
  do (such as signing in).
- **Which capture profile to record in** (#384, #387, #419). With no
  `-Profile`, recordings use the minimal profile
  (`%LOCALAPPDATA%\har-capture\profile-clean`): only Bitwarden and Claude in
  Chrome. It also holds the personal Gmail test account for Gemini recordings;
  the Gemini recording launcher passes `-Profile clean`, the same profile.
  `-Profile mark@michaelis.net` records as the owner's michaelis.net Chrome
  profile: on DAKAR that is "Profile 1" in `%LOCALAPPDATA%\har-capture\profile`,
  with all his synced extensions and sign-ins. `-Profile blank` has no
  extensions. Use an email or another `-Profile` only when the owner asks. If
  the profile is already open in a capture Chrome, tell the owner and ask.
- **No browser without the owner's approval.** No service uses a browser by default. Any
  browser use needs the owner's approval for that provider and that use case. The rule and
  the approvals given so far are on issue #96. **Polarsteps**: the owner approved its
  mirrored live browser sign-in on 2026-11-28, the same as TripIt's: the person signs in on
  Polarsteps' own page shown live, and the password never reaches Multiplex. **Google Maps
  connector (signed in, `/googlemaps/mcp`; "Google Maps - Signed In" before #371): Google sign-in and session renewal,
  approved by the owner 2026-12-06** (the mirrored live browser on Google's own sign-in page, for that connector only;
  the signed-out Google Maps - No Sign-In connector still uses no browser); **and reading the person's list of saved lists,
  approved by the owner 2026-12-09 (#370)**: Google Maps' own page in the server's browser makes the lists call, at a live sign-in
  or "Continue as", then at most once a day on a query, or at most once an hour when asked (`googlemaps_refresh_lists`),
  never at a plain session renewal (the service never computes or replays Google's BotGuard key). **Google Flights:
  the Date grid and Price graph only, approved by the owner 2026-12-20 (#464, N92 option 1)**: Google's own search page,
  in the server's Chrome, with a window, on a throwaway profile, makes its own calendar request when its "Date grid" or "Price graph" button is pressed, and the service reads
  that answer; no sign-in. Flight search, return flights and airport lookup stay plain HTTPS, and the service never
  sends the calendar requests itself or computes Google's BotGuard token. On in
  the server since #469 (owner, 2026-12-23), at most one read per 15 minutes and none for hours after a refusal; a
  browser's bot check never starts the flight-search cool-down. The PowerShell module opens no browser. **Google Recorder:
  Google sign-in and session renewal, approved by the owner 2026-12-25 (#532)**, the same as Google Maps'; every recording is
  read over plain HTTPS. **Google Takeout: Google sign-in and session renewal, and starting exports, approved by the owner
  2026-12-27 (#558)**: exports are listed, followed and canceled over plain HTTPS; only Google's own page in the server's browser
  may start one, when the person asks for it, because that call carries a BotGuard token, which the service never computes, copies or
  replays. Downloads stay with the person, because Google asks for their passkey. **Add to Gemini: Google
  sign-in and session renewal, approved by the owner 2026-12-26 (N144, #316)**, the same as Google Maps'; every call to Gemini is
  plain HTTPS. **WhatsApp: linking with the QR code, reading, searching, getting media and sending, approved by the owner
  2027-01-02 (N163 option 1, #594)**: everything runs in WhatsApp Web's own page in the server's browser, because WhatsApp has no API for a
  personal account; the WhatsApp PowerShell module does the same in Chrome on the person's own computer. **Facebook and Instagram are not approved
  yet** for any browser use.
- **A site with pages but no API** is read over plain HTTP: an honest user agent, the site's
  robots.txt obeyed, every request through a `SiteGate`, and a stop at any block. The
  shared pieces (`SiteGate`, `RobotsRules`, `CircuitBreaker`, the site errors and the
  hand-over contracts) are in `src/Multiplex.Hosting/`; the hand-over pages are in
  `src/Multiplex.Server/HtmlSites/`; `services/Amazon/` is the example.
- **New service = new folder, from a provider.** A static class with
  `[McpServerToolType]` and `[McpEndpoint("<slug>")]` in
  its own project, `services/<Name>/src/<Name>.Multiplex/`, with a README there,
  its provider class beside it, and the provider named in
  `src/Multiplex.Web/Services/BuiltInProviders.cs` (`new MultiplexService("<slug>", "<Display name>",
  "https://<site>/")`). A tool class without `[McpEndpoint]`, or serving a slug no
  provider declares, stops startup. Add one row for it to the catalog in
  `spec/product.md`.
- **A provider from another repository** references the `Multiplex.Hosting`
  package, gives every tool a name starting with `<slug>_`, ships its icon in
  its folder (`IconFile`), and is installed with `scripts/Add-MultiplexProvider.ps1`
  (removed with `Remove-MultiplexProvider.ps1`). Its code is never committed here.
- **A service that is not yet proven is Beta** (#172): its `MultiplexService`
  sets `Stage = ServiceStage.Beta` and a one-line `Warning` (for example, that
  the site may lock the account). Polarsteps, Facebook and Instagram are Beta. It is not limited to certain people; everyone who
  connects it is warned first, on the connect page and the home page, in its
  `initialize` instructions and title, and in its resource metadata. Production
  is the default and shows no warning.
- **Every service carries its website's icon** (#135). Find it as Phase 1 of
  the `web-api-discovery` skill says: what the site itself declares
  (`<link rel="icon">`, `apple-touch-icon`, the web app manifest), the largest
  square PNG, an SVG-only icon rasterized to a PNG, then fitted to a 256x256
  PNG of at most 10 KB (#138). Never draw one or take another site's. Save it
  as `src/Multiplex.Web/wwwroot/icons/<slug>.png` and write its source URL in
  the service's README under **Icon**. The service then names its title,
  website and icon in its `serverInfo` (`src/Multiplex.Server/Mcp/ServiceIdentity.cs`), which a
  client that reads it shows instead of a placeholder; `ServiceIdentityTests`
  fails for a service without them, or with an icon ChatGPT could not take.
  **ChatGPT does not take the icon from `serverInfo`** for an existing app
  (its Refresh tools kept the placeholder, 2026-11-24). It shows the icon
  uploaded in its "Add custom MCP server" form (PNG, at most 10 KB, best at
  256x256), so upload `/icons/<slug>.png` there when adding a service. An
  existing app's icon has no edit control (openai/openai-apps-sdk-examples#232):
  to change it, delete the app and add it again, which means connecting it
  again.
- **Keep the server stateless.** No per-session state; a tool call must work on
  any instance.
- **Site knowledge lives in the `*Page` class**, not in the tool. Selectors and
  parsing there are testable against saved HTML in
  `tests/Multiplex.Tests/Services/<Name>/Fixtures/`.
- **Report "not found" with `McpException`** and a message naming the input, so
  the client sees a tool error rather than a crash.

## Service descriptions

AI assistants pick and call Multiplex tools from their descriptions alone, so the
description text is part of the feature. A service shows the same operations
three ways (the C# client, the PowerShell commands and the MCP tools), and they
must say the same thing (#305).

- **One `public static class <Service>Docs`** in the service's client library
  (`services/<Name>/src/<Name>/<Name>Docs.cs`; a service with no client library,
  only a Multiplex project, keeps it there: `services/<Name>/src/<Name>.Multiplex/<Name>Docs.cs`)
  holds every description an AI or a person reads: each MCP tool's and parameter's `[Description]`, each cmdlet's
  `[Description]` and `HelpMessage`, and the `[Description(<Service>Docs.X)]` on
  the C# client method behind each tool (the tool's own text when the method does
  what the tool does; a client-only entry when it does only part of it). A host
  refers to it as `Docs.X` through `using Docs = <Namespace>.<Service>Docs;`, or
  as `<Service>Docs.X`; no other form (no `using static`, no nested groups).
- **Hosts define no description text of their own**: no string literal, no
  concatenation, no host-local constant, and no `*Docs` class of their own. Text
  only one host needs (such as the `confirm_token` parameter of a two-step tool,
  or a cmdlet's wording where it differs from the tool's) goes in the Docs class
  too, named for what it describes.
- **Every public Docs constant is used** by a `[Description]` or `HelpMessage`
  outside the Docs file. A fragment only composed into other constants is
  `private`; remove a constant nothing reads.
- **A PowerShell module's MAML help is generated** from the cmdlets' Docs text
  (`MamlHelp.Generate()`); regenerate the committed help file when the text
  changes, or its Pester test fails.
- **`ServiceDocsSyncTests`** (in `tests/Multiplex.Tests/Services/`) parses every
  `.cs` under `services/*/src` and `src/Multiplex.Web/Services` and fails, naming
  `file:line`, on a `[Description]` or `HelpMessage` that is not a `*Docs`
  member; on a `*Docs` class that is nested or not at
  `services/<Name>/src/<Name>/<Name>Docs.cs` (or its Multiplex project when there is
  no client library); and on an unused public Docs
  constant. It does not check that every tool, parameter, cmdlet or client
  method has a description at all: review does. Every service is migrated,
  so its allowlist of files not migrated yet is empty. Never add a file to it:
  move the text into the Docs class instead.

### Reviewing service descriptions

Code review and the independent review read the Docs text as AI-facing text, not
as comments. Each tool description must say:

- **what it does and when to use it**, and which tool to use instead when it is
  the wrong one;
- **whose data** it returns or changes (the signed-in person only, or others
  too) and the default;
- **each parameter's** format, units, valid values and default;
- **what comes back**, what an empty result means, and how paging works;
- **side effects**: read-only, or what it really changes, and any confirm step;
- **chaining**: which tool's output feeds which input.

A missing item is an Important finding for a new or changed tool.

## Domain Glossary

- **Provider** -- what adds services to Multiplex: built in (ships with it,
  served by default unless removed) or installed (built in another repository,
  added with `Add-MultiplexProvider.ps1`). Say "provider", not "add-on".
- **Service** -- one MCP server that Multiplex hosts for one website, in its own
  `Services/<Name>/` folder: a server to the AI agent, a client of the website.
  Say "service", not "server", for these; keep "MCP server" for the protocol
  role.
- **Endpoint / slug** -- the `<slug>` in `/<slug>/mcp`; one service's address.
- **Tool** -- an MCP tool method (`[McpServerTool]`) on a tool class.
- **Page class** -- the `*Page` static class that knows one website's DOM.
- **Live test** -- a test that hits the real website; opt-in only.

## External Dependencies & Secrets

- amazon.com and its image host (public, signed out, no credentials) for the Amazon service.
- Google Flights' search pages and airport lookup on `www.google.com` (public,
  no credentials, direct HTTPS) for `/google-flights/mcp`. Google can refuse a
  whole network for hours: keep the client's pacing and refusal cool-down, and run
  its live tests sparingly (`services/GoogleFlights/NOTES.md`).
- Google Maps' own web endpoints on `www.google.com` (place search, place details, the
  reviews RPC and directions; public, signed out, no cookies, direct HTTPS) for
  `/googlemaps-noauth/mcp`. Pause on any refusal, as for Google Flights
  (`services/GoogleMaps/src/GoogleMaps.Multiplex/README.md`).
- The same Google Maps endpoints signed in, plus the saved-list endpoints (`/maps/preview/entitylist/*`; the list of lists,
  `/locationhistory/preview/mas`, only through Google's own page in the server's browser, #370), with the person's stored
  Google session and `authuser=<their email>`, for `/googlemaps/mcp` (`/googlemaps-signedin/mcp` before #371). Sign-in and
  renewal are the mirrored browser on `accounts.google.com`; changes are never retried.
- Google Recorder's own web calls (`recorder.google.com/clientconfig`, the PlaybackService at
  `pixelrecorder-pa.clients6.google.com` and the audio at `usercontent.recorder.google.com`), with the person's stored Google
  session, for `/googlerecorder/mcp` and the GoogleRecorder PowerShell module (`services/GoogleRecorder/README.md`).
- Google Takeout's own web calls (`takeout.google.com`, the page and its `batchexecute` calls), with the person's stored Google
  session, for `/googletakeout/mcp` (`services/GoogleTakeout/README.md`). A cancellation is never retried.
  Starting an export happens only in Google's own form in the server's browser, and only the confirmed request may leave it.
  Before it, `api.pushover.net` gets a notice for the owner's phone, with the keys of the scheduled jobs (`~/multiplex/pushover.env`).
- WhatsApp Web's own page (`web.whatsapp.com`) in the server's browser, for `/whatsapp/mcp`, and in the person's Chrome for the WhatsApp
  PowerShell module (`services/WhatsApp/README.md`). The browser profile is the sign-in. Reading opens no chat, and a message is sent
  once, only after a confirm step, and never retried.
- Grammarly's guest-token service (`auth.grammarly.com`) and its checker WebSocket
  (`wss://capi.grammarly.com/fpws`; public, no account, no cookies) for
  `/grammarly/mcp`. Pause on any refusal, as for Google Maps
  (`services/Grammarly/src/Grammarly.Multiplex/README.md`). `/grammarly-pro/mcp`
  uses the signed-in checker (`wss://capi.grammarly.com/freews`) with only the
  person's `grauth` and `csrf-token` cookies from the live sign-in; it never
  falls back to a guest check. With the same cookies it asks `auth.grammarly.com` and
  `subscription.grammarly.com` once an hour for the account's email and plan, only to say them in the answer.
- pushover.net's own account pages (`/login`, `/`, `/clients/desktop`, `/apps/build`; Rails forms with an
  `authenticity_token`, direct HTTPS, no browser) with the person's stored Pushover cookies, for `/pushover/mcp`
  (#406). Signing in is a form on the connect page (`ISiteFormSignIn`), not the mirrored browser; the password is
  never stored. Creating an application needs the owner's acceptance of Pushover's terms each time, and the tool
  never returns its token (`services/Pushover/README.md`).
- chatgpt.com's own connector endpoints (`/backend-api/aip/connectors/*`, `/backend-api/ps/plugins/list`), with
  the person's pasted ChatGPT access token, for the home page's **Add to ChatGPT** (#316;
  `services/Agents/ChatGpt/README.md`). It adds, lists and deletes connectors only; it never sends a chat, and it
  stops at any bot check.
- gemini.google.com's own custom-app calls, Google's account-linking service (`accountlinking-pa.clients6.google.com`) and its
  notice on `myaccount.google.com`, with the person's stored Google session, for the home page's **Add to Gemini** (#316;
  `services/Agents/Gemini/README.md`). It adds, lists and replaces custom apps only; it never sends a chat, it tells Google the
  person agreed only after they pressed the button under Google's own text, and it stops at any bot check. Live tests that change
  data use the personal Gmail test account, never the owner's.
- delta.com's reimbursement form endpoints and Delta's receipt bucket on S3
  (public, signed out, no credentials, direct HTTPS) for `/delta/mcp`. Only
  `delta_request_reimbursement` changes anything: it files a real claim, so its
  live use is the owner's own request, never a test (`services/Delta/README.md`).
- Chromium: a system install via `Browser:ExecutablePath`, else Puppeteer
  downloads one on first use (needs network).
- The server configures no secrets. The repository's GitHub Actions secrets `GOOGLEMAPS_TEST_SESSION` and
  `GOOGLEMAPS_TEST_ACCOUNT` hold the Google test account's session for the workflow_dispatch-only live tests
  (`.github/workflows/googlemaps-live.yml`); the owner sets them with
  `dotnet run --project tests/Multiplex.GoogleTestSignIn -- --push-secret` (#335). The test account is never a connector.

## Known Limitations / Don'ts

- Do not add sticky-session or session-scoped state to the MCP server.
- Do not make default test runs depend on a live website; mark them
  `[LiveHttpFact]` or the service's own live attribute.
