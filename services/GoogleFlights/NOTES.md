# Google Flights -- decisions and traps

Read this before touching the client, the captures or the live tests.

## Since 2026-11-22: search pages over HTTPS, not the data endpoint

**What changed (#101).** From about 18:13 local on 2026-11-20, Google answers
its flight data endpoint (`GetShoppingResults` and the other service RPCs)
only with the `x-goog-batchexecute-bgr` token the page's own script computes
for each request. Everything without it is refused with gRPC 13, on every
network, from a real browser too (`docs/protocol.md` section 2, Q1-Q4).

**What the client does instead.** A Google Flights search page carries its
first answer in its HTML (data block `ds:1`, the `GetShoppingResults`
layout). The client fetches search pages over plain HTTPS and reads that
block: a search's first leg (H1), and a round trip's returns from the search
page with the outbound pinned in its link (H2). Every search page is fetched
with **View more flights** set (`tfu` field 2.2, H7-H9, #134), so the block
carries every flight, not only the first ones. The airport lookup still goes
to its RPC, which needs no token (H5).

**Owner's decisions, 2026-11-22.**

- Strictly HTTPS: the PowerShell module and the MCP tools call the client,
  and the client calls Google over HTTPS. No browser is loaded.
- The User-Agent is Chrome's form followed by this project's name and link
  (`... Chrome/... Safari/537.36 (compatible; Multiplex-GoogleFlights/<version>; +<url>)`):
  Google serves its pages only to a browser User-Agent (P5, P9). The project's
  name stays in it.
- Basic Economy fares (such as Delta Main Basic) are left out by default in
  the MCP tools and the PowerShell commands (`SearchParameters`), using
  Google's own "economy excluding Basic" filter (`tfs` field 25). The C#
  `FlightSearchRequest` keeps Google's own default (included), so recorded
  requests still compare byte for byte.

**Not available, by design.** What the page loads only through its own
script: booking options (the booking page carries none, H3) and multi-city
trips (the page carries no flights, H4). Those calls send nothing and raise
`GoogleFlightsUnavailableException` with the Google Flights link for a person
to open.

**On again, in a Chrome with a window (#469).** On 2026-12-20 a headless Chrome
on xr12 got no Date grid and then a bot check, and that check stopped every
flight search for an hour (#466). The owner approved the server's Chrome for
the grid on 2026-12-23 ("Chrome is fine for Google Grid"). It is the real
Chrome on the virtual display, with its own user agent, and a bot check ends
the read. It starts as every Multiplex browser does (`SiteBrowserManager`):
without Puppeteer's automation switches, so `navigator.webdriver` is off. Its
window fits the 1366 x 900 page size it sets, and passkeys are not switched off
in its pages, as they are in the sign-in browsers. Nothing was added for Google.

What was measured on xr12, 2026-12-23, each read on a fresh profile:

- 00:27 UTC, Date grid SEA-DEN: 49 prices, in 3 seconds.
- 30 seconds later, Price graph: gRPC 13, although the page sent its token.
- About 2 minutes later, Price graph alone: `/sgsync`, and the page's own
  `GetShoppingResults` was then refused too.
- Right after that, the live server's plain-HTTPS search met `/sgsync`.
- 01:20 UTC: search still met `/sgsync`. 02:50 UTC: search answered again.
- 02:50 UTC, Date grid: 49 prices, in 6 seconds. Search answered 3 minutes later.
- 03:08 UTC, 17 minutes after the grid, Price graph: 53 prices, in 6 seconds.
  Search answered 3 minutes later.
- 04:02 UTC, first read on the live server, Date grid: gRPC 13. Search answered
  3 minutes later. The reads above ran in a throwaway container with its own
  launch code. The live server's browser differed from it in two ways: passkeys
  were switched off in the page, by replacing its credential functions, and the
  window was the sign-in browsers' phone size (430 x 984) around the desktop page.
  Either may be the cause, or neither: Google also judges the network. The server
  now starts this browser as the container did.

So Google judges the **network**, and quick browser reads can cost flight
search as well. The client therefore has limits for browser reads alone: at
most one read per 15 minutes, both views together, and after a bot check, a
refusal or an error answer, none for 6 hours (doubling, up to 24). The server
keeps both in a file, so a deploy does not forget them. They never
start search's cool-down. They cannot stop Google from checking searches too:
never read the real page in a loop, and never lower these limits without a
measurement. The PowerShell module opens no browser: the approval is for the
server's Chrome, not a window on a person's screen.

**Date grid and Price graph: Google's own page, in a browser (#464).** Owner's
decision (Mark, 2026-12-20, N92 option 1): browser use is approved for
Google Flights, use case "Date grid and Price graph only". Google answers
`GetCalendarGrid` and `GetCalendarGraph` only with the page's BotGuard token
(section 2 of `docs/protocol.md`), so the client never sends them. An
`IGoogleFlightsCalendarPage` opens the round-trip search page in a Chrome
on a throwaway profile, presses the page's own "Date grid" or "Price
graph" button, and returns the answer Google's page got; `ResponseParser.Calendar`
reads it as before. The server uses its `SiteBrowserManager`. Without a browser the views stay
not available, with the link. The reads take the client's pacing, wait out its
refusal cool-down, and have their own limits (above). A page that does not show the view in
time is "not available right now", never "no prices".

- The page's grid is three days either side of the search's dates (K), so the
  client opens the page on the fourth day of each range asked for and keeps
  only the cells in the ranges. The graph covers about two months from about
  a week before its search date; the client opens it on the first departure,
  keeping the trip length, and keeps only the departures asked for.
- A one-way Price graph stays not available until the page's own one-way
  request is recorded (#102): the one form tried was refused (L2).
- `get_price_calendar` and `Get-FlightPriceCalendar` were replaced by
  `get_date_grid`/`get_price_graph` and `Get-FlightDateGrid`/`Get-FlightPriceGraph`,
  one per page view; no aliases.
- The button is found by its English text or label, so the page is always
  asked for with `hl=en-US`. If Google renames or restyles it, reads end as
  "not shown"; the live tests are the check.

The MCP tools `get_booking_options`, `get_date_grid` and `get_price_graph`
turn that exception into a normal answer (owner's decision, #140, option A):
`{ available: false, reason, google_flights_url, next_step }`. A tool error
showed as a failed step in Claude although nothing failed. The answer has no
`options` or `prices` list at all, so it cannot be read as "none found". A
request that cannot be searched (a bad selection, a range too wide) is still
a tool error. The PowerShell commands keep writing the exception as an error.

### Traps

- **Never report "not available" as "no flights".** A multi-city page loads
  with HTTP 200 and an empty `ds:1`: read naively, it is an empty result.
- **Never ask an endpoint Google refuses.** Its refusal starts the cool-down
  that stops every search too. That is why booking options send nothing
  rather than "trying", and why the Date grid and Price graph are read from
  Google's own page instead (#464).
- **Look for the flights before looking for a check.** A 2-3 MB page has
  room for any phrase; "unusual traffic" or "/sorry/" in a script must not
  stop the client when the page carries `ds:1`.
- **A redirect to `/travel/flights/unsupported` is a refusal**, with the
  cool-down, not a format error: it is how Google turns away a User-Agent it
  will not serve pages to.
- **An empty page is read as an empty route.** A search page whose `ds:1` has no
  flights (and is not multi-city) is reported as "no flights" and cached for 12
  minutes: nothing on the page tells an empty route from a page Google chose
  not to fill. Not seen so far; if it is, stop caching empty page answers.
- **A page without View more flights is a short list.** Without `tfu` field
  2.2 = 1 a search page carries only its first flights: 14 of 98 for SEA-DEN
  (H1 against H7), 17 of 21 returns (H9). Nothing on the short page says more
  exist. Never drop the field to save bytes.
- **Pages are heavy.** About 2-3 MB a search without the full list, up to
  about 8 MB with it on a busy route (H7), against about 55 KB for the old RPC:
  keep the pacing. The MCP tools list at most 30 flights an answer (owner's
  decision, #134: 98 flights are about 30k tokens, past an AI's limit for one
  tool answer) and say how many there are; the PowerShell commands return all.
- **Google's own order ranks the rest by price alone.** After its best
  flights, a page in Google's order lists everything else by price, then
  departure time, whatever the stops or duration: SEA-DEN's $184 nonstop came
  58th, behind 41 one-stops at $168 (H7). So in that order the library's
  `FlightListing` lists the rest by fewest stops, then price, then departure
  time (owner's decision, #134), and the MCP tools keep the first 30. The MCP
  tools and the PowerShell commands both list through it, so they never
  disagree about the order (#232). A sort asked for is kept as the page gives
  it.
- **Test fixtures are the pages' own data blocks** (`references/pages/`),
  verbatim except the page's one-time script nonce. The rest of a page is not
  kept: it is megabytes of scripts, and nothing the client reads.
- **Fixtures are fetched on neutral routes, never the owner's own trips.** The
  repository is public. Before committing a page fixture, search it for the
  operator's home area: a city there is route data only if the page's own
  airport lists explain it (a search's connecting airports carry places no
  shown flight uses).

## Built from scratch, against Google's own endpoints

The data comes from the requests Google Flights' own page sends to
`www.google.com/_/FlightsFrontendUi/data/...`. No third-party flight API or
scraping service (HasData, SerpApi, ...) is used, and none may be added.

An earlier TypeScript project by the same owner (GoogleFlightsEx) reached the
same endpoints. Its protocol notes were used only as a cross-check: every field
position documented here was re-derived from this repository's own captures.

## Throttling is the main operational risk

Google answers anonymous requests but soft-blocks a client that sends too many.
Measured by the earlier project: about 230 requests in about 35 minutes
produced a block in which **every** call answered gRPC status 13 (`INTERNAL`),
still in force more than 6 hours later. A block applies to the network, not
just the tool, so it costs the owner their own Google Flights too.

Rules for anything in this folder that talks to Google:

- **Discovery captures** are driven at a human pace: one action at a time, at
  least 8 seconds between actions that make Google search, and breaks between
  capture sessions. A capture session stops at the first `INTERNAL`, 429 or
  "unusual traffic" page.
- **Live tests** run on a small, fixed budget and never in a loop.
- **The client** paces itself and caches (below).

## The client's defenses, and why each default is what it is

All in `src/GoogleFlights/Http/` and `GoogleFlightsClientOptions`.

- **Pacing** (a token bucket from `Microsoft.Extensions.Http.Resilience`'s
  rate limiter): 4 requests back to back, then one per 20 seconds, at most 4
  waiting. That is at most about 105 requests in 35 minutes, under half of what
  got the earlier project blocked. One client per process (the web app and the
  PowerShell session each share one), so the budget is per process.
- **Refusals are never retried.** gRPC 13, HTTP 429 and the "unusual traffic"
  check all stop the client for 15 minutes, doubling with each refusal in a row
  up to 6 hours; during that cool-down a call fails at once without reaching
  Google. Only transient failures (5xx, timeouts, dropped connections) are
  retried, twice, with back-off.
- **Cache**: 12 minutes, keyed on the exact bytes the client would send (RPC,
  language, region, currency and the encoded request), so two calls written
  differently but meaning the same share one answer. `verify` skips the read and
  refreshes the entry. Booking options are never cached: they are what a
  person is about to buy.
- **Selections are self-contained.** A flight's `Selection` holds the search,
  the flights chosen so far and Google's token, so the next call needs nothing
  from the server. The MCP tools pass it as a compact handle (Brotli-compressed
  JSON, base64url); it holds no secret.

## Gotcha: what makes Google refuse the honest-bot client is not known yet

The bare `[13]` (no `ErrorResponse` detail) was first seen only for a
User-Agent not in the `Mozilla/5.0 (compatible; ...)` form. On 2026-11-20 the
C# client, with the right User-Agent, got it twice: for a one-way price graph
(13:19 local), then, after its 15-minute cool-down, for the very search Google
had answered at 13:07. About 16 direct requests had left this network that
day, most of them hours earlier (`docs/protocol.md` sections 2 and 9, L1-L3).

**It is the network, not the client stack** (`docs/protocol.md` section 2, AB and
G1/G2). From that network the same search was then refused from three client
stacks (Node `fetch` exactly as the morning's answered probes, Node with the C#
client's headers, the C# client) and with both User-Agent strings, while the C#
client's identical search was answered from a different network (in-flight
wifi) in the same window, which in turn refused the next request.

**It is not a small count per network either** (`docs/protocol.md` section 2,
M1/M2). From a third network, one search every 10 minutes was answered 10 times
out of 12 over nearly three hours. Of the other two, one was gRPC 9, a passing
error, and one a single refusal just after the machine woke and reconnected;
the search 10 minutes later was answered. On the same cadence, L1-L3's network
stayed refused from 13:19 to at least 17:21.

So the `Mozilla/5.0 (compatible; ...)` form is necessary, not sufficient, and
what starts a long refusal, and what ends it, are open (#101). The candidates:

- requests close together: the in-flight network refused a search 6 s after
  answering one (G1/G2);
- the one-way price graph Google refused at 13:19 (L2), which opened L1-L3's
  long refusal;
- asking a refused network again: L1-L3's network was asked every 10 minutes
  throughout, and may have stayed refused because of it.

Until #101 settles it:

- A bare 13 is read as "stop", and the client cools down. It may also mean a
  request the service will not take; the answer does not say which.
- The live suite is run rarely and stopped at the first refusal. The client's
  default pacing (4 back to back, then one per 20 s) allows exactly the close
  requests that came before refusals; it changes once a safe pace is measured.
- No one-way calendar from Google: the one form tried was refused, and the
  page's own request is not recorded (#102). The round-trip Date grid and
  Price graph come from Google's own page in a browser (#464).

## No browser: the client is direct HTTP (User-Agent superseded 2026-11-22)

**The rule (owner, 2026-11-20):** any browser use by Multiplex needs the
owner's approval per provider and per use case. Google Flights' client
fetches over **direct HTTP only**, except the page's own Date grid and Price
graph, approved on 2026-12-20 (#464; above). The browser in the discovery
captures was a recording tool, not part of the client.

**The User-Agent (owner's decision, 2026-11-20):** the client identifies
itself as `Mozilla/5.0 (compatible; Multiplex-GoogleFlights/<version>; +<url>)`,
the conventional form for an honest automated client. It names the project; it
does not pose as a browser. **Superseded on 2026-11-22** (top of this file):
Google's search pages need a browser User-Agent, and the client now sends
Chrome's form followed by this same name.

**Why that form, and not a plain product token:** Google refuses a direct
request whose User-Agent is not in the `Mozilla/5.0 (compatible; ...)` form
(bare gRPC 13) and answers the identical request in that form: P3 refused,
P8 answered 45 minutes later; the whole flow answered (F1-F4), then C1 refused
again with the old User-Agent minutes later. See `docs/protocol.md` section 2.
Do not "simplify" the User-Agent back to a plain product token.

What the client sends: that User-Agent, `content-type`, `x-same-domain: 1` and
the `x-goog-ext-259736195-jspb` header (language, region, currency). No page
token, no browser headers, no cookies except the `NID` Google itself sets.

Not available to it with this User-Agent, and not needed until 2026-11-20: the
search page (`GET /travel/flights/search` is redirected to
`/travel/flights/unsupported` for this User-Agent too; since 2026-11-22 the
client fetches it with the Chrome form) and `flights.google.com` (a redirect to
`www.google.com/travel/flights`; no data endpoints, 405).

## Gotcha: gRPC code 13 is ambiguous

Google answers a refused request with HTTP 200 and a `wrb.fr` error item
carrying gRPC code 13 (`INTERNAL`). It meant a User-Agent not in the
`Mozilla/5.0 (compatible; ...)` form (P1-P3, C1); something about the automated
capture browser (B, E, G); and, for the earlier project, a block lasting more
than six hours. Code 13 alone does not say why. Treat it as "stop and back
off", never as "retry now".

## Gotcha: holding the page's requests is not silent

Holding a request inside the browser (to record what a filter sends without
sending it) makes the page report a `TransportError` to Google through
`POST /_/FlightsFrontendUi/jserror`, once per held request. Answering the held
request locally with an earlier response avoids the report. Anything that
interferes with the page's own requests must assume Google sees it.

## Captures leak the operator's location unless you watch for it

Google pre-fills "Where from?" from the network's location. The home page and
the first autocomplete call therefore carry the operator's approximate
location. Never extract them into a reference. A city can still appear in a
search answer as a connecting airport; that is route data, not a leak.

## Two values the scrub must replace

`.har-policy.project.json` at the repository root adds the page's anti-bot
token (`x-goog-batchexecute-bgr` header) and page session id (`f.sid` query
parameter) to the scrub's secret names. Neither is a credential, but both are
session-scoped and nothing in the client needs them.

`extract-har-reference.js` does not apply that policy yet: it scrubs a copy
staged outside the repository, where the policy file cannot be found. After
extracting, scrub each reference once more in place with `sanitize-har.js`
(the substitution tables go outside the repository) and gate it again.

## Evidence, not the spec

The HAR references under `references/` record what Google's page did on one
day. They are evidence: the source of test fixtures and the baseline to diff
against when Google changes something. The field maps in `docs/` are the spec,
and each position there names the capture that proves it.
