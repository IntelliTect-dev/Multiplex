# Google Photos client library

`Multiplex.Sites.GooglePhotos` reads a Google Photos library through the calls the photos.google.com web app makes
(batchexecute), on the shared Google base `services/Google/src/Google.Web`. The calls and their answers are recorded in
[`../../docs/api-surface.md`](../../docs/api-surface.md) (#375).

`GooglePhotosClient` takes an `HttpClient` that already sends the signed-in Google session's cookies. Sign-in, pacing and
caching belong to the caller. It has no MCP tools yet.

| Method | Google call | What it reads |
|---|---|---|
| `SearchMonthAsync` | `EzkLib` | The items taken in one month, a page at a time |
| `SearchTextAsync` | `EzkLib` | The search box's semantic search |
| `SearchPersonAsync` | `EzkLib` | One person's items, by person key |
| `SearchMediaTypeAsync` | `EzkLib` | One kind of item, such as videos |
| `SearchRangeAsync` | `EzkLib` | Every item in a date range (one month search per month) |
| `GetDateIndexAsync` | `rJ0tlb` | Ranges of time with an item count each |
| `GetDetailAsync` | `VrseUb` | The item as the viewer opens it: original file URL, camera |
| `GetInfoAsync` | `fDcn4b` | The info panel: file name, time and zone, size, location, camera, description |

## Tests

- `tests/Multiplex.Tests/Services/GooglePhotos`: request shapes, answers from synthetic fixtures, and the client against
  a fake Google (expired tokens, sign-out, blocks, range edge cases).
- `GooglePhotosLiveTests` (`[GooglePhotosLiveFact]`, #435): one test that tries each read behavior once, paced, against the
  real Google Photos with the standing Google test account's session, the one the signed-in Google Maps live tests use.
  **Never use your main Google account: Google may lock an account it thinks is automated.** Not covered yet: person
  search (it needs a person key), `SearchRangeAsync`, second pages, the `authUser` path and the token refresh. Nothing it
  prints, passing or failing, holds a key, a file name, a URL or a time. The test account's library must hold a few photos that are not personal (stock or
  generated images) and a video.

  ```powershell
  $env:MULTIPLEX_LIVE_TESTS = '1'; $env:GOOGLEMAPS_TEST_ACCOUNT = '<test account email>'
  $env:GOOGLEMAPS_TEST_SESSION_FILE = "$env:LOCALAPPDATA\Multiplex\test-sessions\googlemaps.json"
  dotnet test tests/Multiplex.Tests --filter "FullyQualifiedName~GooglePhotosLiveTests"
  ```

  In GitHub Actions it runs in the hand-started `googlemaps live tests` workflow, after the Google Maps tests.
