#Requires -Version 7.0
<#
.SYNOPSIS
    Compare a photo's metadata with its original, and put the original's
    metadata back onto a downloaded or edited copy (#377).

.DESCRIPTION
    Both commands shell out to ExifTool (https://exiftool.org). They find it on
    PATH or at "C:\Program Files\ExifTool\exiftool.exe"; set $env:EXIFTOOL_PATH
    to use another copy.

    "Pixel tags" describe the pixels of the file they are in -- size,
    orientation, colour space, the embedded thumbnail. A crop changes them on
    purpose, so Restore-PhotoMetadata keeps the edited file's values and
    Compare-PhotoMetadata leaves them out unless -IncludePixelTags is given.
#>

Set-StrictMode -Version Latest

# Tags that describe the pixels of the file they are in. Group-qualified names
# ("IFD1:*") match a whole group.
$script:PixelTags = @(
    'ImageWidth', 'ImageHeight', 'ExifImageWidth', 'ExifImageHeight',
    'Orientation', 'ColorSpace', 'YCbCrSubSampling', 'YCbCrPositioning',
    'ThumbnailImage', 'ThumbnailOffset', 'ThumbnailLength', 'PreviewImage',
    'IFD1:*', 'ICC_Profile:*', 'ICC-*:*', 'JFIF:*',
    'XMP-tiff:ImageWidth', 'XMP-tiff:ImageHeight', 'XMP-tiff:ImageLength', 'XMP-tiff:Orientation',
    'XMP-exif:PixelXDimension', 'XMP-exif:PixelYDimension', 'XMP-mwg-rs:*',
    # An embedded second image (MPF), such as an Ultra HDR gain map, and the
    # XMP that locates and describes it belong to the copy's pixels.
    'MPF0:*', 'MPImage*:*', 'Google:GainMapImage', 'XMP-GContainer:*', 'XMP-hdrgm:*', 'APP2:UniformResourceName'
)

# Bookkeeping that every writer rewrites and nobody reads as photo metadata.
$script:NoiseTags = @(
    'SourceFile', 'ExifTool:*', 'System:*', 'File:*', 'Composite:*',
    'XMP-x:XMPToolkit', 'XMP-xmpNote:HasExtendedXMP', 'Photoshop:IPTCDigest', 'IPTC:CodedCharacterSet',
    'IPTC:EnvelopeRecordVersion', 'IPTC:ApplicationRecordVersion',
    'InteropIFD:*'
)

function Get-ExifToolPath {
    if ($env:EXIFTOOL_PATH) { return $env:EXIFTOOL_PATH }
    $onPath = Get-Command exiftool -CommandType Application -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($onPath) { return $onPath.Source }
    $default = 'C:\Program Files\ExifTool\exiftool.exe'
    if (Test-Path -LiteralPath $default) { return $default }
    throw 'ExifTool was not found. Install it from https://exiftool.org or set $env:EXIFTOOL_PATH.'
}

function Invoke-ExifTool {
    # Arguments go through a UTF-8 argument file: on Windows ExifTool cannot
    # read non-ASCII file names from its command line. Standard error is kept
    # apart from the output, so a warning never corrupts the JSON it returns.
    param([Parameter(Mandatory)][string[]]$Arguments)
    $exe = Get-ExifToolPath
    $argFile = [IO.Path]::GetTempFileName()
    try {
        [IO.File]::WriteAllLines($argFile, [string[]](@('-charset', 'filename=utf8') + $Arguments),
            [Text.UTF8Encoding]::new($false))
        $errors = [System.Collections.Generic.List[string]]::new()
        $output = & $exe -@ $argFile 2>&1 | ForEach-Object {
            if ($_ -is [System.Management.Automation.ErrorRecord]) { $errors.Add("$_") } else { "$_" }
        }
        if ($LASTEXITCODE -ne 0) {
            throw "ExifTool failed (exit $LASTEXITCODE): $((@($errors) + @($output)) -join [Environment]::NewLine)"
        }
        return $output
    } finally {
        Remove-Item -LiteralPath $argFile -ErrorAction SilentlyContinue -WhatIf:$false -Confirm:$false
    }
}

function Test-TagMatch {
    param([string]$Key, [string[]]$Patterns)
    # A key without a group ("SourceFile") is matched by its whole name.
    $group, $name = if ($Key -like '*:*') { $Key -split ':', 2 } else { '', $Key }
    foreach ($p in $Patterns) {
        if ($p -notlike '*:*') { if ($name -eq $p) { return $true }; continue }
        $pg, $pn = $p -split ':', 2
        if ($group -like $pg -and ($pn -eq '*' -or $pn -eq $name)) { return $true }
    }
    return $false
}

function Test-SameValue {
    # Text and whole numbers must match exactly. Two decimal numbers count as
    # the same within ten parts per billion: ExifTool stores numbers as
    # fractions of its own choosing, so an exact copy of 1731/1000000 reads
    # back as 0.001731000009. A GPS shift of a metre is still a change.
    param([string]$A, [string]$B)
    if ($A -ceq $B) { return $true }
    if ($A -notmatch '^-?\d+\.\d+$' -or $B -notmatch '^-?\d+\.\d+$') { return $false }
    $style = [Globalization.NumberStyles]::Float
    $inv = [Globalization.CultureInfo]::InvariantCulture
    [double]$x = 0; [double]$y = 0
    if ([double]::TryParse($A, $style, $inv, [ref]$x) -and [double]::TryParse($B, $style, $inv, [ref]$y)) {
        $scale = [Math]::Max([Math]::Abs($x), [Math]::Abs($y))
        return [Math]::Abs($x - $y) -le 1e-8 * $scale
    }
    return $false
}

function Get-PhotoMetadata {
    <#
    .SYNOPSIS
        Read every metadata tag of a photo as an ordered "Group:Tag" -> value
        dictionary (numeric values, lists joined with ", ").
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Path)
    $resolved = (Resolve-Path -LiteralPath $Path).ProviderPath
    $json = Invoke-ExifTool -Arguments @('-json', '-G1', '-a', '-n', $resolved)
    $record = @($json -join "`n" | ConvertFrom-Json -AsHashtable -NoEnumerate)[0]
    if ($record -is [System.Collections.IList]) { $record = $record[0] }
    $tags = [ordered]@{}
    foreach ($key in $record.Keys) {
        $value = $record[$key]
        if ($value -is [System.Collections.IList]) { $value = ($value | ForEach-Object { "$_" }) -join ', ' }
        $tags[$key] = "$value"
    }
    return $tags
}

function Compare-PhotoMetadata {
    <#
    .SYNOPSIS
        Compare a copy's metadata with the original's, tag by tag.
    .OUTPUTS
        One object per tag: Tag ("Group:Name"), Status (Kept, Changed,
        Dropped, Added), Original, Copy. Pixel tags and writer bookkeeping are
        left out unless -IncludePixelTags / -IncludeNoise is given.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$OriginalPath,
        [Parameter(Mandatory)][string]$CopyPath,
        [switch]$IncludePixelTags,
        [switch]$IncludeNoise
    )
    $original = Get-PhotoMetadata -Path $OriginalPath
    $copy = Get-PhotoMetadata -Path $CopyPath
    $skip = @()
    if (-not $IncludePixelTags) { $skip += $script:PixelTags }
    if (-not $IncludeNoise) { $skip += $script:NoiseTags }

    $keys = [System.Collections.Generic.List[string]]::new()
    foreach ($k in @($original.Keys) + @($copy.Keys)) { if (-not $keys.Contains($k)) { $keys.Add($k) } }

    foreach ($key in $keys) {
        if (Test-TagMatch -Key $key -Patterns $skip) { continue }
        $inOriginal = $original.Contains($key)
        $inCopy = $copy.Contains($key)
        $status = if ($inOriginal -and $inCopy) {
            if (Test-SameValue $original[$key] $copy[$key]) { 'Kept' } else { 'Changed' }
        } elseif ($inOriginal) { 'Dropped' } else { 'Added' }
        [pscustomobject]@{
            Tag      = $key
            Status   = $status
            Original = if ($inOriginal) { $original[$key] } else { $null }
            Copy     = if ($inCopy) { $copy[$key] } else { $null }
        }
    }
}

