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
    'IFD1:*', 'ICC_Profile:*', 'ICC-header:*', 'JFIF:*'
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
    param([Parameter(Mandatory)][string[]]$Arguments)
    $exe = Get-ExifToolPath
    $output = & $exe @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "ExifTool failed (exit $LASTEXITCODE): $($output -join [Environment]::NewLine)"
    }
    return $output
}

function Test-TagMatch {
    param([string]$Key, [string[]]$Patterns)
    # A key without a group ("SourceFile") is matched by its whole name.
    $group, $name = if ($Key -like '*:*') { $Key -split ':', 2 } else { '', $Key }
    foreach ($p in $Patterns) {
        if ($p -notlike '*:*') { if ($name -eq $p) { return $true }; continue }
        $pg, $pn = $p -split ':', 2
        if ($group -eq $pg -and ($pn -eq '*' -or $pn -eq $name)) { return $true }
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
    $json = Invoke-ExifTool -Arguments @('-json', '-G1', '-a', '-n', '-charset', 'filename=utf8', $resolved)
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
        picture. The pixels are not touched.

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
    $target = (Resolve-Path -LiteralPath $Path).ProviderPath
    if ($Destination) {
        $Destination = [IO.Path]::GetFullPath($Destination)
        if (-not $PSCmdlet.ShouldProcess($Destination, "Write $target with the metadata of $original")) { return }
        Copy-Item -LiteralPath $target -Destination $Destination -Force
        $target = $Destination
    } elseif (-not $PSCmdlet.ShouldProcess($target, "Replace the metadata with that of $original")) {
        return
    }

    $keepFromCopy = 'Orientation', 'ColorSpace', 'ICC_Profile', 'ExifImageWidth', 'ExifImageHeight', 'YCbCrSubSampling'
    $exifArgs = @('-overwrite_original', '-charset', 'filename=utf8', '-all=', '-tagsFromFile', '@')
    $exifArgs += $keepFromCopy | ForEach-Object { "-$_" }
    $exifArgs += '-tagsFromFile', $original, '-all:all'
    $exifArgs += ($keepFromCopy + 'ThumbnailImage' + 'IFD1:all') | ForEach-Object { "--$_" }
    $exifArgs += $target
    Invoke-ExifTool -Arguments $exifArgs | Out-Null
    return $target
}

Export-ModuleMember -Function Get-PhotoMetadata, Compare-PhotoMetadata, Restore-PhotoMetadata
