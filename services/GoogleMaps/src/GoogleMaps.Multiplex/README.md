# Google Maps service

`/googlemaps/mcp` -- place search, place details, reviews and directions from Google Maps, signed out, over plain
HTTPS with no browser and no cookies. **Beta.** Part 1 of [#283](https://github.com/IntelliTect-dev/Multiplex/issues/283);
part 2 (saved lists, signed in with the person's own Google session) is not built yet.

It calls the same endpoints Google Maps' own page calls on `www.google.com`, found with the `web-api-discovery`
skill (captures of 2026-12-04 and 2026-12-05) and then checked request by request from a plain HTTP client without
cookies on 2026-12-05.

## Tools

| Tool | What it returns |
|---|---|
| `googlemaps_search` | Up to 20 places for a query (around a latitude/longitude if given, otherwise across the US): placeId, name, address, categories, rating and review count, phone, website, neighborhood, coordinates, open now, hours by day, time zone and a Google Maps link |
| `googlemaps_get_place` | The same fields for one place, by its placeId (`0x...:0x...`) |
| `googlemaps_get_reviews` | The first reviews of a place in one order (`relevant`, `newest`, `highest`, `lowest`): author, stars, relative and absolute date, text |
| `googlemaps_get_directions` | Directions through 2 to 25 stops: travel mode (`driving`, `walking`, `bicycling`, `transit`), `departAt` or `arriveBy` (local time, no zone), `avoidHighways`, `avoidTolls`. Per route: distance and duration (numbers and Google's text), duration in traffic and its range when driving, departure and arrival for transit, one leg per stretch between stops; and `shareUrl`, Google's own `/maps/dir/` link for the route |

Every tool is read-only.

## What does not work signed out

- **Review paging.** Signed out, `qv9Egd` answers 5 reviews per sort order and no continuation token, whatever the
  page size asked for, with or without an anonymous page load's `kEI` and `NID` cookie (tried 2026-12-05). The tool
  says so in its `note`; asking with another sort gives other reviews. Paging (10 a page, token at payload `[1]`)
  needs the Google sign-in that part 2 brings.
- **Autocomplete.** `/s?tbm=map&suggest=p` answers signed out, but only with query suggestions, never places, so it is
  left out: `googlemaps_search` covers looking a place up.
- **Price band.** Not in the signed-out answers seen so far.
- **Alternative routes with several stops.** Google gives one route when there are more than two stops.

## Requests

All on `https://www.google.com`, with `authuser=0&hl=en&gl=us`. No request carries anything tied to a page load: no
`psi`, no `kEI` session block (`!22m` / `!14m` / `!15m`), no `at` token and no `!50s<token>:<ms>`. Google answered every
shape below without them.

| Call | Request |
|---|---|
| Search | `GET /search?tbm=map&q=<query>&pb=!4m12!1m3!1d<span m>!2d<lng>!3d<lat>!2m3!1f0!2f0!3f0!3m2!1i1024!2i768!4f13.1!7i<count>` + the Maps page's own field list (constant, `GoogleMapsRequests.SearchFields`) |
| Place | `GET /maps/preview/place?pb=!1m1!1s<feature id>` |
| Reviews | `POST /maps/_/MapsWizUi/data/batchexecute?rpcids=qv9Egd&source-path=%2Fmaps&hl=en&rt=c`, `f.req` only, header `x-same-domain: 1`; sort is the inner request's last element (`[1]` relevant, `[2]` newest, `[3]` highest, `[4]` lowest) |
| Directions | `GET /maps/preview/directions?pb=` one `!1m1!1s<stop>` per stop, then `!6m<n>` holding `!2m<k>!1b1!2b1` (avoid highways, tolls), `!19m3!1e<0 depart / 1 arrive>!2e2!3j<seconds>` and `!20m2!1e<mode>!2e3` |

- **`!2e3` is required** in the directions mode block: without it Google answered "no route" (status 4) for a route it
  otherwise found.
- **Times are local clock times.** `!3j` is the clock time where the trip starts (or ends) written as if it were UTC:
  09:00 is sent as 09:00Z's epoch seconds. Checked: a transit request for 17:00 that way departed at 5:02 PM local.
- **Text inside `pb`** escapes `*` as `*2A` and `!` as `*21`, as the Maps page does.
- **Travel mode** `0` driving, `1` bicycling, `2` walking, `3` transit.

## Answers

Every answer starts with `)]}'` and is positional JSON; the service reads it with safe positional accessors, so a
moved field reads as missing rather than failing. Google writes times with narrow no-break spaces; they are returned
as plain spaces.

- **Place** (search `[64][i][1]`, or `[0][1][i][14]` when the search finds one place; place details `[6]`): `[10]`
  feature id, `[11]` name, `[39]` address, `[13]` categories, `[4][7]` rating, `[4][8]` review count, `[178][0][0]`
  phone, `[7][0]` website, `[14]` neighborhood, `[9][2]`/`[9][3]` latitude/longitude, `[203][1][4][0]` open now,
  `[203][0][d]` hours (`[0]` day; `[3]` the day's openings, each `[3][i][0]` a text such as "8 AM–11 AM", joined
  with ", "; a closed day has one, "Closed"), `[30]` time zone, `[78]` Google place id (for the link).
- **Reviews**: a `wrb.fr` frame whose third element is the payload; payload `[1]` the continuation for another page
  (null signed out; when it is a non-empty string the `note` says more reviews exist), `[2][i][0]` a review: `[0]` id, `[1][4][5][0]`
  author, `[1][2]` time in microseconds, `[1][6]` relative time, `[2][0][0]` stars, `[2][15][0][0]` text.

An answer too short to hold its main block (search without `[64]`, place without `[6]`, a reviews payload without
`[2]`, directions without a status at `[0][3]`) is a layout change, kept apart from a search that found nothing or a
route Google says does not exist.
- **Directions** `[0]`: `[0][w][0][0]` stops (`[0]` name, `[1]` feature id, `[2][2]`/`[2][3]` coordinates), `[1][r]`
  routes, `[3]` status (0 found, 4 no route), `[11]` the `/dir/...` path of the share link. Route `[0]`: `[0]` mode,
  `[1]` via, `[2]` `[metres, text]`, `[3]` `[seconds, text]`, `[5][0]`/`[5][1]` transit departure/arrival
  (`[2]` text), `[10][0][0]` seconds in traffic, `[10][4][2]` range; route `[1][l][0]` a leg (`[2]` distance,
  `[3]` duration).

## Pacing and blocks

Every request goes through one `SiteGate` for the whole host: one at a time, 3 to 5 seconds apart, at most 60 an hour
and 300 a day. A redirect to Google's `/sorry/` check, a page that says "unusual traffic", HTTP 429 or HTTP 403 pauses
every call for 15 minutes, doubling with each refusal in a row up to 6 hours (`CircuitBreaker`); nothing is retried at
once. The user agent is Chrome's form with `(compatible; Multiplex-GoogleMaps/<version>; +<this folder>)`, as the
Google Flights service sends.

Google Maps and Google Flights both call `www.google.com` but pace separately: each keeps its own gate and its own
pause, so together they can send more than either's limit, and a block one of them meets does not pause the other.

No answer at all (a network error, the 30-second timeout, an answer cut off) is an error to try again, not a block:
it does not pause the service. Input is checked before anything is sent: `limit` 1 to 20, latitude -90 to 90,
longitude -180 to 180, the query and each stop at most 500 characters, and times as local times with no zone.

## Tests

- `tests/Multiplex.Tests/Services/GoogleMaps/`: request shapes (`GoogleMapsRequestsTests`), answer parsing against the
  fixtures (`GoogleMapsResponsesTests`), and every tool over `/googlemaps/mcp` on the real host with a fake Google
  behind it, including the pause after a block (`GoogleMapsMcpTests`).
- `GoogleMapsLiveTests` (`[GoogleMapsLiveFact]`): every tool against the real Google Maps, four paced requests. Opt in
  with `MULTIPLEX_LIVE_TESTS=1`:

  ```powershell
  $env:MULTIPLEX_LIVE_TESTS = '1'; dotnet test tests/Multiplex.Tests --filter "FullyQualifiedName~GoogleMapsLiveTests"
  ```

### Test fixtures

`tests/Multiplex.Tests/Services/GoogleMaps/Fixtures/` holds answers this service's own request shapes got from Google,
fetched without cookies or sign-in on 2026-12-05 (not taken from the discovery captures), then scrubbed of every
person's data. What the businesses publish (names, addresses, phones, hours, routes) is kept; everything about the
people who wrote reviews or own the listings is fake:

- Reviewers are `Reviewer N`; every account id (a reviewer's, or a listing owner's at place `[57]`) is a fake
  `1000000000000000000NN`, including inside `maps/contrib/` links.
- Review ids are `fake-review-N`, review text is `Lorem ipsum dolor sit amet, review N.`, and the reviews' photos,
  captions, owner replies and free-text tips are removed or replaced.
- The review snippets in place records (`[31]`) are removed, and so is each place's `[209]` search token (it embeds
  the search and the id of the review shown as the snippet): it reads `fake-search-token`.
- Photo ids next to the pictures read `fake-photo-N`.
- Every `googleusercontent.com` picture (profile pictures, review and business photos) is
  `https://example.invalid/photo/N`.
- Page-load tokens are gone: `ved` values read `ved`, `ei` values `ei`, click signatures `usg`.
- Place `[203]` Tuesday in `place-rockwood.json` is edited by hand to two openings, to test a split day.

`GoogleMapsFixtureScanTests` fails if any fixture holds a `maps/contrib/` or 21-digit account id other than the fakes,
a review id (plain, or base64 inside a token), a photo id, any picture on Google's image host, a `ved` or `usg`
token, or a `<token>:<13 digits>` session value. It writes each forbidden string with a character class, so the
test file never matches its own patterns.

## Icon

`src/Multiplex.Web/wwwroot/icons/googlemaps.png` is Google Maps' own icon: the largest square PNG its web app
manifest declares (`/maps/preview/pwa/manifest?source=ttpwa&hl=en`, named by the `/maps` page's
`<link rel="manifest">`), the 512x512
<https://www.gstatic.com/images/branding/productlogos/maps_2025_round/v1/web-512dp/logo_maps_2025_round_color_1x_web_512dp.png>,
fitted to 256x256 and reduced to a 256-color palette (7 KB) so ChatGPT's upload takes it. The page's
`<link rel="icon">` is a 32px `.ico` (`//www.google.com/images/branding/product/ico/web_maps_icon_32dp.ico`); it
names no apple-touch-icon.