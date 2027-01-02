# Google Maps service

Two connectors from one provider, sharing one client, one request builder, one parser, one `SiteGate` and one
`CircuitBreaker` ([#283](https://github.com/IntelliTect-dev/Multiplex/issues/283)):

- **Google Maps** -- `/googlemaps/mcp`, the default: place search, place details, reviews, directions, hotels with
  prices by vendor, highly rated restaurants and things to do, signed in to
  the person's own Google account, every page of a place's reviews, and the person's saved lists. **Beta: unproven
  until the owner signs in once and the live test passes.** See [Google Maps, signed in](#google-maps-signed-in).
- **Google Maps - No Sign-In** -- `/googlemaps-noauth/mcp`: the same eight map tools signed out, over plain HTTPS with no
  browser and no cookies. **Beta.**

**The address swap was decided on 2026-12-07** ([#371](https://github.com/IntelliTect-dev/Multiplex/issues/371), the owner's
decision): the signed-in connector was `/googlemaps-signedin/mcp` ("Google Maps - Signed In") and the signed-out one was
`/googlemaps/mcp` ("Google Maps"). See [Moved addresses](#moved-addresses).

**Add one or the other.** The signed-out connector needs no Google account and keeps nothing; the signed-in one needs
a Google sign-in and adds saved lists and fuller reviews. A person who needs neither should add Google Maps - No Sign-In.

**Adding both.** Nothing stops a person adding both, and they then work side by side without conflict: each has its
own address, its own tool names (`googlemaps_*` signed in and `googlemaps-noauth_*` signed out) and its own grant, and only the signed-in
one ever sends the Google session. They share the pacing, so together they never call Google faster than one does.
Each one's description tells an agent to use Google Maps (signed in) for anything that needs the account (saved
lists, more than the first reviews) and either one for everything else. The tool names differ because the host keeps
one tool collection for the whole server, keyed by name; identical names would need a small host change.

It calls the same endpoints Google Maps' own page calls on `www.google.com`, found with the `web-api-discovery`
skill (captures of 2026-12-04 and 2026-12-05) and then checked request by request from a plain HTTP client without
cookies on 2026-12-05.

## Tools

The signed-out connector's eight map tools; the signed-in connector has the same eight, named `googlemaps_*`
([below](#google-maps-signed-in)).

| Tool | What it returns |
|---|---|
| `googlemaps-noauth_search` | Up to 20 places for a query (around a latitude/longitude if given, otherwise across the US): placeId, name, address, categories, rating and review count, phone, website, neighborhood, coordinates, open now, hours by day, time zone and a Google Maps link |
| `googlemaps-noauth_get_place` | The same fields for one place, by its placeId (`0x...:0x...`) |
| `googlemaps-noauth_get_reviews` | The first reviews of a place in one order (`relevant`, `newest`, `highest`, `lowest`): author, stars, relative and absolute date, text |
| `googlemaps-noauth_search_hotels` | Hotels in an area (`area`, such as "Spokane, WA") with a price for a stay (`checkIn`, `checkOut` as `yyyy-MM-dd`, both required: with no dates Google picks its own, and which hotels have rooms then says nothing about the stay; [#416](https://github.com/IntelliTect-dev/Multiplex/issues/416)): placeId, name, hotel class ("4 stars"), rating and review count, lowest nightly price, how many vendors offer it, address, neighborhood, coordinates, phone, website, Maps link. Hotels with no price for the dates (most likely full) are left out, and the `note` says how many ([#414](https://github.com/IntelliTect-dev/Multiplex/issues/414)) |
| `googlemaps-noauth_get_hotel_prices` | One hotel's offers by vendor for a stay (`checkIn`, `checkOut`, both required), cheapest first: vendor, nightly price before taxes and fees, nightly price with them, Google's booking link; plus the hotel's class, rating and review count. No price is an error that says the hotel is most likely full |
| `googlemaps-noauth_search_restaurants` | A place search kept to places rated `minRating` or higher (default 4.5, "highly rated"), best rated first, then most reviewed; the `note` says how many of the places Google listed passed. `openAt` (a local date and time such as `2027-02-05T19:00`, or `now`) keeps only places open then, from their opening hours; places closed then or with no hours are left out and counted ([#416](https://github.com/IntelliTect-dev/Multiplex/issues/416)) |
| `googlemaps-noauth_search_things_to_do` | "things to do in `area`": attractions, parks, museums and sights in Google's order, with `summary`, Google's own short description; `minRating` optional |
| `googlemaps-noauth_get_directions` | Directions through 2 to 25 stops: travel mode (`driving`, `walking`, `bicycling`, `transit`), `departAt` or `arriveBy` (local time, no zone), `avoidHighways`, `avoidTolls`. Per route: distance and duration (numbers and Google's text), duration in traffic and its range when driving, departure and arrival for transit, one leg per stretch between stops; and `shareUrl`, Google's own `/maps/dir/` link for the route |

Every tool is read-only.

Every tool, parameter and client-method description, for both connectors, lives in one place:
`GoogleMapsDocs` in `services/GoogleMaps/src/GoogleMaps/GoogleMapsDocs.cs` (its own small project, as #305 lays out),
and the tool classes and the client name its constants (#314). A tool both connectors offer is described the same
way in both, apart from saying whether it is signed in and naming its own connector's tools.

## What does not work signed out

- **Review paging.** Signed out, `qv9Egd` answers 5 reviews per sort order and no continuation token, whatever the
  page size asked for, with or without an anonymous page load's `kEI` and `NID` cookie (tried 2026-12-05). The tool
  says so in its `note`; asking with another sort gives other reviews. Paging (10 a page, token at payload `[1]`)
  needs the Google sign-in: the signed-in Google Maps connector pages them.
- **Autocomplete.** `/s?tbm=map&suggest=p` answers signed out, but only with query suggestions, never places, so it is
  left out: `googlemaps-noauth_search` covers looking a place up.
- **Price band.** Not in the signed-out answers seen so far.
- **Guests.** Hotel prices are for two adults, Google's default. The Maps page's guests filter (`!1u18`) changed the
  prices but brought no vendor offers back (tried 2026-12-13), so the service does not offer a guest count.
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
| Hotel search | `GET /search?tbm=map&q=<query>&pb=!4m8!1m3!1d<span m>!2d<lng>!3d<lat>!3m2!1i1024!2i768!4f13.1!7i<count>` + the Maps page's own field list for a dated hotel search (`GoogleMapsRequests.HotelSearchFields`, from its `/maps/search/hotels...` page of 2026-12-13), with two parts filled in: the request block `!22m5!1s<id>!7e81!14m1!3s<id>!15i9937` and the stay block `!50m19!1m15!1m14!1u14!2m12!2m11!14m10!5m9!1m3!1i<y>!2i<m>!3i<d>!2m3!1i<y>!2i<m>!3i<d>!3e1!2e2!3m1!3b1` (check-in, then check-out; always sent) |
| Directions | `GET /maps/preview/directions?pb=` one `!1m1!1s<stop>` per stop, then `!6m<n>` holding `!2m<k>!1b1!2b1` (avoid highways, tolls), `!19m3!1e<0 depart / 1 arrive>!2e2!3j<seconds>` and `!20m2!1e<mode>!2e3` |

- **`!2e3` is required** in the directions mode block: without it Google answered "no route" (status 4) for a route it
  otherwise found.
- **Times are local clock times.** `!3j` is the clock time where the trip starts (or ends) written as if it were UTC:
  09:00 is sent as 09:00Z's epoch seconds. Checked: a transit request for 17:00 that way departed at 5:02 PM local.
- **The hotel search's request block.** Google applies the stay dates only when the request carries the page's
  `!22m5` block with an id; without it, it answers its own default dates. Any id works (checked 2026-12-13 with a made-up
  one), so each hotel search sends 16 new random bytes (base64url), tied to no page load and sent nowhere else. The
  plain search above sends no such block.
- **One hotel's prices for chosen dates.** `/maps/preview/place` answers prices only for dates Google picks. So
  `get_hotel_prices` reads the place (its name, address and coordinates), then makes a dated hotel search for 20 places
  named by its name and address around it, and reads the hotel whose feature id matches: two requests. A hotel the
  search does not list is an error that says so, never "most likely full".
- **Prices only for the dates asked.** When Google answers other dates than the ones sent (its default dates, when it
  does not take them), `search_hotels` and `get_hotel_prices` give an error naming both, not prices. A check-in before
  yesterday (UTC) is refused before anything is sent.
- **Booking links** are made absolute on `https://www.google.com` when Google sends a relative one; a link that is not
  https reads as missing. Signed in, they are Google's click-tracking links made with the person's session, given only
  to that person.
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
  For `openAt`, each day also gives `[1]` the weekday (1 Monday to 7 Sunday), `[2]` its date (year, month, day: Google
  lists the coming week, so a holiday shows its own hours), and each opening `[3][i][1]` the open and close as
  `[hour, minute]`, a missing number being 0 ("12 AM" is `[]`); a close at or before the open runs past midnight.
  A time in the listed week uses that date's hours; a later time uses the same weekday's, and the `note` says so. An opening with no numbers
  (other than "Closed" and "Open 24 hours") makes the hours unknown, not closed. `now` is the clock time in the place's
  `[30]` time zone, or Google's own text ("Open", "Closes soon", "Closed", "Opens soon") when the zone or the hours are not known.
- **Hotel** (place `[35]`, in search answers, also in the single-place layout): `[0]`/`[1]` check-in and check-out
  (`yyyy-MM-dd`), `[6]` hotel class ("4 stars"), `[9]` lowest nightly price as Google shows it ("$120"), `[44][i]` one
  vendor's offer: `[0]` vendor, `[1]` nightly price with taxes and fees, `[2]` nightly price before them (the one Google
  shows, and the one `[9]` is the lowest of), `[5][0]` Google's booking link (`/travel/lodging/clk?...`). A place with no
  `[35]`, no `[9]` and no offers has no price for the dates. Checked against a three-night stay: a vendor's `[1]` times
  the nights matches the total its link carries.
- **Summary** (place `[32]`): `[1][1]` Google's longer description, else `[0][1]` its one-line one.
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

## PowerShell

The client is its own library, `../GoogleMaps/` (assembly `Multiplex.Sites.GoogleMaps`, no ASP.NET Core), so the tools here and the PowerShell module in `../GoogleMaps.PowerShell/` share it (#473). The module is for PowerShell 7.6+ and works signed out, as Google Maps - No Sign-In does: it has no saved lists and no Google sign-in yet. Its gate and pause belong to the PowerShell process, not to this server.

```powershell
Import-Module ./GoogleMaps.psd1
Find-GoogleMapsPlace 'coffee shops in Spokane WA' -Limit 5 | Get-GoogleMapsReview -Sort Newest
Find-GoogleMapsHotel 'Spokane, WA' -CheckIn 2027-02-05 -CheckOut 2027-02-07
```

| Command | Tool |
|---|---|
| `Find-GoogleMapsPlace` | `googlemaps-noauth_search`; writes each place |
| `Get-GoogleMapsPlace` | `googlemaps-noauth_get_place`; takes `PlaceId` from the pipeline |
| `Get-GoogleMapsReview` | `googlemaps-noauth_get_reviews`; writes each review, the note as verbose text |
| `Get-GoogleMapsDirections` | `googlemaps-noauth_get_directions`; `-DepartAt` and `-ArriveBy` are clock times where the trip starts or ends (text with a time zone is refused; a `[datetime]` keeps its own clock time), `-AvoidHighways` and `-AvoidTolls` are switches |
| `Find-GoogleMapsHotel` | `googlemaps-noauth_search_hotels`; `-CheckIn` and `-CheckOut` are dates |
| `Get-GoogleMapsHotelPrice` | `googlemaps-noauth_get_hotel_prices` |
| `Find-GoogleMapsRestaurant` | `googlemaps-noauth_search_restaurants`; `-OpenAt` takes a clock time or `now` |
| `Find-GoogleMapsThingToDo` | `googlemaps-noauth_search_things_to_do` |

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

Both connectors go through the same gate and the same pause: a block either one meets pauses both.

## Google Maps, signed in

### Tools

The eight tools above, named `googlemaps_search`, `googlemaps_get_place`, `googlemaps_get_reviews`,
`googlemaps_get_directions`, `googlemaps_search_hotels`, `googlemaps_get_hotel_prices`, `googlemaps_search_restaurants` and
`googlemaps_search_things_to_do`, answering as above but signed in. Reviews
come 10 a page: `nextPageToken` in the answer is passed back as `pageToken` for the next page, and the `note` says
honestly when Google gave no more. Then the saved lists:

| Tool | What it does |
|---|---|
| `googlemaps_list_lists` | The person's own lists (Want to go, Favorites, their own lists) and the lists they follow: listId, name, description, place count, sharing (private, shared, public), owned, share link, created and updated; `asOf` and a `note` saying how old they are. Served from the copy kept with the session ([below](#saved-lists-read-in-the-browser-and-kept)), read again by itself once a day |
| `googlemaps_refresh_lists` | Reads the lists again now in the server's browser and answers them as `list_lists` does; at most once an hour per account, and sooner it says when the next read is allowed |
| `googlemaps_get_list` | One list and up to 500 of its places a page (placeId, name, address, coordinates, note, added); `nextPageToken` for the next page |
| `googlemaps_create_list` | Makes a list; answers its listId |
| `googlemaps_rename_list` | Renames a list |
| `googlemaps_add_place` | Adds a place (by placeId) to a list |
| `googlemaps_remove_place` | Takes a place off a list (destructive) |
| `googlemaps_delete_list` | Deletes a list (destructive), in two steps: the first call answers what would be deleted (name, place count) and a `confirmToken`; only the second call, with that token and the same list, deletes it |

The eight map tools and `list_lists`/`refresh_lists`/`get_list` are read-only; the other five change the account and are **never
retried**, and their errors say what came back, so the agent checks the list before trying once more:

- no answer, or a server error (5xx, its status named): the change may or may not have been made;
- any other refusal (its status named): it was most likely not made. Such a refusal is of that one change, so it does
  not pause the service, unless it is Google's `/sorry/` or "unusual traffic" check;
- Google sending the change to its sign-in page: it was not made (and not resent after a renewal);
- `create` answered but without the new list's id: the list was probably made, and must not be made again.

A `listId` reads `<type>.<flags>.<id>` (for example
`1.1.<id>`): the type and flags Google needs to name the list again travel with it. A built-in list Google has given no
id yet has a null `listId`: seen on 2026-12-09 for the test account's four built-in lists (Saved places, Favorite places,
Travel plans, Want to go; types 6, 2, 5 and 3), all empty. Such a list cannot be read or changed here.

### Saved lists: read in the browser, and kept

Google answers HTTP 400 to every plain-HTTP form of the list-of-lists call (`/locationhistory/preview/mas`), with or
without the session: it most likely needs an `x-maps-bgkey` BotGuard key that only Google's own page script computes
([#370](https://github.com/IntelliTect-dev/Multiplex/issues/370)). So the service never builds that call, and never
computes or replays that key. The owner approved browser use for this on 2026-12-09:

- **How the lists are read.** In the server's browser, on Google Maps signed in, the service presses the page's own
  **Saved** button (`button[jsaction*="navigationrail.saved"]`). Google's page then makes its own lists call, and the
  service reads that answer from the browser's network events and parses it with the same parser
  (`SignIn/GoogleMapsSavedListsPage.cs`). It waits up to 10 seconds for the button and up to 30 seconds for an answer
  Google accepts in the known layout (a refused or unreadable answer does not end the wait). When there is none, or
  anything else goes wrong, the session is still captured, without lists: reading them never fails a sign-in.
- **When.** Only at these captures, each one more page action in a browser that is open anyway:
  - a live sign-in, in the mirrored sign-in browser, once the session is captured and while Google Maps is open;
  - "Continue as" a saved account, in the person's own browser profile;
  - a read that is due (24 hours, on a `list_lists` query) or asked for (`googlemaps_refresh_lists`), through the
    session refresher.

  A plain session renewal (Google stopped showing the session signed in) reads the session only, never the lists. The
  host tells the capture which kind it is (`SiteCaptureKind`, Multiplex.Hosting 1.2).
- **Nothing kept is lost.** The host stores every capture merged with the snapshot stored before
  (`ISiteSignInDefinition.MergeSnapshot`). A capture that read no lists (a renewal, or a read that failed at a sign-in
  again or "Continue as") keeps the lists already kept, with the failed attempt noted.
- **Google's page size.** Google's Saved view asks for one page of lists, about 50; a person with more lists than that
  gets the first page only. Unproven past that size: no account with more lists was tried.
- **Where they are kept.** Inside the person's session snapshot (`lists`: the lists, `fetched_at`, and `attempted_at`
  for the last read that did not work), so they are stored per person and Google account under
  `users/{owner}/sites/googlemaps/sessions/`, encrypted exactly as the session is, and move with it.
- **`googlemaps_list_lists` serves the kept copy.** It sends nothing to Google while the copy is less than 24 hours old.
  When it is older, the next query reads the lists again once, through the session refresher (the person's browser
  profile on Google Maps). Failed reads are throttled too: at most one read per account per 24 hours, counted
  from the last read, whether it worked or not.
- **`googlemaps_refresh_lists`** reads them again now, at most once an hour per account (owner, 2026-12-09; counted from
  the last read of either kind). Sooner, it answers an error that says when the next read is allowed and whether the
  last one worked; `list_lists` still serves the kept copy. When the host has refreshed the account within the last
  minute, it gives back the stored session without opening the browser: that is not counted as a failed read.
- **"As of".** Every answer has `asOf`, when the lists were read, and a `note`. When a read fails, the kept copy is
  served and the note says so: "Could not read your saved lists from Google Maps just now, so these are the kept copy
  as of 2026-12-09 10:00 UTC". With no kept copy at all, the tool says the lists have not been read yet and to call it
  `googlemaps_refresh_lists`, or to reconnect the connector to sign in again, which reads them too. A read that finds the
  person signed out says to reconnect.
- **Changes made here are kept.** `create_list`, `rename_list` and `delete_list` update the kept copy once Google
  accepts the change (best effort: a failure to update it is logged and the next read puts it right). A list is matched
  by Google's own id, whatever type and flags its `listId` carries; a new list goes after the person's last own list. Place counts are
  as of the last read: `add_place` and `remove_place` do not change them.
- **Everything else stays plain HTTP**: `get_list` and the changes name a list by its id, as before.

### Sign-in

Signing in is the mirrored live browser on Google's own sign-in page (`accounts.google.com`), the same machinery as
TripIt and Polarsteps, approved by the owner on 2026-12-06 for this connector only (the record is on
[#96](https://github.com/IntelliTect-dev/Multiplex/issues/96)). The person types their password and second factor
into Google's page, shown live; Multiplex never sees them. The browser may go only to `accounts.google.com`,
`www.google.com`, `google.com` and `accounts.youtube.com` (one of Google's sign-in hops). The person is signed in once
the Maps page shows Google's session cookie (`SID`) and an account email (from the page's own data, or the "Google
Account: Name (email)" button). The session (the cookies and that email) is kept encrypted in the person's own store,
per person and per Google account, so "Continue as" offers it to their other clients. When Google stops showing the
session signed in, it is renewed once from the server's browser profile (at most once a minute per account). When the
renewal finds the person signed out, the tool says to reconnect; when it cannot renew just now (within that minute, or
the renewal failed), it says to try again shortly.

**Every call names the account by email** (`authuser=<email>`), never by index: Google falls back silently to whichever
account is first in the session, so before any list call the service checks that the Maps page names this email,
and refuses otherwise. It must appear as a whole address (not inside a longer one), plainly or escaped as the page's
scripts write it, and the page's own echo of `authuser=<email>` in its URLs does not count. This check reads the whole
page; once the real page has been seen, it should be anchored to the one field that names the account.

Reads reuse a Maps page (its tokens and that check) read with the same session for 5 minutes, so paging does not reload
it; every change reads it again. Logs name an account by a short hash (`acct-<10 hex>`), never its email, and an error
that quotes a redirect drops its `authuser`.

**Risks the person accepts by signing in:**

- **Google may refuse an automated-looking browser.** Google's sign-in can say the browser "may not be secure" and
  refuse, or ask for more checks. Nothing works around that; the person can try again later or use Google Maps
  signed out.
- **Google may lock an account it thinks is automated**, possibly with no recourse. That is why the live tests run only
  against a separate throwaway Google account, never the owner's main one.
- **Sign-in may need a host the browser is not allowed.** Only the four hosts above are allowed; a sign-in that goes
  through a country-specific Google host (such as `accounts.google.co.uk`) or another Google sign-in hop stops there.
- **The stored session covers the whole Google account**, not just Maps: whoever holds it could act as the person on
  any Google service. It is stored encrypted and used only for this person's own requests to `www.google.com`, but
  it is as sensitive as the account itself.

A future way to fold the two connectors into one is a host change that lets a connector make sign-in optional
([#302](https://github.com/IntelliTect-dev/Multiplex/issues/302)): then Google Maps could offer the signed-in tools
only to a person who chose to sign in.

### Requests (signed in)

The same calls as above with the session's cookies and `authuser=<email>`, plus (shapes from the shape-only pass of
2026-12-06, values invented in every test):

| Call | Request |
|---|---|
| Maps page | `GET /maps?authuser=<email>&hl=en&gl=us`: the page's `kEI`, `APP_OPTIONS[28]` (the write tokens) and `SNlM0e` (`at`) |
| Lists | Not sent by the service: Google's own page sends `GET /locationhistory/preview/mas` in the browser ([above](#saved-lists-read-in-the-browser-and-kept)). Its answer: own lists at `[29][3]`, followed at `[30][3]`; a list's `[0]` is `[<id or null>, <type>, [[<flag>]...]]`, `[4]` its name, `[12]` its place count |
| One list | `GET /maps/preview/entitylist/getlist?pb=<list>!2e2!3e2!4i500[!5B<page token, base64url>]!6m3!1s<kEI>!7e81!28e2!8i3!16b1`: list `[0]`, places `[0][8]`, next page `[1]` (empty on the last) |
| Create | `.../entitylist/create?pb=!3s<name>!5m3!1s<kEI>!7e81!28e2!9s<token 27>` |
| Rename | `.../entitylist/update?pb=<list>!2s<name>!4m3!1s<kEI>!7e81!28e2!6s<token 29>` |
| Delete | `.../entitylist/delete?pb=<list>!2m3!1s<kEI>!7e81!28e2!3s<token 25>` |
| Add / remove a place | `.../entitylist/createitem` or `deleteitem?pb=<list>!2m14!2m6!6m2!3d<lat>!4d<lng>!7m2!1y<hi>!2y<lo>!3s<name>!9m5!1m1!1e1!2m2!1y<hi>!2y<lo>!3m6!1s<event>!2s<event context>!4m1!2i<code>!7e81!28e2!4s<token 28 or 26>` |
| Reviews | the same `qv9Egd` call with `authuser=<email>`, the page's `kEI` in the request, `[10,"<continuation>"]`, page size 10, and `&at=<SNlM0e>` |

`<list>` is `!1m4!1s<id>!2e<type>!3m1!1e1`, with one more `!3m1!1e<flag>` per extra flag (Want to go has
`!1m6...!3m1!1e1!3m1!1e9`). A place's feature id `0x<hi>:0x<lo>` is sent as two signed 64-bit decimals. The signed-in
Maps page is not treated as a block for saying "unusual traffic" somewhere in its script; only `/sorry/`, 429 and 403
are.

### What is unproven

Everything signed in is built from shapes recorded on 2026-12-05 and 2026-12-06 and has never been sent by this
service: it is **unproven until the owner signs in once and the live test passes.** In particular:

- reading the lists at sign-in: the browser read was proven on 2026-12-09 against the Google test account (its session
  in a fresh headless Chrome, Google's Saved button, one lists call answered 200 and parsed), but not yet inside a real
  mirrored sign-in or a session renewal on the server; a list's answer with ids was seen only in the shapes recorded on
  2026-12-05 (the test account has only empty built-in lists);
- the event ids of an item change are made up in the recorded shapes (`_<19>-<2>:<4>`, a context, a 5-digit code);
- how the last page of a long list is marked (an empty `[1]` was seen only on an empty list);
- list types other than 1 (own) and 3 (Want to go): 2, 5 and 6 are read but never written;
- that the signed-in Maps page always names the account email, and the sign-in's email detection;
- the `accounts.youtube.com` hop during sign-in, and that no other host (such as a country-specific Google sign-in
  host) is needed;
- the user agent: the session is captured in the sign-in browser but sent with this service's own user agent, and
  Google may notice the mismatch;
- `APP_OPTIONS` is read as JSON after turning JavaScript `\xHH` escapes into JSON ones; other JavaScript-only forms
  in it would read as a layout change;
- create and rename were recorded with a plain name; a name with `!`, `*` or characters outside ASCII is escaped as
  the Maps page escapes text, which has not been seen working.

## Moved addresses

On 2026-12-07 the owner decided to make the signed-in connector the default
([#371](https://github.com/IntelliTect-dev/Multiplex/issues/371)):

| Connector | Before | Since #371 |
|---|---|---|
| Signed in | `/googlemaps-signedin/mcp`, "Google Maps - Signed In", tools `googlemaps-signedin_*` | `/googlemaps/mcp`, "Google Maps", tools `googlemaps_*` |
| Signed out | `/googlemaps/mcp`, "Google Maps", tools `googlemaps_*` | `/googlemaps-noauth/mcp`, "Google Maps - No Sign-In", tools `googlemaps-noauth_*` |

- **`/googlemaps-signedin/mcp` is gone**: it answers 404, like any address no service has. There is no redirect.
- **Stored Google sign-ins move with the connector.** When the server starts it moves each person's
  `users/{owner}/sites/googlemaps-signedin` folder (sessions, account list, browser profile) to `sites/googlemaps`, so
  "Continue as" still offers the account and no one signs in to Google again. Nothing is deleted: a `sites/googlemaps`
  folder that holds no sign-in is moved aside to `googlemaps.moved-aside-<time>` first, and if it already holds a
  sign-in it is kept and the old folder is moved aside instead (`googlemaps-signedin.moved-aside-<time>`), where it can
  be merged by hand. Running it again changes nothing (`Multiplex.Server`'s `MoveSiteData`, `SiteDataMover`). A folder
  that cannot be moved now (a file in use) stays where it is and is tried again at the next start.
- **Rolling back to an image older than this change makes people sign in to Google again**: their sign-ins now live
  under `googlemaps`, which an older image treats as the signed-out service, and the old image never moves them back.
- **Connectors must be added again.** Grants and tokens are not moved: they were issued for the old address and name.
  When the server starts it revokes every grant, token and pending authorization for `googlemaps-signedin`
  (`MovedSiteGrantRevoker`).
  - A connector added at `/googlemaps-signedin/mcp` stops working. Remove it, and add Google Maps at `/googlemaps/mcp`;
    the connect page offers the stored Google account under "Continue as".
  - A connector added at `/googlemaps/mcp` for the signed-out service now reaches the signed-in one. Its token names no
    Google account, so it is refused (401), its refresh token is refused too (`invalid_grant`, which revokes its grant),
    and the client asks to connect again, which needs a Google sign-in. To keep
    Google Maps without a sign-in, remove it and add Google Maps - No Sign-In at `/googlemaps-noauth/mcp` instead.

## Tests

- `tests/Multiplex.Tests/Services/GoogleMaps/`: request shapes (`GoogleMapsRequestsTests`), answer parsing against the
  fixtures (`GoogleMapsResponsesTests`), and every tool over `/googlemaps-noauth/mcp` on the real host with a fake Google
  behind it, including the pause after a block (`GoogleMapsMcpTests`).
- Hotels, restaurants and things to do (#414): the hotel request's stay and request blocks and stay checks
  (`GoogleMapsRequestsTests`), the hotel block and descriptions (`GoogleMapsResponsesTests`, from the hand-built
  `hotels-search.json`, `hotel-one.json`, `place-hotel.json`, `search-restaurants.json` and `search-things-to-do.json`:
  made up entirely in the recorded shapes, names starting "Fake", vendors "Vendor A/B", links `pc=fake-offer-N`), and
  every new tool over MCP with the fake Google (`GoogleMapsMcpTests`, and signed in in `GoogleMapsSignedInMcpTests`).
- `GoogleMapsLiveTests` (`[GoogleMapsLiveFact]`): every tool against the real Google Maps, nine paced requests. Opt in
  with `MULTIPLEX_LIVE_TESTS=1`:

  ```powershell
  $env:MULTIPLEX_LIVE_TESTS = '1'; dotnet test tests/Multiplex.Tests --filter "FullyQualifiedName~GoogleMapsLiveTests"
  ```

- Signed in: request shapes (`GoogleMapsListRequestsTests`), answers from hand-built fixtures
  (`GoogleMapsListResponsesTests`), the sign-in definition (`GoogleMapsSignInDefinitionTests`), and every signed-in
  tool over `/googlemaps/mcp` with a fake Google and a fake session store (`GoogleMapsSignedInMcpTests`),
  including both connectors in one host, writes never resent, renewal, and another account's session never used.
- Saved lists (#370): the kept copy, its daily read and the hourly refresh tool, the changes made here, the merge that
  keeps the lists over a capture that read none, and a caller's cancellation (`GoogleMapsSavedListsCacheTests`); reading them through a Maps page's own Saved button, against a fake
  `www.google.com` in a headless Chrome (`GoogleMapsSavedListsPageTests`, `[ChromiumFact]`).
- `GoogleMapsSignedInLiveTests` (`[GoogleMapsSignedInLiveFact]`): against the real Google Maps with the Google test
  account's saved session. **Use a separate throwaway Google account, never your main one: Google may lock an account
  it thinks is automated.** Test-only settings, read only by the test project:
  - `MULTIPLEX_LIVE_TESTS=1`;
  - `GOOGLEMAPS_TEST_SESSION_FILE`: the session file the test sign-in below saves;
  - `GOOGLEMAPS_TEST_ACCOUNT`: the test account's email. Required for every live run; the session must be signed in as
    it, or every test fails without naming the account it found;
  - `GOOGLEMAPS_ALLOW_WRITES=1`: also needed for the write test, which makes a dated throwaway list, adds and removes a
    place, and deletes the list again, even when the test fails.

  The read test reads the lists as sign-in does, but without a window: the session's cookies in a fresh headless Chrome (`MULTIPLEX_CHROMIUM`,
  required), Google Maps signed in as the test account, and the capture pressing Google's own Saved button. Then it reads
  a list with an id by plain HTTP when there is one, and a second page of reviews. Each skips, saying why, when a setting is
  missing or the file is gone (`GoogleMapsSignedInLiveGateTests` checks that).

#### The Google test account

The throwaway account is a **standing Google test account, used only by the live tests of Google services**: Google
Maps now, others later. **It is never a connector**: never add it to Claude, ChatGPT, Claude Code or any Multiplex
server, and never sign it in on a connect page. Its session never goes into a Multiplex server's session store or under
anyone's Multiplex identity; it lives only in a file on the owner's PC and in this repository's GitHub Actions secrets.

**Sign it in locally** (on the owner's PC, at the screen, from the repository root):

```powershell
$env:GOOGLEMAPS_TEST_ACCOUNT = '<throwaway email>'
dotnet run --project tests/Multiplex.GoogleTestSignIn
```

It opens Chrome on a fresh profile of its own (under `%LOCALAPPDATA%\Multiplex\test-signin-profiles\`, never your own
browser profile) at Google's sign-in page. Sign in to the test account yourself; it never types, reads or keeps a
password. When Google Maps shows the account signed in, it captures the session with the same rules as the server's
signed-in Google Maps connector's sign-in (`SignIn/GoogleMapsSignInDefinition.cs`: Google's `SID` cookie set on Google Maps, the
account read from the page, and every cookie for `https://www.google.com/` saved as the Cookie header), refuses any
account other than `GOOGLEMAPS_TEST_ACCOUNT`, closes the browser with CDP `Browser.close`, and deletes the profile. It
prints no cookie and no email. The session is saved, readable only by your Windows account, to
`%LOCALAPPDATA%\Multiplex\test-sessions\googlemaps.json` (or, when only it exists, to the `googlemaps-signedin.json` saved there
before [#371](https://github.com/IntelliTect-dev/Multiplex/issues/371), which keeps working), or to `GOOGLEMAPS_TEST_SESSION_FILE` when that is set
(never inside a git working tree). Chrome is found where it installs itself, or at `MULTIPLEX_CHROMIUM`. It refuses to
run where no person can be at the screen (input redirected, CI, a service). Keep the file between runs. Then:

```powershell
$env:MULTIPLEX_LIVE_TESTS = '1'; $env:GOOGLEMAPS_TEST_ACCOUNT = '<throwaway email>'
$env:GOOGLEMAPS_TEST_SESSION_FILE = "$env:LOCALAPPDATA\Multiplex\test-sessions\googlemaps.json"   # or googlemaps-signedin.json, saved before #371
$env:GOOGLEMAPS_ALLOW_WRITES = '1'   # only for the write test
dotnet test tests/Multiplex.Tests --filter "FullyQualifiedName~GoogleMapsSignedInLiveTests"
```

**Run them in CI.** Copy the saved session into the repository's GitHub Actions secrets (`GOOGLEMAPS_TEST_SESSION`
and `GOOGLEMAPS_TEST_ACCOUNT`) with the GitHub CLI, signed in as someone who may set them. The values go to
`gh secret set` on standard input, never on its command line, and are never printed:

```powershell
$env:GOOGLEMAPS_TEST_ACCOUNT = '<throwaway email>'
dotnet run --project tests/Multiplex.GoogleTestSignIn -- --push-secret
```

Then run the **googlemaps live tests** workflow (`.github/workflows/googlemaps-live.yml`) from the Actions tab (Run
workflow), or `gh workflow run googlemaps-live.yml`. It runs only when started by hand, never on a pull request or push,
because the repository is public. Like TripIt's functional tests it takes no inputs, and it runs the read tests only:
the write test runs locally, with `GOOGLEMAPS_ALLOW_WRITES=1`. It points `MULTIPLEX_CHROMIUM` at the runner image's Google Chrome (`/usr/bin/google-chrome`, checked first), which the read test runs headless to read the lists. It runs only from `main`, and it fails when no live test
passed (every one skipped). This CI path is unproven until its first green run: Google may invalidate a session replayed
from a GitHub runner's address, and the recovery is to sign in again and push the session again.

**When Google's session expires** (the live tests then fail as signed out), sign in again with the same command, and
push it to CI again with `--push-secret`.

**Other Google services.** The snapshot is what the signed-in Google Maps connector's sign-in captures: the cookies Chrome sends to
`https://www.google.com/`, which include Google's account-wide `.google.com` cookies, and the account's email. Another
Google service whose sign-in captures that same set can use this same file. One that captures different cookies (for
another host, such as `mail.google.com`, or more than the Cookie header) needs a snapshot of its own, captured with its
own sign-in definition. Today the signed-in Google Maps connector is the only Google service that signs in.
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
- Place `[203]` of "Fake Steak Room" and "Fake Taco Stand" in `search-restaurants.json` is written by hand for the week
  of 2099-12-21 (the steak room closed on Christmas, the taco stand open past midnight and closed Mondays), to test `openAt`.

`GoogleMapsFixtureScanTests` fails if any fixture holds a `maps/contrib/` or 21-digit account id other than the fakes,
a review id (plain, or base64 inside a token), a photo id, any picture on Google's image host, a `ved` or `usg`
token, or a `<token>:<13 digits>` session value. It writes each forbidden string with a character class, so the
test file never matches its own patterns.

The `signedin-*` fixtures are made up entirely, in the recorded shapes: lists such as "Coffee Crawl", ids starting
`fake`, tokens `fake-write-token-N:1700000000000`, the account `someone@example.test`. The scan also fails on any email
address outside `example.test`/`example.invalid` (plain, escaped or `%40`-encoded), a client event id, a `maps.app.goo.gl` share link
other than a `fake-` one, and a 22-character list id that does not start with `fake`.

## Icon

`src/Multiplex.Web/wwwroot/icons/googlemaps.png` is Google Maps' own icon: the largest square PNG its web app
manifest declares (`/maps/preview/pwa/manifest?source=ttpwa&hl=en`, named by the `/maps` page's
`<link rel="manifest">`), the 512x512
<https://www.gstatic.com/images/branding/productlogos/maps_2025_round/v1/web-512dp/logo_maps_2025_round_color_1x_web_512dp.png>,
fitted to 256x256 and reduced to a 256-color palette (7 KB) so ChatGPT's upload takes it. The page's
`<link rel="icon">` is a 32px `.ico` (`//www.google.com/images/branding/product/ico/web_maps_icon_32dp.ico`); it
names no apple-touch-icon. `googlemaps-noauth.png` is a copy of it.