# Google Photos web API surface (#375) -- first notes

**Status: observed, not yet a reference.** These notes come from two recorded
sessions of photos.google.com on 2026-12-09 (signed in, Chrome, the
web-api-discovery skill). They name the endpoints, RPC ids and URL forms that
the web app used. Request and response **shapes are not documented yet**: the
scrubbed browse recording does not pass the reference gate (see
[Gaps](#gaps)), and the project rule is to read shapes only from a recording
that passes it. No cookie, token or personal photo is in this repository.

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

From general knowledge of Google's web RPC envelope, not read from these recordings (to confirm against a passing reference): a form-encoded POST whose `f.req`
holds `[[[rpcid, "<json args>", null, "generic"]]]`, with `rpcids=<id,...>`,
`source-path`, `f.sid`, `bl`, `hl` and `_reqid` in the query, and the `at`
(XSRF) token in the body. The response is expected to be the `)]}'` -prefixed chunked
`wrb.fr` format, and auth the Google sign-in cookies plus the `at` token from
the page rather than a bearer header. Both are unconfirmed.

RPC ids seen, with what the page was doing when each was sent:

| RPC id | Seen when |
|---|---|
| `rJ0tlb` | Loading and scrolling the library grid |
| `EzkLib` | Searching (the date-range search) |
| `fDcn4b` | Opening a photo (detail and info panel) |
| `VrseUb`, `xPf9xf`, `yQelMe`, `CuHOKd` | Seen during the photo and search steps; roles not yet tied down |
| `ZSBAec`, `fYs1bd`, `O3G8Nd`, `KI4Ef`, `coHGbf`, `feDIUb`, `zKAP2e`, `frGlJf`, `eNG3nf`, `x5vKt` | Page start-up and navigation; roles not yet tied down |

The upload, album and edit RPCs are in the second recording. Its scrub is being
re-run after a fix to the scrubber (it crashed on that recording's size, #377).

### Image URLs

A photo is addressed by an opaque `<token>` (`AP1Gc...`), and options follow
`=`. The meanings below are inferred from when each URL was fetched:

| Suffix | Meaning |
|---|---|
| `=w<W>-h<H>-s-no-gm` | Grid thumbnails (probably at most W x H) |
| `=s0-d-I` | Fetched for Download; probably the original file |
| `...=0` | The form the Download button finally fetched, with `Content-Disposition: attachment` |
| `=mm,dash-rf-vf,dr.sdr,sdrCodec.vp9.h264` | Probably a video stream manifest (videos, motion photos) |

The download returned the original bytes: an original-quality upload came back
byte-identical (see [metadata-roundtrip.md](metadata-roundtrip.md)).

## Gaps

- **Shapes.** The scrubbed browse recording fails the reference gate on 14
  entries: their request bodies have no recognisable structure (the gate's
  "placeholder instead of a body" check). It reports no secret. Until a
  recording passes, the RPC arguments and responses stay undocumented here.
- **The catalogue** for the browse run is still all "Observed"; no row is
  confirmed yet.
- **`/_/PhotosUi/idv/`** is unexplained.
- **Upload, album and editor traffic** waits for the second recording's scrub.