$script:CredentialNote = 'Content Credential removed when the original metadata was restored, because the restore broke its signature'

function Get-ContentCredentialArgument {
    # A C2PA Content Credential (a signed JUMBF store, as Google's Magic Eraser
    # writes) signs the file's bytes, so any metadata write breaks it. Returns
    # the ExifTool arguments that remove it and keep what it said in XMP: the
    # IPTC digital source type (an AI edit, say) and an xmpMM:History entry
    # naming the editor. Returns nothing when the photo has no credential.
    #
    # -KeepNote: the caller clears all XMP. When the photo has no credential
    # but carries the note an earlier restore wrote, write that note again so
    # a second restore does not erase the record of the AI edit.
    param([string]$Path, $Tags, [switch]$KeepNote)
    # Text from the file must not break out of its argument-file line.
    $clean = { param($Text) ($Text -replace '[\x00-\x1F\x7F]', ' ').Trim() }
    $escape = { param($Text) $Text -replace '([|,{}\[\]=])', '|$1' }
    $note = { param($Editor, $Source)
        $out = @()
        if ($Source) { $out += "-XMP-iptcExt:DigitalSourceType=$(& $clean $Source)" }
        $out += "-XMP-xmpMM:History+={action=edited,softwareAgent=$(& $escape (& $clean $Editor)),parameters=$(& $escape $script:CredentialNote)}"
        $out
    }

    if ("$($Tags['JUMBF:JUMDLabel'])" -match '(^|, )c2pa(,|$)') {
        # Read every value in file order: a store can hold several manifests
        # (the last is the active one) and a manifest several actions.
        $lines = @(Invoke-ExifTool -Arguments @('-args', '-a', '-G1', '-CBOR:Claim_Generator_InfoName', '-CBOR:Claim_generator',
            '-CBOR:ActionsDigitalSourceType', $Path))
        $values = { param($Name) $lines | Where-Object { $_ -like "-CBOR:$Name=*" } | ForEach-Object { $_.Substring($_.IndexOf('=') + 1) } }
        $editor = @(& $values 'Claim_Generator_InfoName') + @(& $values 'Claim_generator') | Where-Object { "$_".Trim() } | Select-Object -Last 1
        if (-not $editor) { $editor = 'unknown editor' }
        $sources = @(& $values 'ActionsDigitalSourceType' | ForEach-Object { $_ -split ',\s*' } | Where-Object { $_ })
        # Prefer an AI source type: the reason the owner keeps the note.
        $source = @($sources | Where-Object { $_ -match 'algorithmicMedia|compositeSynthetic' }) | Select-Object -Last 1
        if (-not $source) { $source = $sources | Select-Object -Last 1 }
        return @('-JUMBF:all=') + (& $note $editor $source)
    }

    if ($KeepNote -and @($Tags.Keys) -like 'XMP-xmpMM:History*') {
        $record = @((Invoke-ExifTool -Arguments @('-json', '-struct', '-XMP-xmpMM:History', '-XMP-iptcExt:DigitalSourceType', $Path)) -join "`n" |
            ConvertFrom-Json)[0]
        $mine = @($record.History | Where-Object { $_.PSObject.Properties['Parameters'] -and $_.Parameters -eq $script:CredentialNote }) |
            Select-Object -Last 1
        if ($mine) {
            $editor = if ($mine.PSObject.Properties['SoftwareAgent']) { "$($mine.SoftwareAgent)" } else { 'unknown editor' }
            $source = if ($record.PSObject.Properties['DigitalSourceType']) { "$($record.DigitalSourceType)" }
            return & $note $editor $source
        }
    }
    return @()
}

