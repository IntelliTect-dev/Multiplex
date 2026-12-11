# Google Photos web API surface (#375)

**Status: the web app's features are recorded, or listed in the
[coverage checklist](#coverage-checklist) as read only, not recorded or
skipped, with the reason.** These
notes come from recorded sessions of photos.google.com (signed in, Chrome, the
web-api-discovery skill): two on 2026-12-09 and five on 2026-12-11. Shapes are
read only from references that pass the reference gate. No cookie, token,
personal photo or personal value is in this repository: shapes are given as
positions and types only.

All writes on 2026-12-11 ran on synthetic test items (generated images and one
generated video) in test albums. Every test item, creation and test album was
deleted forever at the end of the session; nothing in the owner's own library
was changed.

Recorded flows:

1. **Browse** (2026-12-09) -- open the library, scroll the grid, search a date
   range, open a photo's info panel, load thumbnails, download one original.
2. **Upload and edit (#377)** (2026-12-09) -- upload one synthetic JPEG,
   create an album holding it, crop it (save copy, and save in place).
3. **Upload and albums** (2026-12-11, part 1) -- upload 8 synthetic files
   (6 photos, a face drawing, a video; the reference keeps two upload samples), create two albums, rename one, add a
   text block and a location to an album, add photos to an album from the
   picker, remove a photo from an album.
4. **Info edits and editor** (part 2) -- set a description, favorite and
   unfavorite, set date, time and time zone, add, edit and remove a location,
   archive and unarchive, add to and remove from a Documents category, rotate,
   crop (save copy and save in place), revert.
5. **Search and collections** (part 3) -- free-text, date and place search,
   recently added, People, Places, Documents, Favorites, Videos and Screenshots
   views, one person page (read only).
6. **Sharing and account views, read only** (part 4) -- Updates, albums
   "Shared with me", one shared album and its activity, the partner page,
   Archive, Trash, Settings, Storage, Print store, Locked Folder.
7. **Downloads, creations, trash and delete** (part 5) -- download one item,
   a whole album and a 12-item selection, create a collage, an animation and a
   highlight video, play and download a video, move to Trash, restore, delete
   forever (only the 12 test items were selected), delete albums.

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
| POST | `photos.google.com/_/upload/uploadmedia/interactive` | 2 per file | Resumable upload: `start`, then `upload, finalize` (see [Upload](#upload)) |
| GET | `photos.google.com/search/<query id>` | -- | Search page. The id is URL-safe base64 of a small protobuf holding the query text and a time; `/search/_tra_` is "Recently added" |
| GET | `photos.google.com/share/<id>?key=<key>` | -- | A shared album, opened by its link |
| GET | `photos.google.com/partner/<id>` | -- | The partner-sharing page |
| GET | `photos.google.com/lockedfolder` | -- | Redirects to an `accounts.google.com` passkey challenge before it shows anything |
| GET | `lh3.googleusercontent.com/printing/<token>`, `lh3.google.com/rd-printing/<token>` | -- | Print store product images |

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

The 2026-12-11 recording (part 3) adds more `[7]` query forms. `EzkLib` is
the one search RPC for every search the app runs:

| `[7]` | Search |
|---|---|
| `[<text>]` | Free text. The search is semantic (it matched objects in photos, a date written as "November 22 2026", and a place name), not only file names or captions |
| `[null, [[[[[null, <person cluster key>]]]]]]` | One person's photos (the People page links here) |
| `[<text>, [[[null x 13, [[[]]]]]]]` | Text with an extra filter block. Both samples had empty text; the role is not proven |
| `[null, [[[null, null, null, null, [<type>]]]]]]` | A media-type collection. Only one `<type>` value (1) was seen, from the Videos view |

On these forms `[2]` carries the page token from the second page on, and
`[8]` is null or a number.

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

**Library listing -- `lcxiM`.** The 2026-12-11 recordings show
`lcxiM` `[null, <ms>, <count or null>, null, 1, 1, <ms>]` (count 50), sent from
the viewer, returning item records by time. It is probably the grid listing
around a point in time. On the 2026-12-09 library page the first screen of
items came with the page HTML (`AF_initDataCallback` blocks), which this
document does not cover.

#### Date index -- `rJ0tlb`

Sent while the grid loads and scrolls. **Request** `[<token>, null, 1]`.
**Response** `[<int>, [[start ms, end ms, count, <int>], ...], <token>]`: the
library cut into time ranges with an item count each, and the token for the
next call. A client can use it to find which pages cover a date range.

#### Item detail -- `VrseUb`

Sent when a photo opens. **Request** `[<media key>, null, null, 1]`, sometimes with more positions (`[5]` 1, `[7]` `[1]`).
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
| `yQelMe` | `[<page token or null>, null, null, [[<kind>, null, <n>]]]` | **Collections list.** Sent from People, Places and Documents (one `<kind>` each) and from the viewer. Returns `[<next token>, [[<n>, [<cluster>, ...]]]]`; each cluster starts with `[<cluster key>, [<cover url>, <label>]]`. A person cluster key is what `EzkLib`'s person query takes |
| `sCpehe` | `[[[<string>]], [null, [null, null, [null, <n>]]]]` | Sent with a search page; returns one cluster record. Probably the header of a person or place result |
| `O3G8Nd`, `eNG3nf` | -- | Probably the signed-in account and its storage settings |
| `fYs1bd`, `KI4Ef`, `coHGbf`, `zKAP2e`, `frGlJf`, `x5vKt`, `gJL1hd`, `EX1ySd`, `EzwWhf`, `F2A0H`, `Ub27zf`, `nQy5td`, `Inlv4` | -- | Page start-up, polling, feature flags and telemetry; not needed by a client |

### Upload

Recorded in part 1 (8 files uploaded; the reference keeps two samples), and again by the editor's "Save copy".

1. **Duplicate check -- `swbisb`.** Request `[[<hash>, <hash>, ...], null, 3, 0]`,
   one string per file (a content hash, by its length and timing). It returned
   `[]` for files the library does not hold.
2. **Start.** `POST /_/upload/uploadmedia/interactive` with
   `x-goog-upload-command: start`. This entry is not in the gated references
   (see below), so its details are not documented here. It follows Google's
   resumable-upload protocol: the response names the url the bytes go to.
3. **Bytes.** `POST <x-goog-upload-url>` with
   `x-goog-upload-command: upload, finalize` and `x-goog-upload-offset: 0`,
   the file as the body. The response body is an **upload token** (a long
   base64 string).
4. **Commit -- `mdpdU`.** Request
   `[[[<upload token>, <file name>, <time ms>, 2, 2]]]` (the editor's Save
   copy sends 4 elements, without the last). Response
   `[[[<upload token>, [<media key>, [<url>, <w>, <h>, ...], <time ms>, <dedup id>, ...], 0]]]`:
   the new item's media key and dedup id. Until this call the bytes are not in
   the library.

The start request's 14-byte body is the one part of these recordings the
reference gate rejects ([#401](https://github.com/IntelliTect-dev/Multiplex/issues/401)),
so the references used here leave those entries out.

### Albums

| RPC id | Request | Response | What it does |
|---|---|---|---|
| `E1Cajb` | `[[<media key>, ...], null, <title>]` | `[<album key>, [<s>, <s>], [[[<s>, <s>, <n>], ...]]]` | **Create an album** holding the items |
| `E1Cajb` | `[[<media key>, ...], <album key>]` | `[<album key>, [<s>], [[[<s>, <s>, <n>]]]]` | **Add items** to an existing album |
| `SVP9Xd` | `[<album key>, <title>]` | `[]` | **Rename** an album |
| `qVm9z` | `[[<album key>], [[[[[<s>]], <n>], [<n>, [<text>]]]]]` | the album's enrichments | **Add a text block** to an album |
| `qVm9z` | `[[<album key>], [[[[null, [<s>]], <n>], [<n>, null, [null, [[<n>, null, null, <name>, <address>, [<lat>, <lng>], [<place id>]]]]]]]]` | the album's enrichments | **Add a location** to an album |
| `ycV3Nd` | `[[<album item key>]]` | `[]` | **Remove an item** from an album (the item stays in the library). The key is the item's key within the album |
| `Lvy0y` | `[<n>, [<album key>], ...]` | `[]` | Sent when an album edit is saved; probably the album's arrangement. Role not proven |
| `SXol3b` | `[[[<key>, <n>], ...]]` | `[[[<key>, <n>, <long string>], ...]]` | Sent by the "Add photos" picker; maps picker items to library items. Role not proven |
| `Z5xsfc` | `[<page token or null>, null, null, null, <1 or null>, null, <3 or null>, <count>, [2], 5]` | `[[<album record>, ...], <next token>]` | **List albums.** `[8]` was `[2]` in every call, so how the All / My albums / Shared with me filter is sent is not known |
| `snAcKc` | `[<album key>, null, null, null, 1]` | `[null, [<item record>, ...], ...]` | **Read an album's items** (also used for a shared album, see below) |

**Delete an album:** see [Trash and delete](#trash-and-delete).

### Item edits (info panel)

All recorded in part 2 on synthetic items. Each returns `[]` unless shown.
Most of these take the item's 27-character **dedup id** (`EzkLib` item `[3]`),
not its 44-character media key; the table says which.

| RPC id | Request | What it does |
|---|---|---|
| `AQNOFd` | `[null, <text>, <dedup id>]` | **Set the description** (caption). `fDcn4b` `[1]` then returns it |
| `Ftfh0` | `[[[null, <dedup id>]], [<1 or 2>]]` | **Favorite** (1) or **unfavorite** (2). Returns the updated item records |
| `Fu2CPc` | `[<n>]` | Returns the time-zone list `[[[<offset>, <id>, <display name>], ...]]`; loaded when the date editor opens |
| `DaSgWe` | `[[[<dedup id>, <time in seconds>, <offset in seconds>]]]` | **Set date, time and time zone** (seconds here, where reads use ms) |
| `EtUHOe` | `[[[null, <dedup id>]], [2, [<lat x 10^7>, <lng x 10^7>], [[<lat>, <lng>], [<lat>, <lng>]], [null, null, <n>], <place id>]]` | **Set a location**: the point, a viewport box and a place id |
| `EtUHOe` | `[[[null, <dedup id>]], [1]]` | **Remove a location** the user added |
| `w7TP3c` | `[[[null, [<1 or 2>], [null, <dedup id>]]], null, 1]` | **Archive** (1) or **unarchive** (2), by order of the recording |
| `KMcZaf` | `[[[[<media key>], [[<category id>]]]]]` (media key) | **Add to a Documents category** (for example Notes) |
| `KMcZaf` | `[null, [[[<media key>], [[<category id>]]]]]` | **Remove from** that category |

A location written by the camera (EXIF GPS) cannot be changed or removed on
the web: the app says "Can't edit locations added by your camera". Only a
location added in Google Photos can be.

### Editor

| RPC id | Request | What it does |
|---|---|---|
| `qbU1tc` | `[[[[null, <dedup id>], [<n>]]]]` | **Rotate** without opening the editor. One sample: rotate left sent 4, probably an enum, not degrees. Returns the item records with the new width and height |
| `blI3Xc` | `[<media key>]` | Opens the editor: returns the current edit list, crop box and original key |
| `N4TYye` | `[<media key>]` | Reads an item's edit state |
| `jBfjcb` | `[<media key>, [[[<edit ops>]], <n>, null, null, [[null, <n>, <n>], null, [<w>, <h>]], ..., <s>], <s>, null, null, <n>]` | **Save in place.** Returns `[<n>, <n>]`. **Revert** is the same RPC with a null edit list and `[1][1]` 2 instead of 1; it returned `[1, 3]` |

**Save copy** renders the edit in the browser and uploads it as a new file:
the [upload](#upload) sequence, then `mdpdU`. The copy is a new item whose
file name gains `-EDIT`.

### Downloads

| Step | RPC id | Request | Response |
|---|---|---|---|
| One item | -- | -- | The original bytes from the `=s0-d-I` url (see [Item detail](#item-detail----vrseub)) |
| One item (from the viewer's Download, a video here) | `pLFTfd` | `[[<media key>]]` | `[<string>]`; probably the download link or job |
| Whole album as a zip ("Download all") | `P3pCwd` | `[[<album key>]]` | `[<job id>]` |
| A selection as a zip | `yCLA7` | `[[[<media key>], ...]]` | `[<job id>]` |
| Poll the zip job | `dnv2s` | `[[<job id>]]` | `[[[[<job id>, <state>], <n>]]]` while it builds; when ready `[[[[<job id>, <state>, [[<name>, <url>, <size>, <n>]], <n>], <n>, <n>]]]` |

The app polls `dnv2s` about every 1.5 seconds until the url appears, then
fetches the zip from a `*-photos-data-export.googleusercontent.com/download/...`
host. The leak gate showed that the hand-off also passes through
`takeout.google.com` and an `accounts.google.com` redirect; those entries were
removed from the reference, unread, because the scrubber left an account id in
them
([#402](https://github.com/IntelliTect-dev/Multiplex/issues/402)).
`EWgK9e` (12 keys in, the 12 item records out) was sent with the selection
before the zip started.

### Creations

| RPC id | Request | Response | What it does |
|---|---|---|---|
| `SGvy5b` | `[2, [[<media key>], ...]]` | `[[<new key>], <s>, <s>, <n>, <n>]` | **Create a collage** (2 to 9 items) |
| `SGvy5b` | `[1, [[<media key>], ...]]` | same | **Create an animation** (2 to 50 items) |
| `nBMW4e` | `[[[<media key>], ...], [null, [103, null, 1]]]` | `[[<movie key>]]` | **Create a highlight video** from chosen items ("Create your own video") |
| `feDIUb`, `ap8Ai` | -- | suggestions | Sent as `/movies/create` opens; `ap8Ai` returns the suggested people and themes |
| `hkkyDd` | `[[<media key>, ...]]` | the clips as item records | Loads the movie editor (`/movie/<key>/edit`) with the movie's source items |
| `wiVIF` | `[<movie key>]` | `[[<s>, {...}]]` | Sent once from the movie editor when Save was pressed; probably **save** |

Each creation is a new library item; it is deleted like any other item.

### Trash and delete

| RPC id | Request | What it does |
|---|---|---|
| `XwAOJf` | `[null, 1, [<dedup id>, ...], <n>, null x 5, 2]` | **Move to Trash** |
| `XwAOJf` | `[null, 3, [<dedup id>, ...], 2]` | **Restore** from Trash |
| `XwAOJf` | `[null, 2, [<dedup id>, ...], 2]` | **Delete forever** the listed items (from Trash) |
| `nV6Qv` | `[null, null, [[<album key>, null, 0]]]` | **Delete an album**. The items stay in the library |

`XwAOJf` takes the items' 27-character **dedup ids** (`EzkLib` item `[3]`),
not their media keys. `[1]` picks the action. The response is
`[[<media key>, ...]]`. For the 12-item selection both Trash and Delete
forever returned 20 media keys; why is not known (related items such as
edited copies or creations' sources are a guess). The app warns first that trashed items leave
every shared place too. **Empty trash** was not pressed: it would
delete the owner's real trashed items, so it is not recorded.

### Sharing, partner and account views (read only)

Recorded in part 4 by opening each page. Nothing was shared, and no setting
was changed.

| RPC id | Page | Request | What it returns |
|---|---|---|---|
| `snAcKc` | `/share/<id>` | `[<share id>, null, null, <share key>]` | The shared album's items |
| `UJlKrf` | `/share/<id>` | `[<s>, <s>]` | `[]`; sent as the shared album opens |
| `CkpYK` | `/share/<id>` | `[[[<s>], null, <n>, <s>, <n>, <n>]]` | `[null, <token>]`; activity paging |
| `wQ6iqd` | `/share/<id>` | `[[<album key>], null, <s>, [<n>]]` | The **activity feed**: comments and likes, each with its author record |
| `wGF44d` | `/share/<id>` | `[[<album key>], <s>, <n>, [<n>]]` | `[]`; probably marks the activity as seen |
| `e9T5je` | `/partner/<id>` | `[null, null, [null, [[[<n>, <n>]]], [<s>], [null, <s>], <n>]]` | The items the partner shares |
| `Ng9LUb` | `/partner/<id>` | `[[<s>], [<s>]]` | `[]`; probably marks the page as seen |
| `BjLm1d` | `/updates` | `[]` | `[]`; probably marks updates as seen |
| `XDs6zc` | `/quotamanagement` | `[[<n> x 4], [...]]` | **Storage use**: four `[<n>, <n>, <n>, <n>, <label>]` rows and the account's plan block |
| `eHK21` | `/printstore` | `[[null, null, null, [<n> x 10], ...]]` | The print store's products, each with image urls |

`/settings`, `/archive` and `/trash` sent only the start-up calls listed under
[Other RPCs](#other-rpcs); their content comes with the page.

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

## Coverage checklist

Every feature the photos.google.com web app offered on 2026-12-11.
**Recorded** means the calls are documented above. **Read** means the page
was opened and its calls documented, but nothing was changed. **Not on web**
means the web app does not offer it. **Skipped** gives the reason.

| Area | Feature | Status |
|---|---|---|
| Library | List the grid, date index | Recorded (`lcxiM`, `rJ0tlb`; the first screen comes with the page HTML) |
| Library | Item detail, info panel, metadata read | Recorded (`VrseUb`, `fDcn4b`) |
| Library | Download one item, original bytes | Recorded |
| Library | Download a selection or an album as a zip | Recorded (`yCLA7`, `P3pCwd`, `dnv2s`) |
| Upload | Upload photos and a video | Recorded (`swbisb`, upload, `mdpdU`) |
| Search | Free text, date, place | Recorded (`EzkLib`) |
| Search | Suggestions while typing | Recorded (`ZSBAec`) |
| Search | Recently added, Videos | Recorded (`EzkLib`, `/search/_tra_`) |
| Search | Screenshots, Favorites views | Opened, but no call of their own is in the references; the media-type form is evidenced for Videos only |
| Collections | People, Places, Documents lists | Read (`yQelMe`) |
| Collections | One person's photos | Read (`EzkLib` person query) |
| Edit info | Description | Recorded (`AQNOFd`) |
| Edit info | Favorite / unfavorite | Recorded (`Ftfh0`) |
| Edit info | Date, time, time zone | Recorded (`DaSgWe`, `Fu2CPc`) |
| Edit info | Add, change, remove a location the user added | Recorded (`EtUHOe`) |
| Edit info | Change or remove a camera (EXIF) location | Not on web ("Can't edit locations added by your camera") |
| Edit info | Archive / unarchive | Recorded (`w7TP3c`) |
| Tags | Add to / remove from a Documents category | Recorded (`KMcZaf`) |
| Tags | Face tag: name a face, remove a name | Skipped for now: needs a real face (the synthetic face was not detected). The owner approved one selfie for this; recorded in a follow-up |
| Tags | Person page menu (rename, remove label, hide face, change feature photo) | Skipped: each changes the owner's real People data. Opened read only |
| Editor | Rotate | Recorded (`qbU1tc`) |
| Editor | Adjust, filter and other editor tools | Not recorded separately; they probably save through the same `jBfjcb` edit list as crop, whose ops are not decoded |
| Editor | Crop, save copy, save in place, revert | Recorded (`blI3Xc`, `jBfjcb`, upload + `mdpdU`) |
| Editor | Video trim or edit | Not on web for the test video (no editor offered) |
| Albums | Create, rename, add items, remove an item | Recorded (`E1Cajb`, `SVP9Xd`, `ycV3Nd`) |
| Albums | Text block, location enrichment | Recorded (`qVm9z`) |
| Albums | List albums | Recorded (`Z5xsfc`); how the All / Mine / Shared filter is sent is not known |
| Albums | Read an album's items | Recorded (`snAcKc`) |
| Albums | Set the album cover, sort order | Not recorded (offered in the album menu; not exercised) |
| Albums | Delete an album | Recorded (`nV6Qv`) |
| Albums | Share an album, invite, make a link | Skipped: it shares with other people; read only by instruction |
| Creations | Collage, animation, highlight video | Recorded (`SGvy5b`, `nBMW4e`, `wiVIF`) |
| Trash | Move to Trash, restore, delete forever | Recorded (`XwAOJf`) |
| Trash, Archive | List their items | Read (pages opened; items come with the page) |
| Selection | Bulk edits on a selection (date, location, favorite, archive) | Not recorded; offered in the selection menu. The single-item calls take lists, so they probably cover it |
| Sharing | Share a single photo or make a link | Skipped: it shares with other people |
| Other | Map view, memories, Utilities | Not recorded |
| Trash | Empty trash | Skipped: it would delete the owner's real trashed items |
| Sharing | Updates page | Read (`BjLm1d`) |
| Sharing | A shared album, its items and activity | Read (`snAcKc`, `wQ6iqd`, `CkpYK`) |
| Sharing | Comment or like in a shared album | Skipped: visible to other people |
| Sharing | Partner page | Read (`e9T5je`) |
| Sharing | Partner settings | Skipped: changes what another person sees |
| Locked Folder | List, move in or out | Skipped: the page asks for a fresh passkey sign-in first, which the recording did not do |
| Account | Settings page | Read (start-up calls only) |
| Account | Change a setting | Skipped: changes the owner's account |
| Account | Storage use | Read (`XDs6zc`) |
| Print store | Product list | Read (`eHK21`) |
| Print store | Order prints | Skipped: a purchase |

## Gaps

- **Gate exceptions.** Two kinds of entry are left out of the references:
  the upload-start requests ([#401](https://github.com/IntelliTect-dev/Multiplex/issues/401))
  and the Takeout / account-chooser redirects of a zip download
  ([#402](https://github.com/IntelliTect-dev/Multiplex/issues/402)). Their
  headers are described above; no value from them is used.
- **Face tags** are not recorded yet (see the checklist).
- **`fDcn4b` positions 18-20** need a re-check: in the 2026-12-11 references
  `[18]` is null or a 15-element entry, `[19]` holds a key and url, and `[20]`
  holds the collection-shaped entries.
- **The editor's edit ops** inside `jBfjcb` are not decoded.
- **Library listing.** `lcxiM`'s role is inferred, and the first screen of
  items that comes with the page HTML is not documented.
- **Date ranges.** Only month searches were seen. A date-range argument, if
  the app has one, was not recorded.
- **Location order** rests on samples from one area; one sample elsewhere
  would confirm it.
- **Roles marked "probably" or "not proven"** (`Lvy0y`, `SXol3b`, `sCpehe`,
  `pLFTfd`, the "mark as seen" calls) are inferred from when they were sent.
- **The catalogue** for these runs is still all "Observed"; no row is
  confirmed yet.
- **`/_/PhotosUi/idv/`** is unexplained.
