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
    # Text must match exactly. A single number counts as the same within one
    # part per million: ExifTool stores numbers as fractions of its own
    # choosing, so an exact copy of 1731/1000000 reads back as 0.001731000009.
    param([string]$A, [string]$B)
    if ($A -ceq $B) { return $true }
    $style = [Globalization.NumberStyles]::Float
    $inv = [Globalization.CultureInfo]::InvariantCulture
    [double]$x = 0; [double]$y = 0
    if ([double]::TryParse($A, $style, $inv, [ref]$x) -and [double]::TryParse($B, $style, $inv, [ref]$y)) {
        $scale = [Math]::Max([Math]::Abs($x), [Math]::Abs($y))
        return [Math]::Abs($x - $y) -le 1e-6 * $scale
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

function Restore-PhotoMetadata {
    <#
    .SYNOPSIS
        Put the original photo's metadata back onto a downloaded or edited copy.
    .DESCRIPTION
        Removes every metadata tag from the copy, keeps the copy's own pixel
        tags (size, orientation, colour space, ICC profile), then copies every
        other tag from the original -- EXIF, GPS, IPTC and XMP, including the
        date taken with its time zone and the location. The embedded
        thumbnail is dropped, because the original's would show the uncropped
        picture, and so are XMP image sizes and face regions. The pixels are
        not touched.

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
    $exifArgs = @('-overwrite_original', '-n', '-EXIF:all=', '-XMP:all=', '-IPTC:all=', '-Photoshop:all=', '-Comment=',
        '-tagsFromFile', '@')
    $exifArgs += ($keepFromCopy + $copyDescribesItself) | ForEach-Object { "-$_" }
    $exifArgs += '-tagsFromFile', $original, '-all:all'
    $exifArgs += ($copyDescribesItself + 'MPF:all') | ForEach-Object { "--$_" }
    $exifArgs += $neverFromOriginal | ForEach-Object { "--$_" }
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
    $lat = [double]$Block.latitude; $lon = [double]$Block.longitude
    if ($lat -eq 0 -and $lon -eq 0) { return $null }
    [pscustomobject]@{ Latitude = $lat; Longitude = $lon; Altitude = [double]$Block.altitude }
}

function Get-DistanceMeters([double]$Lat1, [double]$Lon1, [double]$Lat2, [double]$Lon2) {
    $d = [Math]::PI / 180
    $a = [Math]::Pow([Math]::Sin(($Lat2 - $Lat1) * $d / 2), 2) +
        [Math]::Cos($Lat1 * $d) * [Math]::Cos($Lat2 * $d) * [Math]::Pow([Math]::Sin(($Lon2 - $Lon1) * $d / 2), 2)
    2 * 6371000 * [Math]::Asin([Math]::Sqrt($a))
}

function ConvertTo-Offset([string]$Text) {
    if ($Text -notmatch '^([+-])(\d{2}):(\d{2})$') { throw "'$Text' is not a UTC offset like +11:00." }
    $span = [TimeSpan]::new([int]$Matches[2], [int]$Matches[3], 0)
    if ($Matches[1] -eq '-') { $span = $span.Negate() }
    $span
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
    $sidecar = Get-Content -LiteralPath (Resolve-Path -LiteralPath $SidecarPath).ProviderPath -Raw -Encoding utf8 | ConvertFrom-Json
    $tags = Get-PhotoMetadata -Path $source
    $writes = [System.Collections.Generic.List[string]]::new()

    # Date taken.
    $dateStatus = 'NotInSidecar'
    $stamp = if ($sidecar.PSObject.Properties['photoTakenTime']) { "$($sidecar.photoTakenTime.timestamp)" }
    if ($stamp) {
        $utc = [DateTimeOffset]::FromUnixTimeSeconds([long]$stamp)
        $fileDate = Get-FirstTag $tags 'DateTimeOriginal'
        $fileOffset = Get-FirstTag $tags 'OffsetTimeOriginal', 'OffsetTime', 'OffsetTimeDigitized'
        $offset = if ($UtcOffset) { ConvertTo-Offset $UtcOffset } elseif ($fileOffset) { ConvertTo-Offset $fileOffset } else { [TimeSpan]::Zero }
        $dateStatus = 'Written'
        if ($fileDate) {
            $local = [datetime]::ParseExact($fileDate.Substring(0, 19), 'yyyy:MM:dd HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture)
            $same = if ($fileOffset) {
                [Math]::Abs(([DateTimeOffset]::new($local, (ConvertTo-Offset $fileOffset)) - $utc).TotalSeconds) -le 3
            } else {
                $hours = ($local - $utc.UtcDateTime).TotalHours
                [Math]::Abs($hours - [Math]::Round($hours)) -le 3 / 3600 -and [Math]::Abs($hours) -le 14
            }
            if ($same) { $dateStatus = 'Matches' }
            elseif (-not $Force) { throw "The photo's date taken ($fileDate $fileOffset) is not the sidecar's ($($utc.UtcDateTime.ToString('u'))). Use -Force to overwrite it." }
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
        if ($lat -and $lon) {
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
            }
        }
    }

    $target = $source
    if ($Destination) {
        $Destination = $PSCmdlet.GetUnresolvedProviderPathFromPSPath($Destination)
        if (-not [string]::Equals($Destination, $source, [StringComparison]::OrdinalIgnoreCase)) {
            if (-not $PSCmdlet.ShouldProcess($Destination, "Write $source with the date and location of $SidecarPath")) { return }
            Copy-Item -LiteralPath $source -Destination $Destination -Force -ErrorAction Stop
            $target = $Destination
        }
    }
    if ($writes.Count -gt 0 -and ($target -ne $source -or $PSCmdlet.ShouldProcess($target, "Write the date and location of $SidecarPath"))) {
        try {
            Invoke-ExifTool -Arguments (@('-overwrite_original', '-n') + $writes + $target) | Out-Null
        } catch {
            if ($target -ne $source) { Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue -WhatIf:$false -Confirm:$false }
            throw
        }
    }
    [pscustomobject]@{ Path = $target; DateTaken = $dateStatus; Location = $placeStatus }
}

Export-ModuleMember -Function Get-PhotoMetadata, Compare-PhotoMetadata, Restore-PhotoMetadata, Restore-PhotoMetadataFromSidecar