function Restore-PhotoMetadata {
    <#
    .SYNOPSIS
        Put the original photo's metadata back onto a downloaded or edited copy.
    .DESCRIPTION
        Clears the copy's metadata blocks (EXIF, XMP, IPTC, Photoshop, Ducky
        and the JPEG comment), keeps the copy's own pixel tags (size,
        orientation, colour space, ICC profile) and any embedded second image
        (an Ultra HDR gain map) with the XMP that describes it, then copies every
        other tag from the original -- EXIF, GPS, IPTC and XMP, including the
        date taken with its time zone and the location. The embedded
        thumbnail is dropped, because the original's would show the uncropped
        picture, and so are XMP image sizes and face regions. The pixels are
        not touched. Values are copied exactly (ExifTool -n), not as printed.
        Other blocks, such as PNG text chunks, are not cleared. Motion photo
        tags (XMP-GCamera) still come from the original.

        A C2PA Content Credential in the copy (Google's Magic Eraser adds one)
        signs the file's bytes, so the restore would break it. It is removed,
        and what it said is kept in XMP: the IPTC digital source type (for
        example compositeWithTrainedAlgorithmicMedia, an AI edit) and an
        xmpMM:History entry naming the editor.

        The copy is trusted on how its pixels look: when it has no Orientation
        or ICC profile, the result has none either, even if the original had
        one. That is right when an editor baked a rotation into the pixels,
        and wrong when a tool stripped the tags without rotating.

        Throws, and changes nothing, when the copy has a date taken or a
        location that the original lacks: that usually means the wrong
        original. Throws when -Destination is the original.

        Writes to -Destination when given (the copy is left alone); otherwise
        rewrites -Path in place.
    .OUTPUTS
        The path of the restored file.
    #>
    [CmdletBinding(SupportsShouldProcess)]
    param(
        [Parameter(Mandatory)][string]$OriginalPath,
        [Parameter(Mandatory)][string]$Path,
        [string]$Destination
    )
    $original = (Resolve-Path -LiteralPath $OriginalPath).ProviderPath
    $source = (Resolve-Path -LiteralPath $Path).ProviderPath

    # Refuse a restore that would remove the date taken or the location: an
    # original without them (a stripped download, the wrong file) would
    # otherwise wipe them from the copy without a word.
    $originalTags = Get-PhotoMetadata -Path $original
    $copyTags = Get-PhotoMetadata -Path $source
    foreach ($need in @{ Name = 'DateTimeOriginal'; Label = 'date taken' }, @{ Name = 'GPSLatitude'; Label = 'location' }) {
        $inCopy = @($copyTags.Keys) -like "*:$($need.Name)"
        $inOriginal = @($originalTags.Keys) -like "*:$($need.Name)"
        if ($inCopy -and -not $inOriginal) {
            throw "The original '$original' has no $($need.Label) but the copy has one; restoring would remove it. Check that -OriginalPath is the right file."
        }
    }

    $target = $source
    $wroteDestination = $false
    if ($Destination) {
        $Destination = $PSCmdlet.GetUnresolvedProviderPathFromPSPath($Destination)
        if ([string]::Equals($Destination, $original, [StringComparison]::OrdinalIgnoreCase)) {
            throw "-Destination is the original '$original'; writing there would replace it."
        }
        if (-not [string]::Equals($Destination, $source, [StringComparison]::OrdinalIgnoreCase)) {
            if (-not $PSCmdlet.ShouldProcess($Destination, "Write $source with the metadata of $original")) { return }
            Copy-Item -LiteralPath $source -Destination $Destination -Force -ErrorAction Stop
            $target = $Destination
            $wroteDestination = $true
        }
    }
    if (-not $wroteDestination -and -not $PSCmdlet.ShouldProcess($target, "Replace the metadata with that of $original")) {
        return
    }

    # Pixel tags stay the copy's; everything else comes from the original.
    $keepFromCopy = 'Orientation', 'ColorSpace', 'ICC_Profile', 'ExifImageWidth', 'ExifImageHeight', 'YCbCrSubSampling'
    $neverFromOriginal = $keepFromCopy + 'ThumbnailImage', 'PreviewImage', 'IFD1:all',
        'XMP-tiff:ImageWidth', 'XMP-tiff:ImageHeight', 'XMP-tiff:ImageLength', 'XMP-tiff:Orientation',
        'XMP-exif:PixelXDimension', 'XMP-exif:PixelYDimension', 'XMP-mwg-rs:all'
    # The copy keeps what describes its own pixels and is not a metadata
    # block: the ICC profile, the JFIF header, and any embedded second image
    # (MPF: an Ultra HDR gain map) with the XMP that describes it. Only the
    # metadata blocks are cleared. -n copies values exactly, not as printed
    # (a printed "1/120 s" would round the stored exposure time).
    $copyDescribesItself = 'XMP-hdrgm:all', 'XMP-GContainer:all'
    $exifArgs = @('-overwrite_original', '-n', '-EXIF:all=', '-XMP:all=', '-IPTC:all=', '-Photoshop:all=', '-Ducky:all=', '-Comment=',
        '-tagsFromFile', '@')
    $exifArgs += ($keepFromCopy + $copyDescribesItself) | ForEach-Object { "-$_" }
    $exifArgs += '-tagsFromFile', $original, '-all:all'
    $exifArgs += ($copyDescribesItself + 'MPF:all') | ForEach-Object { "--$_" }
    $exifArgs += $neverFromOriginal | ForEach-Object { "--$_" }
    $exifArgs += Get-ContentCredentialArgument -Path $source -Tags $copyTags -KeepNote
    $exifArgs += $target
    try {
        Invoke-ExifTool -Arguments $exifArgs | Out-Null
    } catch {
        if ($wroteDestination) { Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue }
        throw
    }
    return $target
}

