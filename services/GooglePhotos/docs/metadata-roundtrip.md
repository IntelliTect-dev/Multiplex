# Google Photos metadata round trip (#377)

**Question.** When a photo goes into Google Photos and comes back out --
downloaded as is, or edited first -- does it still say *when* and *where* it was
taken? And when an edit loses something, can we put the original metadata back?

**Answer, as of 2026-12-09 (web, photos.google.com, original-quality upload):**

- A plain upload and download gives back **the same bytes**. Nothing is lost.
- A crop in the web editor, saved as a copy or saved in place, **keeps the date
  taken, its time zone and the GPS location**. Google rewrites a few
  housekeeping tags and adds XMP copies of the dates; nothing the owner needs is
  dropped.
- `Restore-PhotoMetadata` puts the original's metadata back onto an edited or
  stripped copy. Afterwards every non-pixel tag matches the original; the
  edited pixels and size stay as edited.

- **Google Takeout (the owner's July 2026 export)** keeps the date taken and the
  GPS inside the photo files, and its `.json` sidecars agree with them. The
  sidecar can rebuild both on a file that lost them:
  `Restore-PhotoMetadataFromSidecar`. See [Google Takeout](#google-takeout).

- **Magic Eraser (Android app)** saves a new item that keeps the date taken but
  **drops 36 tags, including its time zone and the GPS**, and adds a signed Content
  Credential that names no original. `Restore-PhotoMetadata` puts them all
  back, removes the credential (the restore would break its signature) and
  records the AI edit in XMP instead. See [Magic Eraser](#magic-eraser).

Not yet tested: photo uploads from the phone apps. See [Still open](#still-open).

## How it was tested

1. `tests/fixtures/metadata-roundtrip-source.jpg` is a synthetic 2400x1800 JPEG
   made for this test. It carries EXIF, GPS, IPTC and XMP: taken
   2026-11-20 14:30:15.25 at +11:00, at 17.7334 S 168.3273 E (Port Vila,
   Vanuatu), 31.5 m up, with camera, lens and exposure tags.
2. It was uploaded at original quality to photos.google.com into the album
   "MediaVault metadata test", while the session was recorded.
3. Google's info panel showed the right date and time (GMT+11:00), the place
   (Port Vila) and the camera. The EXIF ImageDescription showed under "Other",
   not as the editable description.
4. The photo was downloaded ("Download", Shift+D) and compared byte for byte.
5. It was cropped in the web editor twice: once with **Save copy**
   (1799x1800) and once saved in place (1798x1011). Each result was
   downloaded. Both files are now fixtures:
   `tests/fixtures/google-crop-save-copy.jpg` and
   `tests/fixtures/google-crop-in-place.jpg`.
6. Every tag of every file was compared with ExifTool (`-G1 -a -n`), and the
   image data hashed with `-ImageDataMD5`.

## Results by case

| Case | File | Date taken + time zone | GPS | Pixels |
|---|---|---|---|---|
| Upload, then download | byte-identical to the original | kept | kept | identical |
| Crop, **Save copy** | re-encoded, 1799x1800 | kept | kept | edited |
| Crop, saved in place | re-encoded, 1798x1011 | kept | kept | edited |
| Either crop, after `Restore-PhotoMetadata` | -- | kept | kept | unchanged by the restore |
| Copy with all metadata removed, after `Restore-PhotoMetadata` | -- | restored | restored | unchanged by the restore |
| Magic Eraser on the Android phone (saved as a copy) | re-encoded, 2400x1800 | **date kept, time zone dropped** | **dropped** | edited |
| Magic Eraser copy, after `Restore-PhotoMetadata` | -- | restored | restored | unchanged by the restore |

## Results by tag

"kept" means the value is identical. Tags that only describe the pixels (size,
orientation, colour space, thumbnail, JFIF header) are marked *pixel*: a crop
changes them on purpose, and the restore keeps the edited file's values.

| Tag | Original | Download | Crop, copy | Crop, in place | Restored (both crops) |
|---|---|---|---|---|---|
| ExifIFD:DateTimeOriginal | 2026:11:20 14:30:15 | kept | kept | kept | kept |
| ExifIFD:OffsetTimeOriginal | +11:00 | kept | kept | kept | kept |
| ExifIFD:SubSecTimeOriginal | 250 | kept | 25 (same 0.25 s) | 25 (same 0.25 s) | kept |
| ExifIFD:CreateDate, OffsetTime, OffsetTimeDigitized | 14:30:15, +11:00 | kept | kept | kept | kept |
| IFD0:ModifyDate | 2026:11:20 14:30:15 | kept | kept | kept | kept |
| GPS:GPSLatitude / Ref | 17.7334 S | kept | kept | kept | kept |
| GPS:GPSLongitude / Ref | 168.3273 E | kept | kept | kept | kept |
| GPS:GPSAltitude / Ref | 31.5 m above sea level | kept | kept | kept | kept |
| GPS:GPSDateStamp, GPSTimeStamp | 2026:11:20 03:30:15 UTC | kept | kept | kept | kept |
| IFD0:Make, Model; ExifIFD:LensModel | synthetic camera and lens | kept | kept | kept | kept |
| ExifIFD:ExposureTime, FNumber, ISO, FocalLength | 1/250, f/1.8, 100, 6.9 mm | kept | kept | kept | kept |
| IFD0:Artist, Copyright | test values | kept | kept | kept | kept |
| IFD0:ImageDescription; IPTC:Caption-Abstract; XMP-dc:Description | test caption | kept | kept | kept | kept |
| XMP-dc:Title, Subject | Round-trip 377; mediavault, roundtrip | kept | kept | kept | kept |
| IPTC:Keywords | mediavault | kept | mediavault, roundtrip (copied from XMP) | same | kept |
| XMP-photoshop:DateCreated | 14:30:15+11:00 | kept | 14:30:15.25+11:00 (adds the sub-second) | same | kept |
| ExifIFD:ImageUniqueID | test value | kept | kept | **new value** | kept |
| XMP-exif:DateTimeOriginal, XMP-xmp:CreateDate/ModifyDate, XMP-dc:Creator/Rights, IPTC:ObjectName | -- | -- | added (copies of the EXIF/XMP values) | added | not present, as in the original |
| IFD0:Software | -- | -- | -- | added: Picasa | removed |
| IFD0:Orientation *(pixel)* | 1 | kept | dropped (1 is the default) | kept | as in the edited file |
| ExifIFD:ColorSpace *(pixel)* | 65535 | kept | kept | 1 (sRGB) | as in the edited file |
| ExifIFD:ExifImageWidth/Height *(pixel)* | -- | -- | -- | added: 1798x1011 | as in the edited file |
| IFD0:YCbCrSubSampling *(pixel)* | -- | -- | -- | added: 2 2 | 2 2 (ExifTool writes it with IFD0) |
| IFD1 thumbnail *(pixel)* | -- | -- | -- | added | removed (it would show the old crop) |
| JFIF:JFIFVersion *(pixel)* | 1.02 | kept | 1.01 | 1.01 | 1.02 |
| File:Comment (JPEG comment) | encoder name | kept | dropped | dropped | restored |
| InteropIFD | -- | -- | -- | added | removed |

## Putting the metadata back

`tools/PhotoMetadata.psm1` (needs ExifTool) has four commands:

- `Get-PhotoMetadata -Path <file>` -- every tag as `Group:Tag` -> value.
- `Compare-PhotoMetadata -OriginalPath <original> -CopyPath <copy>` -- one row
  per tag: Kept, Changed, Dropped or Added. Pixel tags and writer bookkeeping
  are left out unless `-IncludePixelTags` / `-IncludeNoise` is given.
- `Restore-PhotoMetadata -OriginalPath <original> -Path <copy> [-Destination <file>]`
  -- removes the copy's metadata, keeps its pixel tags, and copies every other
  tag from the original. The image data is not touched. It refuses (and
  changes nothing) when the copy has a date taken or a location that the
  original lacks, which usually means the wrong original. When the copy has
  no Orientation or ICC profile, the result has none either: right when an
  editor baked the rotation into the pixels, wrong when a tool stripped the
  tags without rotating. File names may contain any Unicode characters.
  Only the metadata blocks (EXIF, XMP, IPTC, Photoshop, the JPEG comment) are
  replaced: an embedded second image, such as a Pixel phone's Ultra HDR gain
  map, stays the copy's, and values are copied exactly, not rounded.
- `Restore-PhotoMetadataFromSidecar -Path <photo> -SidecarPath <json> [-UtcOffset +11:00] [-Destination <file>] [-Force]`
  -- writes the date taken and the GPS location from a Takeout sidecar when
  the photo lacks them. It never overwrites a different value without
  `-Force`: it throws and changes nothing instead. The sidecar's time is UTC;
  the local time uses `-UtcOffset`, else the offset the photo records, else
  +00:00. A photo's date matches the sidecar within 3 seconds. A date with no
  offset in the photo is compared with `-UtcOffset` when given; otherwise it
  matches when it is a whole number of quarter hours (a time zone, -12:00 to
  +14:00) from the sidecar's UTC. A placeholder date (`0000:00:00 00:00:00`,
  blanks) counts as missing; a date in another format (`2026-11-21 10:00:00`)
  is never replaced without `-Force`. An unreadable offset in the photo is
  ignored. A location matches within 10 m; GPS that cannot
  be read fully (no N/S/E/W reference, or only in XMP) is never overwritten
  without `-Force`. With `-WhatIf` it reports what it would do and writes
  nothing. It returns, for the date and the location: Written, Matches,
  Overwritten or NotInSidecar.

```powershell
Import-Module ./services/GooglePhotos/tools/PhotoMetadata.psm1
Restore-PhotoMetadata -OriginalPath .\IMG_1234.jpg -Path .\IMG_1234-edited.jpg -Destination .\IMG_1234-restored.jpg
Compare-PhotoMetadata -OriginalPath .\IMG_1234.jpg -CopyPath .\IMG_1234-restored.jpg | Where-Object Status -ne Kept
```

`Restore-PhotoMetadata` needs the original file. Where there is none, as in
a Takeout, `Restore-PhotoMetadataFromSidecar` uses the sidecar instead.

## Magic Eraser

The owner ran Magic Eraser in the Google Photos Android app on the uploaded
test photo (2026-12-09 US time; the copy's `ModifyDate`, in the phone's local
time, says 2026-12-10). The app saved the result as a **new item**, beside
the original, with the same date. Both were downloaded at original quality;
the original was still byte-identical to the fixture.

**What the copy keeps.** Only the date taken (`DateTimeOriginal`), without its
time zone offset, and the picture size. It adds `Software` = `Google` and an
sRGB ICC profile, and sets `ModifyDate` to the time of the edit.

**What the copy drops.** 36 tags, including the time zone offsets, the
sub-second time, all GPS, camera make and model, lens, exposure settings,
unique id, artist, copyright, description, `CreateDate`, and all XMP and IPTC. Google's own web page shows no location for the copy either: Google does
not carry the place over from the original.

**What the copy adds: a Content Credential (C2PA).** A signed manifest in a
JPEG APP11 segment, made by "Google C2PA SDK for Android". It records:

- the actions `c2pa.opened` and `c2pa.deleted`;
- the source type `compositeWithTrainedAlgorithmicMedia` (an AI edit);
- one ingredient with the relationship `parentOf`, but no title, id or hash
  of the original.

So **nothing in the copy points back to the original.** Pairing an edited copy
with its original must use the date taken (equal to the second) and the image
itself, not an id. The size helps for Magic Eraser, which keeps it; a crop
changes it.

**Restore.** `Restore-PhotoMetadata -OriginalPath <original> -Path <copy>`
brought back every tag the copy had dropped. After it, `Compare-PhotoMetadata`
shows no dropped or changed tag; the pixels hash the same as the copy's.

**The Content Credential after a restore.** The restore keeps the copy's
manifest. The manifest hashes the whole file except its own segment, which it
locates by byte offset (here bytes 169 to 5,356). The restore rewrites the
metadata in front of it, so the hashed bytes change and the offset no longer
points at the manifest: the credential would no longer validate.

So, as the owner chose (2026-12-10 UTC), both restores **remove the credential
and record what it said in XMP**:

- `Iptc4xmpExt:DigitalSourceType` gets the credential's source type
  (`compositeWithTrainedAlgorithmicMedia` here), so the photo still says it
  was edited with AI;
- `xmpMM:History` gets an `edited` entry naming the editor from the claim
  (`Google C2PA SDK for Android` here) and noting that the credential was
  removed.

When a credential holds several manifests or actions, the note takes the
editor from the last (active) manifest and prefers an AI source type over a
plain capture. Running the restore again on a restored copy keeps the note.

On the real copy, `Compare-PhotoMetadata` against the original then shows
those 4 XMP tags as added and nothing else changed. The sidecar restore does
the same when it writes; when the photo already agrees with the sidecar it
writes nothing, and the still-valid credential stays. The tests use a
synthetic, unsigned credential built the same way. The copy is not
committed as a fixture: its credential carries Google's signing certificates
for the phone app, so it is not purely synthetic.

## Google Takeout

The owner's Takeout from July 2026 is on DAKAR (`E:\GooglePhotos`, 17 zip parts).
I read one complete part (34,692 entries), read only. No file name,
coordinate or photo from it is in this repository.

**Every sidecar, part 1 (26,812 sidecars):**

| What the sidecar says | Sidecars |
|---|---|
| Has a date taken (`photoTakenTime`) | 26,812 (all) |
| Has a location (`geoData`) | 16,203 |
| ... and the location in the file as uploaded (`geoDataExif`) | 16,200 |
| ... the two more than ~100 m apart (location edited in Google Photos) | 1 |
| Location only from Google, none in the file as uploaded | 3 |
| No location at all | 10,609 |

**A sample of 19 photos from 2015 on** (8 JPEGs, 3 `.heic`, and 4 edited
photos with their originals; phone photos from Pixel, Samsung and iPhone, and one
Canon camera photo):

| Check | Result |
|---|---|
| Date taken in the file | 19 of 19 |
| ... with a time zone offset | 14 of 19 |
| ... same moment as the sidecar | 14 of 14 with an offset (equal to the second) |
| ... without an offset | 5; 4 are a whole number of hours from the sidecar's UTC (the time zone), 1 has no sidecar |
| GPS in the file | 16 of 19; the 15 with a sidecar are all 0 m from its location |
| No GPS in the file | 3; their sidecars have no location either |
| Sidecar found | 18 of 19 |
| `Restore-PhotoMetadataFromSidecar` on the files as exported | 15 date and location Matches, 3 date Matches and NotInSidecar; nothing written |
| ... on copies with all metadata removed (16; the 2 JPEG-in-`.heic` files could not be stripped) | date rebuilt on all 16, location on the 15 whose sidecar has one, equal to the file's own GPS; this includes the real HEIC |

So in this Takeout, **the photo files still carry the date taken and the
location**. The sidecar is a second, matching copy. For the 2 photos of one
edited pair, which have no offset in the file, the sidecar's time was 1 hour
less 1 second away; so a match allows 3 seconds.

**Edited photos.** Takeout exports an edit as `<name>-edited.jpg` beside the
original, and both share one sidecar. In all 4 pairs the edit kept the date
taken, the offset and the GPS. `Restore-PhotoMetadata` from the original then
made every tag match, except:

- the edit's own Ultra HDR gain map and the tags that locate it (kept on
  purpose: they describe the edited pixels);
- one Google camera blob in extended XMP that ExifTool does not copy
  (`XMP-GCamera:AuxiliaryCamerasHdrPlusMakernote`);
- 4 standard tags ExifTool adds to a new EXIF block (resolution and
  `ComponentsConfiguration`) when the original had none.

Two bugs that the synthetic photo could not show were found and fixed here:
the restore deleted the Ultra HDR gain map, and it rounded exposure time and
focal length. Both now have tests.

**`.heic` files that are JPEGs.** 53 of the 67 `.heic` files in part 1 hold
JPEG data. ExifTool refuses to write to them under that name ("Not a valid
HEIC"), so rename such a file to `.jpg` before restoring it. Reading works.

## Repeatable test

```powershell
Invoke-Pester -Path services/GooglePhotos/tests/PhotoMetadata.Tests.ps1 -Output Detailed
```

72 tests, all offline, using only the synthetic fixtures (and a synthetic
sidecar). They check that
Google's crops kept the date, time zone and GPS; that a copy with every tag
removed is reported as missing them; and that after `Restore-PhotoMetadata`
both crops and the stripped copy match the original tag for tag, with the
edited pixels unchanged; that the crop keeps its own orientation, colour
space and size, and gets no stale thumbnail; that a wrong original is
refused; that non-ASCII file names work; that an embedded HDR image and exact
camera values survive; and that the sidecar restore writes, matches or
refuses as described, in all four hemispheres, below sea level, with negative
and quarter-hour offsets, placeholder dates and incomplete sidecars; and that
both restores remove a Content Credential and record the AI edit in XMP. They
are skipped when ExifTool
is not installed, and CI does not run them yet (its runners have no
ExifTool).

**Live test (manual, opt-in).** It needs a signed-in browser, so it is not
automated yet. To repeat it: upload `metadata-roundtrip-source.jpg` at original
quality to a test album, download it, crop it (save copy and save in place),
download both, and run `Compare-PhotoMetadata` and `Restore-PhotoMetadata`
against the source as above.

## Still open

- **Videos and motion photos.** The Takeout sample covered real phone JPEGs
  (Pixel, Samsung, iPhone) and one real HEIC. Videos and motion photos were
  not tested.
- **Edits as versions.** The owner wants an edited photo to replace the
  original as a new version of the same file (relying on Dropbox file
  versions), not to sit beside it as a copy. Magic Eraser and phone edits
  create a separate item, so MediaVault has to pair them and replace the
  local file itself.
- **The rest of the Takeout.** Only part 1 of 17 was read. Parts 5-17 look
  like unfinished downloads (each has an `.aria2` control file).
- **Phone uploads.** This run uploaded through the web page. The Android and
  iOS apps upload differently and may strip or rewrite tags (for example
  location, when the app's "remove geo location" setting is on).
