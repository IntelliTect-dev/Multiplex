# Multiplex: Product Overview

*Draft, November 17, 2026.*

## Purpose

Multiplex gives AI agents tools for websites that have no public API. One web app hosts many services (hence the name), one per website or subject. A service is an MCP server for one website, and it lists only its own tools.

A service calls the website's own API: the same requests the site's pages send to its server. The site doesn't document that API, so a developer first finds it with the web-api-discovery skill. In other words, a service is a server to the AI agent but a client of the website.

A service uses a browser only for what the API can't do. For a site that needs signing in (TripIt is the first), the person signs in on the site's own page, shown live from a browser that Multiplex runs, so the site's password never reaches Multiplex. The browser then keeps that session's cookies fresh, and the tools' calls go to the API. A service may also read a site's pages with the browser if the site truly has no usable API, but that isn't expected in practice, since most sites' pages get their data from an API behind them.

The requirement that matters most: a person connects a service from Claude or ChatGPT on any device, including a phone, and signs in to the website as part of connecting.

## Who uses it

- **People using Claude or ChatGPT** connect a service and sign in to its website, from whatever device they're holding.
- **AI agents and other MCP clients** call the tools.
- **Developers** add a service for each new website, finding its API first with the web-api-discovery skill.

## The two parts

**The service host.** One ASP.NET Core web app that serves every service at its own address. Setup, settings and tests are in the [README](../README.md).

**The web-api-discovery skill.** An AI agent skill (also usable as PowerShell commands) that records a website session, scrubs it of credentials and personal data, and turns the traffic into a reviewable API reference. Optionally, it generates a .NET wrapper with its own MCP server. In other words, it's how a developer finds the API a service calls. Its documentation lives in its own folder, [web-api-discovery](../web-api-discovery/README.md).

## Services