function Get-FirstTag {
    param($Tags, [string[]]$Names)
    foreach ($n in $Names) { foreach ($k in $Tags.Keys) { if ($k -like "*:$n" -and "$($Tags[$k])" -ne '') { return "$($Tags[$k])" } } }
    return $null
}

function Get-SidecarPoint {
    # A location block counts only when it is there and not 0,0 (Takeout's "none").
    param($Block)
    if (-not $Block) { return $null }
    $props = $Block.PSObject.Properties
    if (-not $props['latitude'] -or -not $props['longitude']) { return $null }
    $lat = [double]$Block.latitude; $lon = [double]$Block.longitude
    if ($lat -eq 0 -and $lon -eq 0) { return $null }
    $alt = if ($props['altitude']) { [double]$Block.altitude } else { 0.0 }
    [pscustomobject]@{ Latitude = $lat; Longitude = $lon; Altitude = $alt }
}

function Get-DistanceMeters([double]$Lat1, [double]$Lon1, [double]$Lat2, [double]$Lon2) {
    $d = [Math]::PI / 180
    $a = [Math]::Pow([Math]::Sin(($Lat2 - $Lat1) * $d / 2), 2) +
        [Math]::Cos($Lat1 * $d) * [Math]::Cos($Lat2 * $d) * [Math]::Pow([Math]::Sin(($Lon2 - $Lon1) * $d / 2), 2)
    2 * 6371000 * [Math]::Asin([Math]::Sqrt($a))
}

