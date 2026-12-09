#Requires -Version 7.0
#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0.0' }
<#
    Metadata round trip (#377): can a photo that went through Google Photos --
    downloaded as is, or cropped in the web editor -- get its original metadata
    back, so the date taken and the location survive?

    The fixtures are synthetic. metadata-roundtrip-source.jpg was made for this
    test. The two google-*.jpg files are that same image after a real trip
    through photos.google.com on 2026-12-09: cropped and saved as a copy, and
    cropped and saved in place, then downloaded.

    Run: Invoke-Pester -Path services/GooglePhotos/tests/PhotoMetadata.Tests.ps1
    Needs ExifTool; every test is skipped when it is missing.
#>

BeforeDiscovery {
    $script:HasExifTool = [bool]($env:EXIFTOOL_PATH -or
        (Get-Command exiftool -CommandType Application -ErrorAction SilentlyContinue) -or
        (Test-Path -LiteralPath 'C:\Program Files\ExifTool\exiftool.exe'))
}

BeforeAll {
    Import-Module (Join-Path $PSScriptRoot '..\tools\PhotoMetadata.psm1') -Force
    $script:Fixtures = Join-Path $PSScriptRoot 'fixtures'
    $script:Source = Join-Path $Fixtures 'metadata-roundtrip-source.jpg'

    # The tags the owner needs first: when the photo was taken, and where.
    $script:DateAndPlace = @(
        'ExifIFD:DateTimeOriginal', 'ExifIFD:OffsetTimeOriginal', 'ExifIFD:SubSecTimeOriginal',
        'GPS:GPSLatitude', 'GPS:GPSLatitudeRef', 'GPS:GPSLongitude', 'GPS:GPSLongitudeRef',
        'GPS:GPSAltitude'
    )

    function Get-ImageDataHash([string]$Path) {
        # Read only through the module, so the hash comes from the same ExifTool.
        $exe = if ($env:EXIFTOOL_PATH) { $env:EXIFTOOL_PATH }
               elseif (Get-Command exiftool -ErrorAction SilentlyContinue) { 'exiftool' }
               else { 'C:\Program Files\ExifTool\exiftool.exe' }
        (& $exe -s3 -ImageDataMD5 $Path) | Select-Object -First 1
    }

    function Copy-Fixture([string]$Name) {
        $to = Join-Path $TestDrive ([guid]::NewGuid().ToString('n') + '-' + $Name)
        Copy-Item -LiteralPath (Join-Path $Fixtures $Name) -Destination $to
        $to
    }

    function Invoke-TestExifTool([string[]]$Arguments) {
        $exe = if ($env:EXIFTOOL_PATH) { $env:EXIFTOOL_PATH }
               elseif (Get-Command exiftool -ErrorAction SilentlyContinue) { 'exiftool' }
               else { 'C:\Program Files\ExifTool\exiftool.exe' }
        & $exe -q @Arguments
        if ($LASTEXITCODE -ne 0) { throw "exiftool $Arguments failed" }
    }

    function Remove-AllMetadata([string]$Path) {
        Invoke-TestExifTool @('-overwrite_original', '-all=', $Path)
    }
}

Describe 'Compare-PhotoMetadata' -Skip:(-not $HasExifTool) {
    It 'reports every tag as kept when a photo is compared with itself' {
        $result = Compare-PhotoMetadata -OriginalPath $Source -CopyPath $Source
        $result | Should -Not -BeNullOrEmpty
        ($result | Where-Object Status -ne 'Kept') | Should -BeNullOrEmpty
    }

    It 'reports the date taken and the location as dropped when the copy has no metadata' {
        $bare = Copy-Fixture 'metadata-roundtrip-source.jpg'
        Remove-AllMetadata $bare

        $dropped = Compare-PhotoMetadata -OriginalPath $Source -CopyPath $bare |
            Where-Object Status -eq 'Dropped' | ForEach-Object Tag
        foreach ($tag in $DateAndPlace) { $dropped | Should -Contain $tag }
    }

    It 'leaves pixel tags out unless they are asked for' {
        $crop = Join-Path $Fixtures 'google-crop-in-place.jpg'
        (Compare-PhotoMetadata -OriginalPath $Source -CopyPath $crop).Tag |
            Should -Not -Contain 'ExifIFD:ExifImageWidth'
        (Compare-PhotoMetadata -OriginalPath $Source -CopyPath $crop -IncludePixelTags).Tag |
            Should -Contain 'ExifIFD:ExifImageWidth'
    }
}

Describe 'Google Photos keeps the date taken and the location' -Skip:(-not $HasExifTool) {
    # What came back from photos.google.com, before any restore.
    It 'keeps <_> in a crop saved as a copy, and in a crop saved in place' -ForEach @(
        'ExifIFD:DateTimeOriginal', 'ExifIFD:OffsetTimeOriginal',
        'GPS:GPSLatitude', 'GPS:GPSLatitudeRef', 'GPS:GPSLongitude', 'GPS:GPSLongitudeRef'
    ) {
        foreach ($edited in 'google-crop-save-copy.jpg', 'google-crop-in-place.jpg') {
            $row = Compare-PhotoMetadata -OriginalPath $Source -CopyPath (Join-Path $Fixtures $edited) |
                Where-Object Tag -eq $_
            $row.Status | Should -Be 'Kept' -Because "$edited should still carry $_"
        }
    }
}

Describe 'Restore-PhotoMetadata' -Skip:(-not $HasExifTool) {
    It 'puts back every tag, the date taken and the location included, on a copy with no metadata' {
        $bare = Copy-Fixture 'metadata-roundtrip-source.jpg'
        Remove-AllMetadata $bare
        $pixelsBefore = Get-ImageDataHash $bare

        Restore-PhotoMetadata -OriginalPath $Source -Path $bare | Out-Null

        $result = Compare-PhotoMetadata -OriginalPath $Source -CopyPath $bare
        ($result | Where-Object Status -ne 'Kept') | Should -BeNullOrEmpty
        foreach ($tag in $DateAndPlace) { $result.Tag | Should -Contain $tag }
        Get-ImageDataHash $bare | Should -Be $pixelsBefore
    }

    It 'makes <_> carry exactly the original metadata, and keeps its own size and pixels' -ForEach @(
        'google-crop-save-copy.jpg', 'google-crop-in-place.jpg'
    ) {
        $edited = Copy-Fixture $_
        $sizeBefore = (Get-PhotoMetadata -Path $edited)['File:ImageWidth']
        $pixelsBefore = Get-ImageDataHash $edited

        Restore-PhotoMetadata -OriginalPath $Source -Path $edited | Out-Null

        $result = Compare-PhotoMetadata -OriginalPath $Source -CopyPath $edited
        $result | Should -Not -BeNullOrEmpty
        $notKept = $result | Where-Object Status -ne 'Kept'
        $notKept | Should -BeNullOrEmpty -Because ($notKept | Out-String)
        (Get-PhotoMetadata -Path $edited)['File:ImageWidth'] | Should -Be $sizeBefore
        Get-ImageDataHash $edited | Should -Be $pixelsBefore
    }

    It 'removes tags the editor added, such as the editing software' {
        $edited = Copy-Fixture 'google-crop-in-place.jpg'
        (Get-PhotoMetadata -Path $edited)['IFD0:Software'] | Should -Be 'Picasa'

        Restore-PhotoMetadata -OriginalPath $Source -Path $edited | Out-Null

        (Get-PhotoMetadata -Path $edited).Contains('IFD0:Software') | Should -BeFalse
    }

    It 'writes to -Destination and leaves the input file alone' {
        $edited = Copy-Fixture 'google-crop-in-place.jpg'
        $hashBefore = (Get-FileHash -LiteralPath $edited).Hash
        $out = Join-Path $TestDrive 'restored.jpg'

        $written = Restore-PhotoMetadata -OriginalPath $Source -Path $edited -Destination $out

        $written | Should -Be $out
        (Get-FileHash -LiteralPath $edited).Hash | Should -Be $hashBefore
        (Get-PhotoMetadata -Path $out)['ExifIFD:DateTimeOriginal'] | Should -Be '2026:11:20 14:30:15'
    }
}

Describe 'Restore-PhotoMetadata keeps what describes the edited pixels' -Skip:(-not $HasExifTool) {
    BeforeAll {
        # An original whose pixel tags differ from the crop's: rotated, with
        # its own thumbnail and XMP image size. None of these may reach the crop.
        $script:RotatedOriginal = Copy-Fixture 'metadata-roundtrip-source.jpg'
        $thumb = Join-Path $TestDrive 'thumb.jpg'
        Copy-Item -LiteralPath (Join-Path $Fixtures 'google-crop-in-place.jpg') -Destination $thumb
        Invoke-TestExifTool @('-overwrite_original', '-all=', $thumb)
        Invoke-TestExifTool @('-overwrite_original', '-n', '-IFD0:Orientation=6',
            "-ThumbnailImage<=$thumb", '-XMP-tiff:ImageWidth=2400', '-XMP-tiff:ImageHeight=1800',
            $RotatedOriginal)
    }

    It 'keeps the crop''s colour space and image size' {
        $edited = Copy-Fixture 'google-crop-in-place.jpg'
        Restore-PhotoMetadata -OriginalPath $Source -Path $edited | Out-Null
        $m = Get-PhotoMetadata -Path $edited
        $m['ExifIFD:ColorSpace'] | Should -Be '1'
        $m['ExifIFD:ExifImageWidth'] | Should -Be '1798'
        $m['ExifIFD:ExifImageHeight'] | Should -Be '1011'
    }

    It 'keeps the crop''s orientation, and copies neither the thumbnail nor the XMP size' {
        $edited = Copy-Fixture 'google-crop-in-place.jpg'
        Restore-PhotoMetadata -OriginalPath $RotatedOriginal -Path $edited | Out-Null
        $m = Get-PhotoMetadata -Path $edited
        $m['IFD0:Orientation'] | Should -Be '1'
        $m.Contains('IFD1:ThumbnailImage') | Should -BeFalse
        $m.Contains('XMP-tiff:ImageWidth') | Should -BeFalse
        $m['ExifIFD:DateTimeOriginal'] | Should -Be '2026:11:20 14:30:15'
    }
}

Describe 'Restore-PhotoMetadata refuses to lose data' -Skip:(-not $HasExifTool) {
    It 'throws, and leaves the copy alone, when the original has no date taken or location' {
        $bareOriginal = Copy-Fixture 'metadata-roundtrip-source.jpg'
        Remove-AllMetadata $bareOriginal
        $edited = Copy-Fixture 'google-crop-save-copy.jpg'
        $hashBefore = (Get-FileHash -LiteralPath $edited).Hash

        { Restore-PhotoMetadata -OriginalPath $bareOriginal -Path $edited } | Should -Throw '*date taken*'
        (Get-FileHash -LiteralPath $edited).Hash | Should -Be $hashBefore
    }

    It 'throws when -Destination is the original' {
        $original = Copy-Fixture 'metadata-roundtrip-source.jpg'
        $hashBefore = (Get-FileHash -LiteralPath $original).Hash
        $edited = Copy-Fixture 'google-crop-save-copy.jpg'

        { Restore-PhotoMetadata -OriginalPath $original -Path $edited -Destination $original } |
            Should -Throw '*original*'
        (Get-FileHash -LiteralPath $original).Hash | Should -Be $hashBefore
    }

    It 'removes a half-written -Destination when the restore fails' {
        $notAPhoto = Join-Path $TestDrive 'not-a-photo.jpg'
        Set-Content -LiteralPath $notAPhoto -Value 'not a jpeg'
        $out = Join-Path $TestDrive 'failed-out.jpg'

        { Restore-PhotoMetadata -OriginalPath $Source -Path $notAPhoto -Destination $out } | Should -Throw
        Test-Path -LiteralPath $out | Should -BeFalse
    }
}

Describe 'Restore-PhotoMetadata paths' -Skip:(-not $HasExifTool) {
    It 'writes a relative -Destination under the current PowerShell location' {
        $edited = Copy-Fixture 'google-crop-save-copy.jpg'
        $dir = Join-Path $TestDrive ([guid]::NewGuid().ToString('n'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        Push-Location $dir
        try {
            $written = Restore-PhotoMetadata -OriginalPath $Source -Path $edited -Destination '.\relative-out.jpg'
        } finally { Pop-Location }

        $written | Should -Be (Join-Path $dir 'relative-out.jpg')
        Test-Path -LiteralPath (Join-Path $dir 'relative-out.jpg') | Should -BeTrue
    }

    It 'reads and restores files whose names are not ASCII: <_>' -ForEach @(
        'Café photo.jpg', '日本語 写真.jpg'
    ) {
        $dir = Join-Path $TestDrive ([guid]::NewGuid().ToString('n'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        $original = Join-Path $dir ("original " + $_)
        $edited = Join-Path $dir ("edited " + $_)
        Copy-Item -LiteralPath $Source -Destination $original
        Copy-Item -LiteralPath (Join-Path $Fixtures 'google-crop-in-place.jpg') -Destination $edited

        (Get-PhotoMetadata -Path $original)['ExifIFD:DateTimeOriginal'] | Should -Be '2026:11:20 14:30:15'
        Restore-PhotoMetadata -OriginalPath $original -Path $edited | Out-Null
        (Get-PhotoMetadata -Path $edited).Contains('IFD0:Software') | Should -BeFalse
    }
}
