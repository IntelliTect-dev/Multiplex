# Google Photos web API surface (#375) -- first notes

**Status: browse shapes documented; upload, edit and delete not yet.** These
notes come from two recorded sessions of photos.google.com on 2026-12-09
(signed in, Chrome, the web-api-discovery skill). Since the scrubber fix in
#382 the scrubbed **browse** recording passes the reference gate, so the
shapes below are read from it. The **upload** recording still fails the gate
(see [Gaps](#gaps)), and the project rule is to read shapes only from a
recording that passes it. No cookie, token, personal photo or personal value
is in this repository: shapes are given as positions and types only.

Recorded flows:

1. **Browse** -- open the library, scroll the grid, search a date range
   (Nov 15 - Dec 9 2026), open a photo's info panel, load thumbnails, download
   one original.
2. **Upload and edit (#377)** -- upload one synthetic JPEG at original quality,
   create the album "MediaVault metadata test" holding it, open its info panel,
   download it, crop it (save copy, and save in place), download the edits.

## Hosts

| Host | Used for |
|---|---|
| `photos.google.com` | The app, and its RPC endpoint `/_/PhotosUi/data/batchexecute` |
| `photos.fife.usercontent.google.com` | Photo and video bytes: `/pw/<token>=<options>` |
| `lh3.googleusercontent.com`, `lh3.google.com` | More image bytes: `/fife/<token>`, `/pw/<token>` |

## Endpoints seen

| Method | Path | Calls (browse run) | What it does |
|---|---|---|---|
| POST | `photos.google.com/_/PhotosUi/data/batchexecute` | 48 | All app data, as batched RPCs (below) |
| POST | `photos.google.com/_/PhotosUi/idv/` | 6 | Unknown |
| GET | `photos.fife.usercontent.google.com/pw/<token>=<options>` | 367 | Thumbnails, full images, downloads, video streams |
| GET | `photos.fife.usercontent.google.com/accounts/SetOSID` | 1 | Probably the sign-in hand-off to the content host |
| GET | `photos.fife.usercontent.google.com/generate_204` | 1 | Connectivity check |
| GET | `lh3.googleusercontent.com/fife/<token>`, `lh3.google.com/fife/<token>` | 6 + 6 | Image bytes |

### batchexecute

Confirmed from the browse reference:

- **Request.** `POST /_/PhotosUi/data/batchexecute`, form-encoded, body keys
  `f.req` and `at` (the page's XSRF token). `f.req` is
  `[[[rpcid, "<json args as a string>", null, <tag>]]]`. The tag is
  `"generic"` on start-up, `rJ0tlb`, `ZSBAec` and `EzkLib` calls, and `"1"` or
  `"2"` on the detail calls, also when the request holds one RPC. It follows
  the RPC, not the batch size. Query keys:
  `rpcids`, `source-path`, `f.sid`, `bl`, `hl`, `soc-app`, `soc-platform`,
  `soc-device`, `_reqid`, `rt`.
- **Headers.** The Google sign-in cookies, `x-same-domain`, and
  `x-goog-ext-353267353-jspb`; some calls add `x-goog-batchexecute-bgr`. There
  is no bearer header.
- **Response.** `)]}'`, a blank line, then length-prefixed chunks. Each chunk is
  a JSON array of rows; the row `["wrb.fr", rpcid, "<json result as a string>", ...]`
  carries one RPC's result.

Shapes below use `[i]` for a position in the decoded JSON array. Types:
*key* is a 44-character media key, *ms* a Unix time in milliseconds, *url* a
content URL (see [Image URLs](#image-urls)).

#### Month search -- `EzkLib`

Every `EzkLib` call in the recording was sent from a search page. It returns the
items of a search, with paging. Two request forms were seen, and both are
**month searches**:

- **Structured month.** `[7]` is
  `[null, [[[null, null, null, [[<year>, <month>, 0]]]]]]`. Every item returned
  has a taken time in that year and month.
- **Text.** `[7]` is `[<query text>]`, `[8]` is 3 and `[9]` is `[1, 1]`. The
  recorded query had the shape `<Month> <year>`, and every item returned fell
  in that month.

Other request positions: `[4]` a requested count (50 or 100; null on a
continuation), `[2]` the next-page token from the last response (omitted on
the first page), `[6]` 1 or 2, `[10]` a number string.

No date-**range** search was seen: the recording of the "Nov 15 - Dec 9"
search holds only month searches. A client can cover a range with one month search per
month and filter on the taken time.

**Response.** `[0]` a list of items, `[1]` the next-page token (empty on the
last page). Each item:

| Position | Content |
|---|---|
| `[0]` | media key |
| `[1][0]`, `[1][1]`, `[1][2]` | base image url, width, height |
| `[2]` | taken time (ms) |
| `[3]` | a unique id per item, usually 27 characters. The same id is `VrseUb` `[0][3]`, `fDcn4b` `[11]`, and what `CuHOKd` returns; probably a dedup key |
| `[4]` | time-zone offset of the taken time, in ms (a multiple of 15 minutes) |
| `[5]` | a second time (ms), almost always at or after the taken time; probably upload or last change |
| `[6]` | `[<32-character id>]`, the same on every item; probably the owner |
| `[15]` | an object keyed by large numbers: extension fields |

**Library listing is not yet documented.** On the library page (`/`) the only
data RPC while the grid scrolled was `rJ0tlb`. The grid items probably come
from data embedded in the page HTML (`AF_initDataCallback` blocks), which this
document does not cover yet.

#### Date index -- `rJ0tlb`

Sent while the grid loads and scrolls. **Request** `[<token>, null, 1]`.
**Response** `[<int>, [[start ms, end ms, count, <int>], ...], <token>]`: the
library cut into time ranges with an item count each, and the token for the
next call. A client can use it to find which pages cover a date range.

#### Item detail -- `VrseUb`

Sent when a photo opens. **Request** `[<media key>, ..., [5] 1]`, usually with `[7]` = `[1]`.
**Response:**

| Position | Content |
|---|---|
| `[0]` | the item, in the same layout as an `EzkLib` item; `[0][1][8][4]` holds the camera block below |
| `[1]` | the **original download** url: `photos.fife.usercontent.google.com/pw/<token>=s0-d-I` |
| `[3]` | probably the owner and sharing block |
| `[7]` | a second download url: `lh3.google.com/pwu/<token>=s0-d-U-I` |
| `[12]` | a second image url (a different token from `[0][1][0]`, no options) |

#### Info panel -- `fDcn4b`

Sent when the info panel opens. **Request** `[<media key>]`.
**Response** `[[ ... ]]`; inside the first element:

| Position | Content |
|---|---|
| `[0]` | media key |
| `[1]` | probably the description (empty in every sample) |
| `[2]` | file name |
| `[3]` | taken time (ms) |
| `[4]` | time-zone offset (ms) |
| `[5]` | size in bytes (probably) |
| `[6]`, `[7]` | width, height |
| `[9][0]` | **location**: `[latitude x 10^7, longitude x 10^7]`. The order is inferred: in every sample only the second value exceeds 90 degrees. All samples are from one area |
| `[9][3]` | a small integer; probably the location's source or accuracy |
| `[13]` | a second location with place names |
| `[18]` | probably an album or collection the item belongs to (the same shape as the collection entries of `O3G8Nd`) |
| `[19]` | a related media item (key, url, width, height), for example the other half of a motion photo |
| `[20]` | probably people: an id per entry, some linked to a 56-character face id |
| `[21]` | face boxes: `[[<face id>], [four floats], ...]` |
| `[23]` | camera: `[0]` make, `[1]` model, `[3]` f-number, `[4]` focal length, `[5]` ISO, `[6]` exposure time |

#### Other RPCs

| RPC id | Request | What it does |
|---|---|---|
| `ZSBAec` | `[[[["<typed text>", null, n]], ...]]` | Search suggestions: sent at page start with no text, then as the user types |
| `CuHOKd` | `[[[[<media key>]]]]` | Returns the item's dedup id; sent with the detail view |
| `xPf9xf` | `[[null, [[<media key>]]]]` | Per-item state sent with the detail view; role not tied down |
| `yQelMe` | `[null, null, null, [[5]]]` | A list of recent items with taken time; probably "memories" |
| `O3G8Nd`, `eNG3nf` | -- | Probably the signed-in account and its storage settings |
| `fYs1bd`, `KI4Ef`, `coHGbf`, `feDIUb`, `zKAP2e`, `frGlJf`, `x5vKt` | -- | Page start-up, settings and telemetry; not needed by a client |

### Image URLs

A photo is addressed by an opaque `<token>` (`AP1Gc...`), and options follow
`=`. The meanings below are inferred from when each URL was fetched:

| Suffix | Meaning |
|---|---|
| `=w<W>-h<H>-no` | Grid thumbnail, at most W x H. Append to the base url from `EzkLib` `[1][0]` |
| `=w<W>-h<H>-k-rw-no` | A small WebP placeholder (32 to 72 px wide) |
| `=w<W>-h<H>-s-no-gm` | A large view in the photo viewer |
| `=s0-d-I` | Fetched for Download; probably the original file |
| `...=0` | The form the Download button finally fetched, with `Content-Disposition: attachment` |
| `=mm,dash-rf-vf,dr.sdr,sdrCodec.vp9.h264` | Probably a video stream manifest (videos, motion photos) |

The download returned the original bytes: an original-quality upload came back
byte-identical (see [metadata-roundtrip.md](metadata-roundtrip.md)).

## Gaps

- **Upload, album, edit and edit/copy linkage.** The scrubbed upload recording
  still fails the reference gate on 3 entries: short form-encoded request
  bodies (14 characters each) with no recognisable structure. The gate reports
  no secret. The 49 binary bodies that also failed before #382 now pass. Until
  the recording passes, its shapes stay undocumented here.
- **Delete** was not recorded in either session.
- **Library listing.** No RPC listed the library grid's items; they probably
  come from the page HTML. That path is not documented yet.
- **Date ranges.** Only month searches were seen. A date-range argument, if
  the app has one, was not recorded.
- **Location order** rests on samples from one area; one sample elsewhere
  would confirm it.
- **The catalogue** for the browse run is still all "Observed"; no row is
  confirmed yet.
- **`/_/PhotosUi/idv/`** is unexplained.
