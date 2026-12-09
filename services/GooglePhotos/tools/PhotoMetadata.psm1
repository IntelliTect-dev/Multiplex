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
    'XMP-exif:PixelXDimension', 'XMP-exif:PixelYDimension', 'XMP-mwg-rs:*'
)

# Bookkeeping that every writer rewrites and nobody reads as photo metadata.
$script:NoiseTags = @(
    'SourceFile', 'ExifTool:*', 'System:*', 'File:*', 'Composite:*',
    'XMP-x:XMPToolkit', 'Photoshop:IPTCDigest', 'IPTC:CodedCharacterSet',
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
            if ($original[$key] -ceq $copy[$key]) { 'Kept' } else { 'Changed' }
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
    $exifArgs = @('-overwrite_original', '-all=', '-tagsFromFile', '@')
    $exifArgs += $keepFromCopy | ForEach-Object { "-$_" }
    $exifArgs += '-tagsFromFile', $original, '-all:all'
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

Export-ModuleMember -Function Get-PhotoMetadata, Compare-PhotoMetadata, Restore-PhotoMetadata
