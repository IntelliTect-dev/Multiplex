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

Not yet tested: a real camera photo, Magic Eraser (the web editor does not
offer it), and Google Takeout. See [Still open](#still-open).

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

`tools/PhotoMetadata.psm1` (needs ExifTool) has three commands:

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

```powershell
Import-Module ./services/GooglePhotos/tools/PhotoMetadata.psm1
Restore-PhotoMetadata -OriginalPath .\IMG_1234.jpg -Path .\IMG_1234-edited.jpg -Destination .\IMG_1234-restored.jpg
Compare-PhotoMetadata -OriginalPath .\IMG_1234.jpg -CopyPath .\IMG_1234-restored.jpg | Where-Object Status -ne Kept
```

The restore needs the original file (or its metadata). That is the open
question for Takeout and for photos that exist only in Google Photos: see
below.

## Repeatable test

```powershell
Invoke-Pester -Path services/GooglePhotos/tests/PhotoMetadata.Tests.ps1 -Output Detailed
```

22 tests, all offline, using only the synthetic fixtures. They check that
Google's crops kept the date, time zone and GPS; that a copy with every tag
removed is reported as missing them; and that after `Restore-PhotoMetadata`
both crops and the stripped copy match the original tag for tag, with the
edited pixels unchanged; that the crop keeps its own orientation, colour
space and size, and gets no stale thumbnail; that a wrong original is
refused; and that non-ASCII file names work. They are skipped when ExifTool
is not installed, and CI does not run them yet (its runners have no
ExifTool).

**Live test (manual, opt-in).** It needs a signed-in browser, so it is not
automated yet. To repeat it: upload `metadata-roundtrip-source.jpg` at original
quality to a test album, download it, crop it (save copy and save in place),
download both, and run `Compare-PhotoMetadata` and `Restore-PhotoMetadata`
against the source as above.

## Still open

- **A real camera or phone photo.** The synthetic photo has a clean, small
  tag set. A phone photo also has maker notes, HEIC containers and motion
  photo data, which Google may treat differently.
- **Magic Eraser and other AI edits.** The web editor has no Magic Eraser
  (its Tools tab is empty), so this needs a phone.
- **Google Takeout.** Takeout is known to write some metadata (the date taken
  and the location) to `.json` sidecar files beside each photo. Whether its
  photo files keep EXIF, and how well the sidecar maps back, is untested.
- **Phone uploads.** This run uploaded through the web page. The Android and
  iOS apps upload differently and may strip or rewrite tags (for example
  location, when the app's "remove geo location" setting is on).
