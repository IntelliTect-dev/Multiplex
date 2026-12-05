# HAR reference catalogue -- references

Scrubbed reference captures: ground truth about someone else's API, kept so
that when a provider changes a payload the fix is re-capture and diff rather
than guesswork.

The table below is GENERATED from `catalogue.json`. Edit that file, then
re-run `render-har-catalogue.js`. Prose outside the markers is hand-written
and is never touched by the generator -- put provenance notes, the naming
convention and the re-capture recipe here.

Every `.har` here is leak-gated on every pull request by `verify-har-reference.js`
(`.github/workflows/har-references.yml`).

<!-- BEGIN GENERATED CATALOGUE -- edit catalogue.json, not this table -->

| File | Operation | Entries | Request bodies | Captured | Related |
|---|---|---|---|---|---|
| `nytimes/nytimes-gift-link-create-2026-11-29.har` | "Share full article" on an article never gifted before, signed in: the complete create cycle. (1) samizdat GraphQL GET getShareLink, variables {url}, answering data.user.shareCode {remaining, url} with url null -- no gift link exists yet. (2) samizdat GraphQL POST createShareLink, variables {url, pageId {pageViewId}}, answering data.createShareCode {remaining, url} -- the new gift link (article URL plus query parameter unlocked_article_code) and the gifts left. (3) getShareLink again, now answering with the url. All three carry the signed-in session cookie and an nyt-token header; all three have response bodies. The gift code is scrubbed by an operator literal. | 3 | 1 | 2026-11-29 | #179 |
| `nytimes/nytimes-gift-link-share-2026-11-29.har` | "Share full article" (gift link) on two articles. First article: two samizdat getShareLink GETs (variables {url}) answering data.user.shareCode {remaining, url} -- the existing gift link and how many gifts remain; no createShareLink was sent for it. Second article: getShareLink, then the createShareLink POST (variables {url, pageId {pageViewId}}), then getShareLink again; none of those three has a response body in the raw capture, so the created link's response shape is not witnessed here; gift-link-create witnesses it. The gift-link code (query parameter unlocked_article_code) was scrubbed by an operator literal. | 5 | 1 | 2026-11-29 | #179 |

<!-- END GENERATED CATALOGUE -->
