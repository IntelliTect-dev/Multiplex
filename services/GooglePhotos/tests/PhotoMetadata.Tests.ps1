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

    function Remove-AllMetadata([string]$Path) {
        $exe = if ($env:EXIFTOOL_PATH) { $env:EXIFTOOL_PATH }
               elseif (Get-Command exiftool -ErrorAction SilentlyContinue) { 'exiftool' }
               else { 'C:\Program Files\ExifTool\exiftool.exe' }
        & $exe -q -overwrite_original -all= $Path
        if ($LASTEXITCODE -ne 0) { throw "exiftool -all= failed on $Path" }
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

        $notKept = Compare-PhotoMetadata -OriginalPath $Source -CopyPath $edited |
            Where-Object Status -ne 'Kept'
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
