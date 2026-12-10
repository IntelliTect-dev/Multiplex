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

    # A synthetic C2PA Content Credential, laid out as Google's Magic Eraser
    # writes one (a JUMBF store in a JPEG APP11 segment, with a claim naming
    # the editor and an actions assertion), but unsigned. Google's real copy is
    # not committed: its credential carries the phone app's certificates.
    function ConvertTo-Cbor($Value) {
        $out = [System.Collections.Generic.List[byte]]::new()
        function Add-Head([int]$Major, [int]$Length) {
            if ($Length -lt 24) { $out.Add([byte](($Major -shl 5) -bor $Length)) }
            elseif ($Length -lt 256) { $out.Add([byte](($Major -shl 5) -bor 24)); $out.Add([byte]$Length) }
            else { $out.Add([byte](($Major -shl 5) -bor 25)); $out.Add([byte]($Length -shr 8)); $out.Add([byte]($Length -band 255)) }
        }
        function Add-Item($Item) {
            if ($Item -is [string]) { $bytes = [Text.Encoding]::UTF8.GetBytes($Item); Add-Head 3 $bytes.Length; $out.AddRange($bytes) }
            elseif ($Item -is [System.Collections.IDictionary]) { Add-Head 5 $Item.Count; foreach ($k in $Item.Keys) { Add-Item ([string]$k); Add-Item $Item[$k] } }
            elseif ($Item -is [array]) { Add-Head 4 $Item.Count; foreach ($i in $Item) { Add-Item $i } }
            else { throw "Unsupported CBOR value $Item" }
        }
        Add-Item $Value
        , $out.ToArray()
    }

    function New-JumbfBox([string]$Type, [byte[]]$Payload) {
        $len = 8 + $Payload.Length
        , ([byte[]](@([byte]($len -shr 24), [byte](($len -shr 16) -band 255), [byte](($len -shr 8) -band 255), [byte]($len -band 255)) + [Text.Encoding]::ASCII.GetBytes($Type) + $Payload))
    }

    function New-JumbfSuperbox([string]$ContentType, [string]$Label, [byte[][]]$Children) {
        $uuid = [Text.Encoding]::ASCII.GetBytes($ContentType) + [byte[]](0x00, 0x11, 0x00, 0x10, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71)
        $jumd = New-JumbfBox 'jumd' ([byte[]]($uuid + [byte]0x03 + [Text.Encoding]::ASCII.GetBytes($Label) + [byte]0))
        $body = [System.Collections.Generic.List[byte]]::new(); $body.AddRange($jumd); foreach ($c in $Children) { $body.AddRange($c) }
        New-JumbfBox 'jumb' $body.ToArray()
    }

    function Add-SyntheticC2pa([string]$Path, [string]$Generator = 'Synthetic AI Editor',
            [string]$SourceType = 'http://cv.iptc.org/newscodes/digitalsourcetype/compositeWithTrainedAlgorithmicMedia',
            [object[]]$Manifests) {
        # One manifest by default. -Manifests: a list of @{ Generator; SourceTypes }
        # in file order (the last is the active one); a $null Generator leaves
        # the claim without one, an empty source type gives an action without one.
        if (-not $Manifests) { $Manifests = @(@{ Generator = $Generator; SourceTypes = @($SourceType) }) }
        $built = foreach ($m in $Manifests) {
            $actionList = @(foreach ($t in $m.SourceTypes) {
                $a = [ordered]@{ action = 'c2pa.edited' }; if ($t) { $a.digitalSourceType = $t }; $a
            })
            $actions = New-JumbfSuperbox 'cbor' 'c2pa.actions.v2' @(, (New-JumbfBox 'cbor' (ConvertTo-Cbor ([ordered]@{ actions = $actionList }))))
            $assertions = New-JumbfSuperbox 'c2as' 'c2pa.assertions' @(, $actions)
            $claimMap = [ordered]@{ instanceID = 'synthetic-instance' }
            if ($m.Generator) { $claimMap.claim_generator_info = @(, [ordered]@{ name = $m.Generator }) }
            $claim = New-JumbfSuperbox 'c2cl' 'c2pa.claim.v2' @(, (New-JumbfBox 'cbor' (ConvertTo-Cbor $claimMap)))
            , (New-JumbfSuperbox 'c2ma' "urn:c2pa:synthetic-manifest-$([guid]::NewGuid().ToString('n').Substring(0, 8))" @($assertions, $claim))
        }
        $store = New-JumbfSuperbox 'c2pa' 'c2pa' ([byte[][]]@($built))
        $payload = [byte[]](0x4A, 0x50, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01) + $store
        $segLen = 2 + $payload.Length
        $jpeg = [IO.File]::ReadAllBytes($Path)
        $segment = [byte[]](0xFF, 0xEB, [byte]($segLen -shr 8), [byte]($segLen -band 255)) + $payload
        [IO.File]::WriteAllBytes($Path, [byte[]]($jpeg[0..1] + $segment + $jpeg[2..($jpeg.Length - 1)]))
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

Describe 'Restore-PhotoMetadata on real phone photo shapes' -Skip:(-not $HasExifTool) {
    BeforeAll {
        # Wrap a JPEG and a second, embedded JPEG into one Multi-Picture
        # Format file -- the layout of an Ultra HDR photo, whose second image
        # is the gain map for the first one's pixels.
        function New-MpfJpeg([byte[]]$Primary, [byte[]]$Second) {
            $be = { param([long]$v, [int]$n) $b = [BitConverter]::GetBytes([uint32]$v); [array]::Reverse($b); $b[(4 - $n)..3] }
            $ifdCount = 3; $ifdSize = 2 + 12 * $ifdCount + 4; $entriesOffset = 8 + $ifdSize
            $tiffLen = $entriesOffset + 32
            $segLen = 2 + 4 + $tiffLen          # length field + "MPF\0" + TIFF block
            $app2Total = 2 + $segLen            # marker + segment
            $primaryLen = $Primary.Length + $app2Total
            $tiffStartInFile = 2 + 2 + 2 + 4    # SOI, APP2 marker, length, "MPF\0"
            $secondOffset = $primaryLen - $tiffStartInFile
            $t = [System.Collections.Generic.List[byte]]::new()
            $t.AddRange([byte[]](0x4D, 0x4D, 0x00, 0x2A)); $t.AddRange([byte[]](& $be 8 4))
            $t.AddRange([byte[]](& $be $ifdCount 2))
            $t.AddRange([byte[]](0xB0, 0x00, 0x00, 0x07)); $t.AddRange([byte[]](& $be 4 4)); $t.AddRange([byte[]][char[]]'0100')
            $t.AddRange([byte[]](0xB0, 0x01, 0x00, 0x04)); $t.AddRange([byte[]](& $be 1 4)); $t.AddRange([byte[]](& $be 2 4))
            $t.AddRange([byte[]](0xB0, 0x02, 0x00, 0x07)); $t.AddRange([byte[]](& $be 32 4)); $t.AddRange([byte[]](& $be $entriesOffset 4))
            $t.AddRange([byte[]](& $be 0 4))
            $t.AddRange([byte[]](& $be 0x20030000 4)); $t.AddRange([byte[]](& $be $primaryLen 4)); $t.AddRange([byte[]](& $be 0 4)); $t.AddRange([byte[]](0, 0, 0, 0))
            $t.AddRange([byte[]](& $be 0 4)); $t.AddRange([byte[]](& $be $Second.Length 4)); $t.AddRange([byte[]](& $be $secondOffset 4)); $t.AddRange([byte[]](0, 0, 0, 0))
            $out = [System.Collections.Generic.List[byte]]::new()
            $out.AddRange([byte[]](0xFF, 0xD8, 0xFF, 0xE2)); $out.AddRange([byte[]](& $be $segLen 2))
            $out.AddRange([byte[]](0x4D, 0x50, 0x46, 0x00)); $out.AddRange($t)
            $out.AddRange([byte[]]$Primary[2..($Primary.Length - 1)])
            $out.AddRange($Second)
            , $out.ToArray()
        }
    }

    It 'copies camera values exactly, without rounding them' {
        $original = Copy-Fixture 'metadata-roundtrip-source.jpg'
        Invoke-TestExifTool @('-overwrite_original', '-n', '-ExposureTime=0.008333', '-ShutterSpeedValue=6.906891',
            '-ApertureValue=1.695994', '-FNumber=1.79', '-FocalLength=4.44', $original)
        $edited = Copy-Fixture 'google-crop-save-copy.jpg'

        Restore-PhotoMetadata -OriginalPath $original -Path $edited | Out-Null

        $rows = Compare-PhotoMetadata -OriginalPath $original -CopyPath $edited |
            Where-Object Tag -in 'ExifIFD:ExposureTime', 'ExifIFD:ShutterSpeedValue', 'ExifIFD:ApertureValue', 'ExifIFD:FNumber', 'ExifIFD:FocalLength'
        $rows.Count | Should -Be 5
        ($rows | Where-Object Status -ne 'Kept') | Should -BeNullOrEmpty -Because ($rows | Out-String)
    }

    It 'keeps the copy''s embedded second image (an Ultra HDR gain map)' {
        $primary = [IO.File]::ReadAllBytes((Join-Path $Fixtures 'google-crop-save-copy.jpg'))
        $secondPath = Copy-Fixture 'google-crop-in-place.jpg'
        Remove-AllMetadata $secondPath
        $second = [IO.File]::ReadAllBytes($secondPath)
        $edited = Join-Path $TestDrive 'ultra-hdr-like.jpg'
        [IO.File]::WriteAllBytes($edited, (New-MpfJpeg $primary $second))
        (Get-PhotoMetadata -Path $edited).Contains('MPImage2:MPImageLength') | Should -BeTrue -Because 'the fixture must be a valid MPF file'

        Restore-PhotoMetadata -OriginalPath $Source -Path $edited | Out-Null

        $m = Get-PhotoMetadata -Path $edited
        $m['ExifIFD:DateTimeOriginal'] | Should -Be '2026:11:20 14:30:15'
        $m['MPImage2:MPImageLength'] | Should -Be "$($second.Length)"
        $bytes = [IO.File]::ReadAllBytes($edited)
        $tail = [byte[]]$bytes[($bytes.Length - $second.Length)..($bytes.Length - 1)]
        [Convert]::ToBase64String($tail) | Should -Be ([Convert]::ToBase64String($second))
    }
}

Describe 'Compare-PhotoMetadata number precision' {
    # ExifTool stores a number as a fraction of its own choosing, so a value
    # copied exactly can read back a few parts per billion away (a real phone
    # photo's 1731/1000000 s came back as 0.001731000009).
    BeforeAll {
        Mock -ModuleName PhotoMetadata Get-PhotoMetadata -ParameterFilter { $Path -eq 'original' } {
            [ordered]@{ 'ExifIFD:ExposureTime' = '0.001731'; 'ExifIFD:FocalLength' = '6.809999943'; 'IFD0:Model' = 'Pixel 1' }
        }
        Mock -ModuleName PhotoMetadata Get-PhotoMetadata -ParameterFilter { $Path -eq 'copy' } {
            [ordered]@{ 'ExifIFD:ExposureTime' = '0.001731000009'; 'ExifIFD:FocalLength' = '6.9'; 'IFD0:Model' = 'Pixel 10' }
        }
        $script:Rows = Compare-PhotoMetadata -OriginalPath 'original' -CopyPath 'copy'
    }

    It 'treats a number within a millionth as kept' {
        ($Rows | Where-Object Tag -eq 'ExifIFD:ExposureTime').Status | Should -Be 'Kept'
    }

    It 'treats a real numeric change as changed' {
        ($Rows | Where-Object Tag -eq 'ExifIFD:FocalLength').Status | Should -Be 'Changed'
    }

    It 'compares text exactly' {
        ($Rows | Where-Object Tag -eq 'IFD0:Model').Status | Should -Be 'Changed'
    }
}

Describe 'Restore-PhotoMetadataFromSidecar' -Skip:(-not $HasExifTool) {
    # Google Takeout writes the date taken (as UTC) and the location to a JSON
    # file beside each photo. The synthetic sidecar matches the source photo:
    # 2026-11-20 03:30:15 UTC (14:30:15 at +11:00), 17.7334 S 168.3273 E.
    BeforeAll {
        $script:Sidecar = Join-Path $Fixtures 'metadata-roundtrip-source.jpg.supplemental-metadata.json'

        function New-Sidecar([scriptblock]$Change) {
            $j = Get-Content -LiteralPath $Sidecar -Raw | ConvertFrom-Json
            & $Change $j
            $p = Join-Path $TestDrive ([guid]::NewGuid().ToString('n') + '.json')
            $j | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $p
            $p
        }
    }

    It 'writes the date taken and the location onto a photo that has neither' {
        $bare = Copy-Fixture 'metadata-roundtrip-source.jpg'
        Remove-AllMetadata $bare

        $result = Restore-PhotoMetadataFromSidecar -Path $bare -SidecarPath $Sidecar -UtcOffset '+11:00'

        $m = Get-PhotoMetadata -Path $bare
        $m['ExifIFD:DateTimeOriginal'] | Should -Be '2026:11:20 14:30:15'
        $m['ExifIFD:OffsetTimeOriginal'] | Should -Be '+11:00'
        [Math]::Abs([double]$m['Composite:GPSLatitude'] - (-17.7334)) | Should -BeLessThan 1e-6
        [Math]::Abs([double]$m['Composite:GPSLongitude'] - (168.3273)) | Should -BeLessThan 1e-6
        [Math]::Abs([double]$m['GPS:GPSAltitude'] - (31.5)) | Should -BeLessThan 1e-6
        $result.DateTaken | Should -Be 'Written'
        $result.Location | Should -Be 'Written'
    }

    It 'writes the date taken as UTC when no offset is known' {
        $bare = Copy-Fixture 'metadata-roundtrip-source.jpg'
        Remove-AllMetadata $bare

        Restore-PhotoMetadataFromSidecar -Path $bare -SidecarPath $Sidecar | Out-Null

        $m = Get-PhotoMetadata -Path $bare
        $m['ExifIFD:DateTimeOriginal'] | Should -Be '2026:11:20 03:30:15'
        $m['ExifIFD:OffsetTimeOriginal'] | Should -Be '+00:00'
    }

    It 'changes nothing when the photo already agrees with the sidecar' {
        $photo = Copy-Fixture 'metadata-roundtrip-source.jpg'
        $hash = (Get-FileHash -LiteralPath $photo).Hash

        $result = Restore-PhotoMetadataFromSidecar -Path $photo -SidecarPath $Sidecar

        (Get-FileHash -LiteralPath $photo).Hash | Should -Be $hash
        $result.DateTaken | Should -Be 'Matches'
        $result.Location | Should -Be 'Matches'
    }

    It 'treats a date taken without an offset as matching when it is the same moment in local time' {
        $photo = Copy-Fixture 'metadata-roundtrip-source.jpg'
        Invoke-TestExifTool @('-overwrite_original', '-OffsetTimeOriginal=', '-OffsetTime=', '-OffsetTimeDigitized=', $photo)

        (Restore-PhotoMetadataFromSidecar -Path $photo -SidecarPath $Sidecar).DateTaken | Should -Be 'Matches'
    }

    It 'refuses to overwrite a different date taken, and does with -Force' {
        $photo = Copy-Fixture 'metadata-roundtrip-source.jpg'
        $other = New-Sidecar { param($j) $j.photoTakenTime.timestamp = '1795149015' }   # one hour later
        $hash = (Get-FileHash -LiteralPath $photo).Hash

        { Restore-PhotoMetadataFromSidecar -Path $photo -SidecarPath $other } | Should -Throw '*date taken*'
        (Get-FileHash -LiteralPath $photo).Hash | Should -Be $hash

        Restore-PhotoMetadataFromSidecar -Path $photo -SidecarPath $other -Force | Out-Null
        $m = Get-PhotoMetadata -Path $photo
        $m['ExifIFD:DateTimeOriginal'] | Should -Be '2026:11:20 15:30:15'
        $m['ExifIFD:OffsetTimeOriginal'] | Should -Be '+11:00'
    }

    It 'refuses to overwrite a different location' {
        $photo = Copy-Fixture 'metadata-roundtrip-source.jpg'
        $other = New-Sidecar { param($j) $j.geoData.latitude = -18.0 }

        { Restore-PhotoMetadataFromSidecar -Path $photo -SidecarPath $other } | Should -Throw '*location*'
    }

    It 'writes no location when the sidecar has none' {
        $bare = Copy-Fixture 'metadata-roundtrip-source.jpg'
        Remove-AllMetadata $bare
        $noPlace = New-Sidecar { param($j)
            $j.geoData.latitude = 0.0; $j.geoData.longitude = 0.0; $j.geoData.altitude = 0.0
            $j.PSObject.Properties.Remove('geoDataExif') }

        $result = Restore-PhotoMetadataFromSidecar -Path $bare -SidecarPath $noPlace

        $result.Location | Should -Be 'NotInSidecar'
        (Get-PhotoMetadata -Path $bare).Contains('Composite:GPSLatitude') | Should -BeFalse
        (Get-PhotoMetadata -Path $bare)['ExifIFD:DateTimeOriginal'] | Should -Be '2026:11:20 03:30:15'
    }

    It 'falls back to the location from the uploaded file (geoDataExif)' {
        $bare = Copy-Fixture 'metadata-roundtrip-source.jpg'
        Remove-AllMetadata $bare
        $exifOnly = New-Sidecar { param($j) $j.geoData.latitude = 0.0; $j.geoData.longitude = 0.0 }

        Restore-PhotoMetadataFromSidecar -Path $bare -SidecarPath $exifOnly | Out-Null

        [Math]::Abs([double](Get-PhotoMetadata -Path $bare)['Composite:GPSLatitude'] - (-17.7334)) | Should -BeLessThan 1e-6
    }

    It 'writes to -Destination and leaves the input alone' {
        $bare = Copy-Fixture 'metadata-roundtrip-source.jpg'
        Remove-AllMetadata $bare
        $hash = (Get-FileHash -LiteralPath $bare).Hash
        $out = Join-Path $TestDrive 'from-sidecar.jpg'

        Restore-PhotoMetadataFromSidecar -Path $bare -SidecarPath $Sidecar -Destination $out | Out-Null

        (Get-FileHash -LiteralPath $bare).Hash | Should -Be $hash
        (Get-PhotoMetadata -Path $out)['ExifIFD:DateTimeOriginal'] | Should -Be '2026:11:20 03:30:15'
    }
}

Describe 'Restore-PhotoMetadataFromSidecar time tolerance' -Skip:(-not $HasExifTool) {
    # Real Takeout sidecars can sit a second or two away from the photo's own time.
    It 'treats a date taken two seconds from the sidecar as matching, with and without an offset' {
        $sidecarPath = Join-Path $Fixtures 'metadata-roundtrip-source.jpg.supplemental-metadata.json'
        $j = Get-Content -LiteralPath $sidecarPath -Raw | ConvertFrom-Json
        $j.photoTakenTime.timestamp = '1795145413'
        $offByOne = Join-Path $TestDrive 'off-by-two.json'
        $j | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $offByOne

        $withOffset = Copy-Fixture 'metadata-roundtrip-source.jpg'
        (Restore-PhotoMetadataFromSidecar -Path $withOffset -SidecarPath $offByOne).DateTaken | Should -Be 'Matches'

        $noOffset = Copy-Fixture 'metadata-roundtrip-source.jpg'
        Invoke-TestExifTool @('-overwrite_original', '-OffsetTimeOriginal=', '-OffsetTime=', '-OffsetTimeDigitized=', $noOffset)
        (Restore-PhotoMetadataFromSidecar -Path $noOffset -SidecarPath $offByOne).DateTaken | Should -Be 'Matches'
    }
}

Describe 'Restore-PhotoMetadataFromSidecar edge cases' -Skip:(-not $HasExifTool) {
    BeforeAll {
        $script:Sidecar = Join-Path $Fixtures 'metadata-roundtrip-source.jpg.supplemental-metadata.json'
        function New-Sidecar([scriptblock]$Change) {
            $j = Get-Content -LiteralPath $Sidecar -Raw | ConvertFrom-Json
            & $Change $j
            $p = Join-Path $TestDrive ([guid]::NewGuid().ToString('n') + '.json')
            $j | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $p
            $p
        }
        function New-PhotoWithLocalDate([string]$Local) {
            $p = Copy-Fixture 'metadata-roundtrip-source.jpg'
            Invoke-TestExifTool @('-overwrite_original', "-DateTimeOriginal=$Local", '-OffsetTimeOriginal=', '-OffsetTime=', '-OffsetTimeDigitized=', $p)
            $p
        }
    }

    It 'writes a western, below-sea-level location with the right references' {
        $bare = Copy-Fixture 'metadata-roundtrip-source.jpg'; Remove-AllMetadata $bare
        $west = New-Sidecar { param($j) $j.geoData.latitude = 40.5; $j.geoData.longitude = -75.25; $j.geoData.altitude = -12.5 }

        Restore-PhotoMetadataFromSidecar -Path $bare -SidecarPath $west | Out-Null

        $m = Get-PhotoMetadata -Path $bare
        $m['GPS:GPSLatitudeRef'] | Should -Be 'N'
        $m['GPS:GPSLongitudeRef'] | Should -Be 'W'
        $m['GPS:GPSAltitudeRef'] | Should -Be '1'
        [Math]::Abs([double]$m['Composite:GPSLongitude'] - (-75.25)) | Should -BeLessThan 1e-6
        [Math]::Abs([double]$m['Composite:GPSAltitude'] - (-12.5)) | Should -BeLessThan 1e-6
    }

    It 'writes local time for a negative -UtcOffset' {
        $bare = Copy-Fixture 'metadata-roundtrip-source.jpg'; Remove-AllMetadata $bare
        Restore-PhotoMetadataFromSidecar -Path $bare -SidecarPath $Sidecar -UtcOffset '-03:30' | Out-Null
        $m = Get-PhotoMetadata -Path $bare
        $m['ExifIFD:DateTimeOriginal'] | Should -Be '2026:11:20 00:00:15'
        $m['ExifIFD:OffsetTimeOriginal'] | Should -Be '-03:30'
    }

    It 'matches a date without an offset taken in a +05:45 zone, with and without -UtcOffset' {
        # 03:30:15 UTC is 09:15:15 at +05:45.
        $photo = New-PhotoWithLocalDate '2026:11:20 09:15:15'
        (Restore-PhotoMetadataFromSidecar -Path $photo -SidecarPath $Sidecar).DateTaken | Should -Be 'Matches'
        (Restore-PhotoMetadataFromSidecar -Path $photo -SidecarPath $Sidecar -UtcOffset '+05:45').DateTaken | Should -Be 'Matches'
    }

    It 'refuses a date without an offset that is <_> away from the sidecar' -ForEach @('30 minutes and 7 seconds', '20 hours') {
        $local = if ($_ -like '30*') { '2026:11:20 04:00:22' } else { '2026:11:20 23:30:15' }
        $photo = New-PhotoWithLocalDate $local
        { Restore-PhotoMetadataFromSidecar -Path $photo -SidecarPath $Sidecar } | Should -Throw '*date taken*'
    }

    It 'refuses a date without an offset that does not match the -UtcOffset given' {
        $photo = New-PhotoWithLocalDate '2026:11:20 09:15:15'
        { Restore-PhotoMetadataFromSidecar -Path $photo -SidecarPath $Sidecar -UtcOffset '+11:00' } | Should -Throw '*date taken*'
    }

    It 'treats a placeholder date taken (<_>) as missing and writes the sidecar''s' -ForEach @('0000:00:00 00:00:00', '    :  :     :  :  ') {
        $photo = Copy-Fixture 'metadata-roundtrip-source.jpg'
        Invoke-TestExifTool @('-overwrite_original', '-n', "-DateTimeOriginal=$_", '-OffsetTimeOriginal=', '-OffsetTime=', '-OffsetTimeDigitized=', $photo)
        (Get-PhotoMetadata -Path $photo)['ExifIFD:DateTimeOriginal'] | Should -Be $_ -Because 'the test must start from the placeholder'

        (Restore-PhotoMetadataFromSidecar -Path $photo -SidecarPath $Sidecar).DateTaken | Should -Be 'Written'
        (Get-PhotoMetadata -Path $photo)['ExifIFD:DateTimeOriginal'] | Should -Be '2026:11:20 03:30:15'
    }

    It 'reads a sidecar with missing fields without failing (<_>)' -ForEach @('no timestamp', 'no altitude', 'empty geoData') {
        $case = $_
        $bare = Copy-Fixture 'metadata-roundtrip-source.jpg'; Remove-AllMetadata $bare
        $odd = New-Sidecar { param($j)
            switch ($case) {
                'no timestamp' { $j.photoTakenTime.PSObject.Properties.Remove('timestamp') }
                'no altitude' { $j.geoData.PSObject.Properties.Remove('altitude') }
                'empty geoData' { $j.geoData = [pscustomobject]@{} }
            } }

        $r = Restore-PhotoMetadataFromSidecar -Path $bare -SidecarPath $odd
        $r.Location | Should -Be 'Written'   # from geoData, or from geoDataExif when geoData is empty
        if ($case -eq 'no timestamp') { $r.DateTaken | Should -Be 'NotInSidecar' } else { $r.DateTaken | Should -Be 'Written' }
    }

    It 'clears the old altitude when -Force moves the location to one without altitude' {
        $photo = Copy-Fixture 'metadata-roundtrip-source.jpg'
        $elsewhere = New-Sidecar { param($j) $j.geoData.latitude = 40.5; $j.geoData.longitude = -75.25; $j.geoData.altitude = 0.0 }

        $r = Restore-PhotoMetadataFromSidecar -Path $photo -SidecarPath $elsewhere -Force

        $r.Location | Should -Be 'Overwritten'
        (Get-PhotoMetadata -Path $photo).Contains('GPS:GPSAltitude') | Should -BeFalse
    }

    It 'refuses to overwrite a location it cannot read fully, such as GPS without its references' {
        $photo = Copy-Fixture 'metadata-roundtrip-source.jpg'
        Invoke-TestExifTool @('-overwrite_original', '-GPSLatitudeRef=', '-GPSLongitudeRef=', $photo)

        { Restore-PhotoMetadataFromSidecar -Path $photo -SidecarPath $Sidecar } | Should -Throw '*location*'
    }

    It 'refuses -Destination equal to the sidecar, and leaves the sidecar alone' {
        $bare = Copy-Fixture 'metadata-roundtrip-source.jpg'; Remove-AllMetadata $bare
        $copy = New-Sidecar { param($j) }
        $hash = (Get-FileHash -LiteralPath $copy).Hash

        { Restore-PhotoMetadataFromSidecar -Path $bare -SidecarPath $copy -Destination $copy } | Should -Throw '*sidecar*'
        (Get-FileHash -LiteralPath $copy).Hash | Should -Be $hash
    }

    It 'rejects an impossible -UtcOffset with a clear message' {
        $bare = Copy-Fixture 'metadata-roundtrip-source.jpg'; Remove-AllMetadata $bare
        { Restore-PhotoMetadataFromSidecar -Path $bare -SidecarPath $Sidecar -UtcOffset '+15:00' } | Should -Throw '*-14:00*+14:00*'
        { Restore-PhotoMetadataFromSidecar -Path $bare -SidecarPath $Sidecar -UtcOffset '+99:99' } | Should -Throw '*-14:00*+14:00*'
    }
}

Describe 'Compare-PhotoMetadata exactness' {
    BeforeAll {
        Mock -ModuleName PhotoMetadata Get-PhotoMetadata -ParameterFilter { $Path -eq 'a' } {
            [ordered]@{ 'ExifIFD:SerialNumber' = '123456789012'; 'Composite:GPSLongitude' = '168.3273'; 'ExifIFD:FNumber' = '1.0' }
        }
        Mock -ModuleName PhotoMetadata Get-PhotoMetadata -ParameterFilter { $Path -eq 'b' } {
            [ordered]@{ 'ExifIFD:SerialNumber' = '123456789013'; 'Composite:GPSLongitude' = '168.3274'; 'ExifIFD:FNumber' = '1.00001' }
        }
        $script:Rows = Compare-PhotoMetadata -OriginalPath 'a' -CopyPath 'b' -IncludeNoise
    }

    It 'compares whole numbers exactly' { ($Rows | Where-Object Tag -eq 'ExifIFD:SerialNumber').Status | Should -Be 'Changed' }
    It 'reports a GPS shift of about 11 m as changed' { ($Rows | Where-Object Tag -eq 'Composite:GPSLongitude').Status | Should -Be 'Changed' }
    It 'reports a change of ten parts per million as changed' { ($Rows | Where-Object Tag -eq 'ExifIFD:FNumber').Status | Should -Be 'Changed' }
}

Describe 'Compare-PhotoMetadata embedded images' -Skip:(-not $HasExifTool) {
    It 'leaves an embedded second image (MPF) out unless pixel tags are asked for' {
        Mock -ModuleName PhotoMetadata Get-PhotoMetadata -ParameterFilter { $Path -eq 'o' } { [ordered]@{ 'MPImage2:MPImageLength' = '10'; 'MPF0:NumberOfImages' = '2'; 'XMP-hdrgm:Version' = '1.0' } }
        Mock -ModuleName PhotoMetadata Get-PhotoMetadata -ParameterFilter { $Path -eq 'c' } { [ordered]@{ 'MPImage2:MPImageLength' = '20' } }
        Compare-PhotoMetadata -OriginalPath 'o' -CopyPath 'c' | Should -BeNullOrEmpty
        (Compare-PhotoMetadata -OriginalPath 'o' -CopyPath 'c' -IncludePixelTags).Count | Should -Be 3
    }
}

Describe 'Restore-PhotoMetadataFromSidecar with an odd date format' -Skip:(-not $HasExifTool) {
    It 'refuses to replace a readable date in another format, and does with -Force (<_>)' -ForEach @('2026-11-21 10:00:00', '2026:11:21') {
        $sidecarPath = Join-Path $Fixtures 'metadata-roundtrip-source.jpg.supplemental-metadata.json'
        $photo = Copy-Fixture 'metadata-roundtrip-source.jpg'
        Invoke-TestExifTool @('-overwrite_original', '-n', "-DateTimeOriginal=$_", $photo)
        (Get-PhotoMetadata -Path $photo)['ExifIFD:DateTimeOriginal'] | Should -Be $_ -Because 'the test must start from that format'
        $hash = (Get-FileHash -LiteralPath $photo).Hash

        { Restore-PhotoMetadataFromSidecar -Path $photo -SidecarPath $sidecarPath } | Should -Throw '*date taken*'
        (Get-FileHash -LiteralPath $photo).Hash | Should -Be $hash

        (Restore-PhotoMetadataFromSidecar -Path $photo -SidecarPath $sidecarPath -Force).DateTaken | Should -Be 'Overwritten'
    }
}

Describe 'Restore-PhotoMetadata clears editor blocks' -Skip:(-not $HasExifTool) {
    It 'removes an editor''s Ducky block from the copy' {
        $edited = Copy-Fixture 'google-crop-save-copy.jpg'
        Invoke-TestExifTool @('-overwrite_original', '-Ducky:Quality=80', $edited)
        (Get-PhotoMetadata -Path $edited).Contains('Ducky:Quality') | Should -BeTrue -Because 'the test must start with a Ducky block'

        Restore-PhotoMetadata -OriginalPath $Source -Path $edited | Out-Null

        (Get-PhotoMetadata -Path $edited).Contains('Ducky:Quality') | Should -BeFalse
    }
}

Describe 'Restore-PhotoMetadata and Content Credentials (C2PA)' -Skip:(-not $HasExifTool) {
    BeforeAll {
        $script:AiSource = 'http://cv.iptc.org/newscodes/digitalsourcetype/compositeWithTrainedAlgorithmicMedia'
    }

    It 'removes the credential the restore would break, and records the AI edit and the editor in XMP' {
        $copy = Copy-Fixture 'google-crop-save-copy.jpg'
        Add-SyntheticC2pa $copy
        (Get-PhotoMetadata -Path $copy)['JUMBF:JUMDLabel'] | Should -Be 'c2pa' -Because 'the test must start with a credential'
        $pixels = Get-ImageDataHash $copy

        Restore-PhotoMetadata -OriginalPath $Source -Path $copy | Out-Null

        $after = Get-PhotoMetadata -Path $copy
        @($after.Keys) -like 'JUMBF:*' | Should -BeNullOrEmpty
        @($after.Keys) -like 'CBOR:*' | Should -BeNullOrEmpty
        $after['XMP-iptcExt:DigitalSourceType'] | Should -Be $AiSource
        $after['XMP-xmpMM:HistoryAction'] | Should -Be 'edited'
        $after['XMP-xmpMM:HistorySoftwareAgent'] | Should -Be 'Synthetic AI Editor'
        $after['XMP-xmpMM:HistoryParameters'] | Should -BeLike '*Content Credential*removed*'
        foreach ($tag in $DateAndPlace) { $after[$tag] | Should -Be (Get-PhotoMetadata -Path $Source)[$tag] }
        Get-ImageDataHash $copy | Should -Be $pixels
    }

    It 'reports only the AI-edit note as added, after the restore' {
        $copy = Copy-Fixture 'google-crop-save-copy.jpg'
        Add-SyntheticC2pa $copy
        $restored = Restore-PhotoMetadata -OriginalPath $Source -Path $copy

        $rows = Compare-PhotoMetadata -OriginalPath $Source -CopyPath $restored | Where-Object Status -ne 'Kept'
        $rows | Where-Object Status -ne 'Added' | Should -BeNullOrEmpty
        ($rows.Tag | Sort-Object) -join ',' | Should -Be (@('XMP-iptcExt:DigitalSourceType', 'XMP-xmpMM:HistoryAction',
            'XMP-xmpMM:HistoryParameters', 'XMP-xmpMM:HistorySoftwareAgent') -join ',')
    }

    It 'records the edit without a source type when the credential gives none' {
        $copy = Copy-Fixture 'google-crop-save-copy.jpg'
        Add-SyntheticC2pa $copy -Generator 'Plain Editor' -SourceType ''

        Restore-PhotoMetadata -OriginalPath $Source -Path $copy | Out-Null

        $after = Get-PhotoMetadata -Path $copy
        @($after.Keys) -like 'JUMBF:*' | Should -BeNullOrEmpty
        $after.Contains('XMP-iptcExt:DigitalSourceType') | Should -BeFalse
        $after['XMP-xmpMM:HistorySoftwareAgent'] | Should -Be 'Plain Editor'
    }

    It 'keeps an editor name with commas and braces whole' {
        $copy = Copy-Fixture 'google-crop-save-copy.jpg'
        Add-SyntheticC2pa $copy -Generator 'Editor, Inc. {beta}=[2]|x'

        Restore-PhotoMetadata -OriginalPath $Source -Path $copy | Out-Null

        (Get-PhotoMetadata -Path $copy)['XMP-xmpMM:HistorySoftwareAgent'] | Should -Be 'Editor, Inc. {beta}=[2]|x'
    }

    It 'records the AI source type and the active editor when there are several actions and manifests' {
        $copy = Copy-Fixture 'google-crop-save-copy.jpg'
        $capture = 'http://cv.iptc.org/newscodes/digitalsourcetype/digitalCapture'
        Add-SyntheticC2pa $copy -Manifests @(
            @{ Generator = 'Camera App'; SourceTypes = @($capture) },
            @{ Generator = 'Editor App'; SourceTypes = @($capture, $AiSource, '') })

        Restore-PhotoMetadata -OriginalPath $Source -Path $copy | Out-Null

        $after = Get-PhotoMetadata -Path $copy
        $after['XMP-iptcExt:DigitalSourceType'] | Should -Be $AiSource
        $after['XMP-xmpMM:HistorySoftwareAgent'] | Should -Be 'Editor App'
    }

    It 'names an unknown editor when the claim gives none' {
        $copy = Copy-Fixture 'google-crop-save-copy.jpg'
        Add-SyntheticC2pa $copy -Manifests @(@{ Generator = $null; SourceTypes = @($AiSource) })

        Restore-PhotoMetadata -OriginalPath $Source -Path $copy | Out-Null

        (Get-PhotoMetadata -Path $copy)['XMP-xmpMM:HistorySoftwareAgent'] | Should -Be 'unknown editor'
    }

    It 'treats line breaks in the credential as text, never as more ExifTool arguments' {
        $other = Copy-Fixture 'google-crop-in-place.jpg'
        $otherHash = (Get-FileHash -LiteralPath $other).Hash
        $copy = Copy-Fixture 'google-crop-save-copy.jpg'
        Add-SyntheticC2pa $copy -Generator "Editor`n-Comment=INJECTED" -SourceType "$AiSource`r`n$other"

        Restore-PhotoMetadata -OriginalPath $Source -Path $copy | Out-Null

        $after = Get-PhotoMetadata -Path $copy
        $after['File:Comment'] | Should -Be (Get-PhotoMetadata -Path $Source)['File:Comment']
        $after['File:Comment'] | Should -Not -Be 'INJECTED'
        $after['XMP-xmpMM:HistorySoftwareAgent'] | Should -BeLike 'Editor?-Comment=INJECTED'
        (Get-FileHash -LiteralPath $other).Hash | Should -Be $otherHash
    }

    It 'keeps the AI-edit note when the restore runs again on a restored copy' {
        $copy = Copy-Fixture 'google-crop-save-copy.jpg'
        Add-SyntheticC2pa $copy
        Restore-PhotoMetadata -OriginalPath $Source -Path $copy | Out-Null

        Restore-PhotoMetadata -OriginalPath $Source -Path $copy | Out-Null

        $after = Get-PhotoMetadata -Path $copy
        $after['XMP-iptcExt:DigitalSourceType'] | Should -Be $AiSource
        $after['XMP-xmpMM:HistoryAction'] | Should -Be 'edited'
        $after['XMP-xmpMM:HistorySoftwareAgent'] | Should -Be 'Synthetic AI Editor'
    }

    It 'adds no note to a copy that has no credential' {
        $copy = Copy-Fixture 'google-crop-save-copy.jpg'

        Restore-PhotoMetadata -OriginalPath $Source -Path $copy | Out-Null

        $after = Get-PhotoMetadata -Path $copy
        $after.Contains('XMP-iptcExt:DigitalSourceType') | Should -BeFalse
        @($after.Keys) -like 'XMP-xmpMM:History*' | Should -BeNullOrEmpty
    }

    It 'keeps the original''s own edit history and adds the new edit after it' {
        $original = Copy-Fixture 'metadata-roundtrip-source.jpg'
        Invoke-TestExifTool @('-overwrite_original', '-XMP-xmpMM:History={action=saved,softwareAgent=Earlier App}', $original)
        $copy = Copy-Fixture 'google-crop-save-copy.jpg'
        Add-SyntheticC2pa $copy

        Restore-PhotoMetadata -OriginalPath $original -Path $copy | Out-Null

        $after = Get-PhotoMetadata -Path $copy
        $after['XMP-xmpMM:HistoryAction'] | Should -Be 'saved, edited'
        $after['XMP-xmpMM:HistorySoftwareAgent'] | Should -Be 'Earlier App, Synthetic AI Editor'
    }
}

Describe 'Restore-PhotoMetadataFromSidecar and Content Credentials (C2PA)' -Skip:(-not $HasExifTool) {
    BeforeAll {
        $script:SidecarPath = Join-Path $Fixtures 'metadata-roundtrip-source.jpg.supplemental-metadata.json'
    }

    It 'removes the credential and records the AI edit when it writes into the file' {
        $copy = Copy-Fixture 'google-crop-save-copy.jpg'
        Invoke-TestExifTool @('-overwrite_original', '-GPS:all=', $copy)
        Add-SyntheticC2pa $copy

        (Restore-PhotoMetadataFromSidecar -Path $copy -SidecarPath $SidecarPath).Location | Should -Be 'Written'

        $after = Get-PhotoMetadata -Path $copy
        @($after.Keys) -like 'JUMBF:*' | Should -BeNullOrEmpty
        $after['XMP-iptcExt:DigitalSourceType'] | Should -BeLike '*compositeWithTrainedAlgorithmicMedia'
        $after['XMP-xmpMM:HistorySoftwareAgent'] | Should -Be 'Synthetic AI Editor'
    }

    It 'keeps the photo''s own edit history and adds the new edit after it' {
        $copy = Copy-Fixture 'google-crop-save-copy.jpg'
        Invoke-TestExifTool @('-overwrite_original', '-GPS:all=', '-XMP-xmpMM:History={action=saved,softwareAgent=Earlier App}', $copy)
        Add-SyntheticC2pa $copy

        Restore-PhotoMetadataFromSidecar -Path $copy -SidecarPath $SidecarPath | Out-Null

        (Get-PhotoMetadata -Path $copy)['XMP-xmpMM:HistoryAction'] | Should -Be 'saved, edited'
    }

    It 'leaves the file, and its still-valid credential, alone when nothing needs writing' {
        $copy = Copy-Fixture 'google-crop-save-copy.jpg'
        Add-SyntheticC2pa $copy
        $hash = (Get-FileHash -LiteralPath $copy).Hash

        $result = Restore-PhotoMetadataFromSidecar -Path $copy -SidecarPath $SidecarPath

        $result.DateTaken | Should -Be 'Matches'
        $result.Location | Should -Be 'Matches'
        (Get-FileHash -LiteralPath $copy).Hash | Should -Be $hash
    }
}