function ConvertTo-Offset([string]$Text, [switch]$OrNull) {
    # "+11:00" -> 11:00. A value that is not an offset between -14:00 and
    # +14:00 throws, or gives $null with -OrNull (for tags read from a file).
    $span = $null
    if ($Text -match '^\s*([+-])(\d{2}):(\d{2})\s*$' -and [int]$Matches[3] -lt 60) {
        $span = [TimeSpan]::new([int]$Matches[2], [int]$Matches[3], 0)
        if ($Matches[1] -eq '-') { $span = $span.Negate() }
        if ($span.Duration() -gt [TimeSpan]::FromHours(14)) { $span = $null }
    }
    if ($null -eq $span) {
        if ($OrNull) { return $null }
        throw "'$Text' is not a UTC offset between -14:00 and +14:00, like +11:00 or -03:30."
    }
    $span
}

function ConvertFrom-ExifDate([string]$Text) {
    # An EXIF date ("2026:11:20 14:30:15", maybe with sub-seconds), or $null
    # for anything else; the caller tells a placeholder from another format.
    $parsed = [datetime]::MinValue
    if ($Text.Length -ge 19 -and [datetime]::TryParseExact($Text.Substring(0, 19), 'yyyy:MM:dd HH:mm:ss',
            [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$parsed)) {
        return $parsed
    }
    return $null
}

function Format-Offset([TimeSpan]$Offset) {
    $sign = if ($Offset -lt [TimeSpan]::Zero) { '-' } else { '+' }
    '{0}{1:hh\:mm}' -f $sign, $Offset.Duration()
}

function Restore-PhotoMetadataFromSidecar {
    <#
    .SYNOPSIS
        Write the date taken and the location from a Google Takeout sidecar
        (the .json file beside each photo) into the photo, where it lacks them.
    .DESCRIPTION
        The sidecar's photoTakenTime is a UTC moment. It is written as
        DateTimeOriginal in local time with OffsetTimeOriginal, using
        -UtcOffset, else the offset the photo already records, else +00:00.
        When it writes, a C2PA Content Credential in the photo is removed and
        recorded in XMP, as Restore-PhotoMetadata does; when nothing needs
        writing the file, and its credential, are left alone.
        The location comes from geoData, else from geoDataExif (the location
        in the file as uploaded); 0,0 means none.

        A value the photo already has is never overwritten unless -Force is
        given: it throws, changing nothing, when the photo's date taken is
        more than 3 seconds from the sidecar's moment (Takeout's own time can
        be a second off), or its location is more than 10 m away. A date
        taken without an offset matches when it is within 3 seconds of a
        whole number of hours (up to 14) from the sidecar's UTC: that is the
        time zone.
    .OUTPUTS
        Path, DateTaken and Location, each Written, Matches, Overwritten or
        NotInSidecar.
    #>
    [CmdletBinding(SupportsShouldProcess)]
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$SidecarPath,
        [string]$UtcOffset,
        [string]$Destination,
        [switch]$Force
    )
    $source = (Resolve-Path -LiteralPath $Path).ProviderPath
    $sidecarFile = (Resolve-Path -LiteralPath $SidecarPath).ProviderPath
    if ($Destination) {
        $Destination = $PSCmdlet.GetUnresolvedProviderPathFromPSPath($Destination)
        if ([string]::Equals($Destination, $sidecarFile, [StringComparison]::OrdinalIgnoreCase)) {
            throw "-Destination is the sidecar '$sidecarFile'; writing there would replace it."
        }
    }
    $sidecar = Get-Content -LiteralPath $sidecarFile -Raw -Encoding utf8 | ConvertFrom-Json
    $tags = Get-PhotoMetadata -Path $source
    $writes = [System.Collections.Generic.List[string]]::new()

    # Date taken.
    $dateStatus = 'NotInSidecar'
    $stamp = $null
    if ($sidecar.PSObject.Properties['photoTakenTime'] -and $sidecar.photoTakenTime -and
        $sidecar.photoTakenTime.PSObject.Properties['timestamp']) { $stamp = "$($sidecar.photoTakenTime.timestamp)" }
    if ($stamp) {
        $utc = [DateTimeOffset]::FromUnixTimeSeconds([long]$stamp)
        $givenOffset = if ($UtcOffset) { ConvertTo-Offset $UtcOffset }
        $fileDateText = Get-FirstTag $tags 'DateTimeOriginal'
        $fileDate = if ($fileDateText) { ConvertFrom-ExifDate $fileDateText }
        # A placeholder (no digit but 0: "0000:00:00 00:00:00", blanks) is no
        # date. Any other text that is not an EXIF date is a date in another
        # format, and is never replaced without -Force.
        $odd = $fileDateText -and -not $fileDate -and $fileDateText -match '[1-9]'
        $fileOffset = $null
        foreach ($name in 'OffsetTimeOriginal', 'OffsetTime', 'OffsetTimeDigitized') {
            if ($null -eq $fileOffset) { $text = Get-FirstTag $tags $name; if ($text) { $fileOffset = ConvertTo-Offset $text -OrNull } }
        }
        $offset = if ($null -ne $givenOffset) { $givenOffset } elseif ($null -ne $fileOffset) { $fileOffset } else { [TimeSpan]::Zero }
        $dateStatus = 'Written'
        if ($odd) {
            if (-not $Force) { throw "The photo's date taken ($fileDateText) is not in the EXIF format, so it cannot be compared with the sidecar's ($($utc.UtcDateTime.ToString('u'))). Use -Force to overwrite it." }
            $dateStatus = 'Overwritten'
        } elseif ($fileDate) {
            $known = if ($null -ne $fileOffset) { $fileOffset } else { $givenOffset }
            $same = if ($null -ne $known) {
                [Math]::Abs(([DateTimeOffset]::new($fileDate, $known) - $utc).TotalSeconds) -le 3
            } else {
                # No offset anywhere: the difference is the time zone, which is
                # a whole number of quarter hours between -12:00 and +14:00.
                $minutes = ($fileDate - $utc.UtcDateTime).TotalMinutes
                [Math]::Abs($minutes - 15 * [Math]::Round($minutes / 15)) -le 3 / 60 -and $minutes -ge -12 * 60 -and $minutes -le 14 * 60
            }
            if ($same) { $dateStatus = 'Matches' }
            elseif (-not $Force) { throw "The photo's date taken ($fileDateText) is not the sidecar's ($($utc.UtcDateTime.ToString('u'))). Give -UtcOffset if the photo is in another time zone, or -Force to overwrite it." }
            else { $dateStatus = 'Overwritten' }
        }
        if ($dateStatus -ne 'Matches') {
            $writes.Add("-ExifIFD:DateTimeOriginal=$($utc.ToOffset($offset).ToString('yyyy:MM:dd HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture))")
            $writes.Add("-ExifIFD:OffsetTimeOriginal=$(Format-Offset $offset)")
        }
    }

    # Location.
    $placeStatus = 'NotInSidecar'
    $point = $null
    foreach ($block in 'geoData', 'geoDataExif') {
        if (-not $point -and $sidecar.PSObject.Properties[$block]) { $point = Get-SidecarPoint $sidecar.$block }
    }
    if ($point) {
        $placeStatus = 'Written'
        $lat = $tags['Composite:GPSLatitude']; $lon = $tags['Composite:GPSLongitude']
        $partial = -not ($lat -and $lon) -and (@($tags.Keys) -match '^(GPS|XMP-exif):GPS(Latitude|Longitude)$').Count -gt 0
        if ($partial) {
            if (-not $Force) { throw "The photo has a location that cannot be read fully (GPS without its N/S/E/W references, or only in XMP). Use -Force to overwrite it." }
            $placeStatus = 'Overwritten'
        } elseif ($lat -and $lon) {
            $metres = Get-DistanceMeters ([double]$lat) ([double]$lon) $point.Latitude $point.Longitude
            if ($metres -le 10) { $placeStatus = 'Matches' }
            elseif (-not $Force) { throw ("The photo's location is {0:N0} m from the sidecar's. Use -Force to overwrite it." -f $metres) }
            else { $placeStatus = 'Overwritten' }
        }
        if ($placeStatus -ne 'Matches') {
            $inv = [Globalization.CultureInfo]::InvariantCulture
            $writes.Add('-GPS:GPSLatitude=' + [Math]::Abs($point.Latitude).ToString('R', $inv))
            $writes.Add('-GPS:GPSLatitudeRef=' + $(if ($point.Latitude -lt 0) { 'S' } else { 'N' }))
            $writes.Add('-GPS:GPSLongitude=' + [Math]::Abs($point.Longitude).ToString('R', $inv))
            $writes.Add('-GPS:GPSLongitudeRef=' + $(if ($point.Longitude -lt 0) { 'W' } else { 'E' }))
            if ($point.Altitude -ne 0) {
                $writes.Add('-GPS:GPSAltitude=' + [Math]::Abs($point.Altitude).ToString('R', $inv))
                $writes.Add('-GPS:GPSAltitudeRef=' + $(if ($point.Altitude -lt 0) { '1' } else { '0' }))
            } else {
                # No altitude in the sidecar: do not leave an old one behind.
                $writes.Add('-GPS:GPSAltitude='); $writes.Add('-GPS:GPSAltitudeRef=')
            }
        }
    }

    $target = $source
    if ($Destination) {
        if (-not [string]::Equals($Destination, $source, [StringComparison]::OrdinalIgnoreCase)) {
            if (-not $PSCmdlet.ShouldProcess($Destination, "Write $source with the date and location of $SidecarPath")) { return }
            Copy-Item -LiteralPath $source -Destination $Destination -Force -ErrorAction Stop
            $target = $Destination
        }
    }
    if ($writes.Count -gt 0 -and ($target -ne $source -or $PSCmdlet.ShouldProcess($target, "Write the date and location of $SidecarPath"))) {
        try {
            Invoke-ExifTool -Arguments (@('-overwrite_original', '-n') + $writes + (Get-ContentCredentialArgument -Path $source -Tags $tags) + $target) | Out-Null
        } catch {
            if ($target -ne $source) { Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue -WhatIf:$false -Confirm:$false }
            throw
        }
    }
    [pscustomobject]@{ Path = $target; DateTaken = $dateStatus; Location = $placeStatus }
}

Export-ModuleMember -Function Get-PhotoMetadata, Compare-PhotoMetadata, Restore-PhotoMetadata, Restore-PhotoMetadataFromSidecar
