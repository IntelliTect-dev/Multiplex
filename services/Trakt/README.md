# Trakt

Reads a [Trakt](https://trakt.tv/) account so an AI can explore what the person
watched and rated, their favorites, watchlist and lists, and pick what to watch
next. It also browses and searches Trakt's catalogue by genre, year and rating.
It changes nothing on Trakt.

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
3. Put its client ID and secret in the server's environment as
   `Trakt__ClientId` and `Trakt__ClientSecret`.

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