Every service comes from a provider (#186). The built-in providers ship with Multiplex and are served by default; the owner can remove one, and it stays off until added back. Other providers are built in their own repository and installed with a command, so a service can live in a private repository and still be served here. Multiplex Polarsteps, built in the codi repository, is the first, with Facebook and Instagram to follow. Google Photos is built in the MemoryVault repository (#445). Both kinds go through the same checks, and one that does not fit stops the server from starting, or stops the install or deploy before it replaces the running server.

Each service lives in its own folder, with its code, its tests and a README. The README holds everything specific to that service: its tools, their inputs and outputs, how it reaches the site (its API, or the browser and why), its quirks, its risks and its tests. This document lists each service in one row and nothing more. A service that grows large may move to a repository of its own, and its row then links there.

| Service | Address | What it does | Status | Details |
|---|---|---|---|---|
| TripIt | `/tripit/mcp` | Reads and changes the signed-in person's TripIt trips (deletes and other risky changes need a confirm step) | Working | [Issue #6](https://github.com/IntelliTect-dev/Multiplex/issues/6) |
| LinkedIn | `/linkedin/mcp` | Handles the signed-in person's LinkedIn invitations and messages, one person at a time, every change confirmed first. Uses LinkedIn's internal API, which LinkedIn's rules forbid | In progress | [README](../services/LinkedIn/src/LinkedIn.Multiplex/README.md), [issue #86](https://github.com/IntelliTect-dev/Multiplex/issues/86) |
| Amazon | `/amazon/mcp` | Searches amazon.com and reads product pages: price, stars, number of ratings, Amazon's "Customers say" summary, details and the main image. Signed out, over plain HTTPS with no browser. Amazon's terms forbid automated access | Working | [README](../services/Amazon/src/Amazon.Multiplex/README.md), [issue #121](https://github.com/IntelliTect-dev/Multiplex/issues/121) |
| Google Flights | `/google-flights/mcp` | Searches one-way and round-trip flights with filters and sort (Basic Economy left out by default), a round trip's return flights, airports and airlines, from Google Flights' search pages over plain HTTPS with no browser. Booking options, price calendars and multi-city trips are not available (Google loads them only through its page's script); those answer with the Google Flights link | Working | [README](../services/GoogleFlights/README.md), [issue #89](https://github.com/IntelliTect-dev/Multiplex/issues/89) |
| Delta | `/delta/mcp` | Asks Delta to reimburse a disrupted flight's hotel, meal and transportation expenses through Delta's own reimbursement form, with one receipt per expense (up to 10), every request confirmed first; also finds a booking's flights by confirmation number. Signed out, over plain HTTPS with no browser. Signing in to Delta (to prefill from the account) needs a browser and waits for the owner's approval | Beta | [README](../services/Delta/README.md), [issue #196](https://github.com/IntelliTect-dev/Multiplex/issues/196) |
| Google Maps | `/googlemaps/mcp` | Everything Google Maps - No Sign-In does, signed in to the person's own Google account, plus every page of a place's reviews and the person's saved lists: list them, read one page by page, create, rename and delete lists, add and remove places (deleting asks to confirm first). Same Google Maps web calls with the stored session; sign-in is the live mirrored browser, approved by the owner 2026-12-06. Unproven until the owner signs in once and the live test passes. Was `/googlemaps-signedin/mcp` ("Google Maps - Signed In") until #371, which moved stored sign-ins to the new address; connectors must be added again | Beta | [README](../services/GoogleMaps/src/GoogleMaps.Multiplex/README.md), [issue #283](https://github.com/IntelliTect-dev/Multiplex/issues/283) |
| Google Maps - No Sign-In | `/googlemaps-noauth/mcp` | Searches places and reads their details (address, rating, phone, website, hours), the first few reviews in each sort order, and directions through 2 to 25 stops (travel mode, depart or arrive time, avoid highways or tolls, distance and duration per route and leg) with a shareable google.com/maps/dir link. Signed out, from Google Maps' own web calls over plain HTTPS with no browser. A person adds this one or Google Maps. Was `/googlemaps/mcp` until #371 | Beta | [README](../services/GoogleMaps/src/GoogleMaps.Multiplex/README.md), [issue #283](https://github.com/IntelliTect-dev/Multiplex/issues/283) |
| Grammarly | `/grammarly/mcp` | Checks text with Grammarly and returns its suggestions (what to change, where, why, and alternatives), its overall score, and how many more suggestions only paid accounts see; applies chosen suggestions, or all of them, to the text. As a guest with Grammarly's free suggestions, from Grammarly's own checker connection with no browser and no account. For a person's own account, see Grammarly Pro | Beta | [README](../services/Grammarly/src/Grammarly.Multiplex/README.md), [issue #270](https://github.com/IntelliTect-dev/Multiplex/issues/270) |
| Grammarly Pro | `/grammarly-pro/mcp` | The same checks and applying as Grammarly, as the person's own signed-in Grammarly account, so their plan's suggestions (full-sentence rewrites and the other paid ones) come back. Signs in through the live sign-in; keeps only Grammarly's two session cookies, encrypted; an ended session asks the person to reconnect and never falls back to a guest check | Beta | [README](../services/Grammarly/src/Grammarly.Multiplex/README.md#grammarly-pro), [issue #270](https://github.com/IntelliTect-dev/Multiplex/issues/270) |
| Pushover | `/pushover/mcp` | Sets up the person's own Pushover account: lists its devices and applications, registers a desktop device (returns its one-time sign-in link), and creates an application once the person accepts Pushover's terms for it. Signs in through a form on the connect page (e-mail, password, two-factor code), with no browser; keeps only the site's session cookies, encrypted. Never returns an application's token: it points to the application's pushover.net page | Beta | [README](../services/Pushover/README.md), [issue #406](https://github.com/IntelliTect-dev/Multiplex/issues/406) |
| Google Recorder | `/googlerecorder/mcp` | Lists the signed-in person's own Google Recorder recordings (made on a Pixel phone and backed up) and reads their transcripts, a line for each speaker's turn; gives the link that plays each one. Its PowerShell module also downloads the audio and the transcripts. Read-only, over plain HTTPS with the one Google sign-in (#439); the live sign-in is approved 2026-12-25. Unproven until the owner signs in once | Beta | [README](../services/GoogleRecorder/README.md), [issue #532](https://github.com/IntelliTect-dev/Multiplex/issues/532) |
| Google Takeout | `/googletakeout/mcp` | Lists what the signed-in person can export from their Google account, down to single Google Photos albums, follows their exports (status, sizes, files, downloads used, last day) and cancels one after a confirm step. Starting an export is not built yet; downloading stays with the person, because Google asks for their passkey. Over plain HTTPS with the one Google sign-in (#439); the live sign-in is approved 2026-12-27. Unproven until the owner signs in once | Beta | [README](../services/GoogleTakeout/README.md), [issue #558](https://github.com/IntelliTect-dev/Multiplex/issues/558) |
| Polarsteps | `/polarsteps/mcp` | The signed-in person's Polarsteps trips and steps, every change confirmed first. An installed provider, built in the codi repository; its sign-in is the live mirrored browser, approved 2026-11-28 | In progress (Beta when installed) | codi#1837 (private repository), [#186](https://github.com/IntelliTect-dev/Multiplex/issues/186) |
| Google Photos | `/googlephotos/mcp` | The signed-in person's Google Photos library, from Google Photos' own web calls with the one Google sign-in (#439). An installed provider, built in the MemoryVault repository (private), which builds against this repository's shared Google base, Google.Web. The read library is built; its tools and host piece are not yet | In progress | MemoryVault#46 (private repository), [#445](https://github.com/IntelliTect-dev/Multiplex/issues/445) |

The Status column says how far along a service is: In progress (not yet working), Beta (working, but not yet proven, so it warns everyone who connects it; see below) or Working.

## What every service shares

- **Its own address.** Each service is served at `/{name}/mcp` and lists only its own tools. A tool that isn't assigned to a service isn't served at all, and there's no catch-all `/mcp`.
- **A stateless transport.** Streamable HTTP with no MCP session ID, so the host can run behind a load balancer without sticky sessions.
- **A health check** at `/healthz`.
- **A stage, Beta or Production (#172).** A service that is not yet proven, for example one whose site may lock the account that uses it, possibly for good, is in Beta. It is not limited to certain people; it warns everyone instead, before they connect it. The warning is on the connect page above the button that goes on, beside the service on the home page, in what the service tells the assistant (its `initialize` instructions, and "(Beta)" after its title), and in its resource metadata, which `Add-MultiplexConnector` prints. Once it has proved itself it moves to Production, which shows no warning.
- **Its website's name and icon.** Each service tells a client its title, the website it wraps and that website's own icon, in the `serverInfo` of its `initialize` answer. A client that reads it shows the site's icon instead of a placeholder. The icons are served from `/icons/<name>.png`, open without sign-in, each a 256x256 PNG of at most 10 KB. ChatGPT did not pick up the declared icon for an app that already existed; it shows the icon uploaded when an app is added (PNG, at most 10 KB), so that same file is uploaded there. ChatGPT offers no way to change an existing app's icon (openai/openai-apps-sdk-examples#232), so an app added without one keeps its placeholder until it is deleted and added again. Claude picks a connector's icon from the host's favicon instead, so there every service on one host looks the same.
- **Added from the home page.** Each service's row has Add to Claude (Claude's own dialog, filled in) and Add to ChatGPT. Once a person connects their ChatGPT account at `/agents/chatgpt` (they paste ChatGPT's session page; Multiplex never signs in to ChatGPT itself), Add to ChatGPT creates the "<Service> (Multiplex)" connector with its icon, opens its sign-in and shows Connected. Without that, or when ChatGPT refuses, it opens ChatGPT's page with the address copied (#316). Add to Gemini works the same on a personal Google account: the person signs in to Google once at `/agents/gemini`, on Google's own page shown live; each add then shows Google's own notice, opens the service's sign-in, and saves the app in Gemini as "<Service> (Multiplex)". Gemini's own list says which services it has (#316). The row follows the sign-in and changes without a reload: Connected, with whether the assistant's last call here worked, or Sign in again once its sign-in here has ended; the buttons then manage or reconnect instead of adding (#506). Multiplex cannot see a connector removed at the assistant, so such a row also keeps a link to add it again. The connection state comes from Multiplex's own records; apart from ChatGPT and Gemini when the person connected them, no assistant is asked, and claude.ai is never scripted, because Anthropic's consumer terms forbid it.

## Where it runs

On the owner's PC for now, reachable from the internet over HTTPS through a tunnel, and on a real host later. It has to be reachable from the internet because Claude and ChatGPT call it from their own clouds, even when the person is at the same PC. (Decided with the TripIt work, issue #6.)

It can also run on a Linux server, deployed from a PC over SSH, as its own device on the owner's tailnet (issue #97). That host is also open to the internet through Tailscale Funnel, so Claude's and ChatGPT's own connectors reach it as well as clients on tailnet devices. Funnel needs no incoming port on the server's network. (Issue #108, reversing #97's tailnet-only choice.)

## Constraints and risks

- **Sign-in to Multiplex itself (#80).** Every page and every service needs sign-in. A person signs in with Microsoft (personal or work account), and only an email on the owner's allowlist that Microsoft verified gets in. Claude and ChatGPT still connect through Multiplex's own OAuth server; each connector is a grant that belongs to the person who added it. Every connection proves its site account by signing in to the site live and uses only that person's session for that account; no account is offered from what the host already holds (#52). Requests from the host itself need no sign-in for pages and for services that act for no one.
- **Chromium runs with its sandbox turned off** (`--no-sandbox`).
- **Websites change without notice.** An undocumented API can change or disappear, and page layouts tend to change more often than the API behind them (one reason services call the API). Each service's live tests are what notice.

## Known gaps

- Each service's README lists its own gaps.

## Open questions

- Which sites get services next?
- How large does a service get before it moves to its own repository?
