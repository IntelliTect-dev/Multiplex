# Trakt

Reads a [Trakt](https://trakt.tv/) account so an AI can explore what the person
watched and rated, their favorites, watchlist and lists, and pick what to watch
next. It also browses and searches Trakt's catalogue by genre, year and rating.
When asked, it changes the person's own account: it marks a title watched, rates
it, and adds it to or removes it from the watchlist.

## How it works

- It calls Trakt's public API v2 at `api.trakt.tv`, the same API the Trakt web
  app calls.
- Sign-in uses Trakt's device flow: the connect page shows a code, the person
  enters it at <https://trakt.tv/activate> and approves, then presses the
  button again. No password passes through the server.
- Access tokens last 7 days. A tool call renews a token that expires within a
  day and saves the new tokens at once, because Trakt's refresh tokens work
  only once.

## Setup

The server needs its own Trakt API app:

1. Sign in at <https://trakt.tv/oauth/applications/new>.
2. Name it, and set the redirect URI to `urn:ietf:wg:oauth:2.0:oob`.
3. Put its client ID in the server's environment as `Trakt__ClientId`. If
   Trakt issued a client secret, add it as `Trakt__ClientSecret`. A newer
   app that uses PKCE shows "Not issued" for the secret; it signs in with the
   client ID alone. On a Linux server deployed
   with `Deploy-MultiplexLinux.ps1`, add these lines to `~/multiplex/identity.env`
   (a file the deploy never writes; keep it mode 0600), then run
   `docker compose -p multiplex up -d --force-recreate` in `~/multiplex`.

Without them, the connect page and every tool say Trakt is not set up.

## Tools

| Tool | What it does |
|---|---|
| `trakt_get_account` | Username, VIP and limits |
| `trakt_get_genres` | Genres and their slugs |
| `trakt_get_watched` | Watched titles, plays, own rating; sort and genre filter |
| `trakt_get_ratings` | Own ratings, highest first, with the average per genre |
| `trakt_get_favorites` | Favorites |
| `trakt_get_watchlist` | Watchlist, genre filter |
| `trakt_get_lists` / `trakt_get_list_items` | Own lists and what is on them |
| `trakt_next_to_watch` | Picks from the watchlist or a list, scored by community rating plus genre affinity |
| `trakt_discover` | Trending, popular, anticipated, most watched and more, by genre, years and minimum rating |
| `trakt_get_recommendations` | Trakt's personal recommendations |
| `trakt_search` / `trakt_get_title` | Find a title; full details and related titles |
| `trakt_mark_watched` | Adds a movie, or a show's season or episode, to the history, now or at a given time |
| `trakt_rate_title` | Sets the person's own rating, 1 to 10 |
| `trakt_add_to_watchlist` / `trakt_remove_from_watchlist` | Changes the watchlist |

Trakt keeps every play it is sent, even the same one twice, so a change is never
retried. When Trakt gives no clear answer, the tool says so and asks the caller
to look before trying again.

## PowerShell

The `Trakt` module does the same from PowerShell 7.6 or later (it runs on .NET 10), as objects
on the pipeline. It uses the same client and the same queries as the tools.

```powershell
Import-Module ./services/Trakt/src/Trakt.PowerShell/bin/Debug/net10.0/Trakt.psd1
Connect-Trakt -ClientId $id -ClientSecret (Read-Host -AsSecureString)
Get-TraktNextToWatch -Genre comedy -Limit 3
Get-TraktList | Get-TraktListItem
Find-TraktTitle 'the matrix' | Get-TraktTitle -Related 5
```

- `Connect-Trakt` needs a Trakt API app, as the server does. Pass its client
  ID (and secret, if Trakt issued one), or set `Trakt__ClientId` (and
  `Trakt__ClientSecret`).
- It shows a code to enter at <https://trakt.tv/activate>, then waits until the
  person approves it. No password passes through PowerShell.
- The session lives only in the PowerShell process. The commands renew it
  before it expires.
- `Get-Help <command>` shows each command's description, from `TraktDocs`.

| Command | Tool it matches |
|---|---|
| `Get-TraktAccount` | `trakt_get_account` |
| `Get-TraktGenre` | `trakt_get_genres` |
| `Get-TraktWatched` | `trakt_get_watched` |
| `Get-TraktRating`, `Get-TraktGenreRating` | `trakt_get_ratings` |
| `Get-TraktFavorite` | `trakt_get_favorites` |
| `Get-TraktWatchlist` | `trakt_get_watchlist` |
| `Get-TraktList`, `Get-TraktListItem` | `trakt_get_lists`, `trakt_get_list_items` |
| `Get-TraktNextToWatch` | `trakt_next_to_watch` |
| `Get-TraktCatalog` | `trakt_discover` |
| `Get-TraktRecommendation` | `trakt_get_recommendations` |
| `Find-TraktTitle`, `Get-TraktTitle` | `trakt_search`, `trakt_get_title` |
| `Add-TraktWatched` | `trakt_mark_watched` |
| `Set-TraktRating` | `trakt_rate_title` |
| `Add-TraktWatchlistItem`, `Remove-TraktWatchlistItem` | `trakt_add_to_watchlist`, `trakt_remove_from_watchlist` |
