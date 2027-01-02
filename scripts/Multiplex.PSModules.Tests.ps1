#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0' }
# Tests for packing and publishing the PowerShell modules (#470): Multiplex.PSModules.psm1, and the manifests of
# the modules this repository ships.
BeforeDiscovery {
    # The modules this repository ships, for the tests that run once per module.
    Import-Module (Join-Path $PSScriptRoot 'Multiplex.PSModules.psm1') -Force
    $shipped = @(Get-MultiplexPSModule -Root (Split-Path -Parent $PSScriptRoot) | ForEach-Object { @{ Name = $_.Name; Manifest = $_.Manifest } })
}

BeforeAll {
    Import-Module (Join-Path $PSScriptRoot 'Multiplex.PSModules.psm1') -Force
    $script:RepoRoot = Split-Path -Parent $PSScriptRoot

    # A services/<Service>/src/<Name>.PowerShell folder, as the repository lays one out.
    function New-ModuleFolder([string] $Root, [string] $Service, [string] $Name, [switch] $NoManifest, [switch] $NoProject) {
        $folder = New-Item -ItemType Directory -Force -Path (Join-Path $Root "services/$Service/src/$Name.PowerShell")
        if (-not $NoManifest) { Set-Content -LiteralPath (Join-Path $folder "$Name.psd1") -Value '@{}' }
        if (-not $NoProject) { Set-Content -LiteralPath (Join-Path $folder "$Name.PowerShell.csproj") -Value '<Project />' }
        $folder.FullName
    }

    # A package as Compress-PSResource writes one: a .nuspec at the root, beside the module's files.
    function New-Package([string] $Path, [string] $Metadata = '<id>Fake</id><version>0.1.7</version>') {
        Add-Type -AssemblyName System.IO.Compression
        $zip = [System.IO.Compression.ZipFile]::Open($Path, [System.IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($entry in @(
                    @{ Name = 'Fake.nuspec'; Text = "<?xml version=`"1.0`" encoding=`"utf-8`"?><package xmlns=`"http://schemas.microsoft.com/packaging/2011/08/nuspec.xsd`"><metadata>$Metadata</metadata></package>" },
                    @{ Name = 'Fake.psd1'; Text = '@{}' })) {
                $writer = [System.IO.StreamWriter]::new($zip.CreateEntry($entry.Name).Open())
                try { $writer.Write($entry.Text) } finally { $writer.Dispose() }
            }
        }
        finally { $zip.Dispose() }
        $Path
    }

    function Read-Nuspec([string] $Path) {
        Add-Type -AssemblyName System.IO.Compression
        $zip = [System.IO.Compression.ZipFile]::OpenRead($Path)
        try {
            $entry = $zip.Entries | Where-Object Name -like '*.nuspec'
            $reader = [System.IO.StreamReader]::new($entry.Open())
            try { [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
        }
        finally { $zip.Dispose() }
    }
}

Describe 'Get-MultiplexPSModule' {
    It 'finds each service module with its manifest and project' {
        $root = Join-Path $TestDrive 'repo1'
        New-ModuleFolder $root 'Delta' 'Delta' | Out-Null
        New-ModuleFolder $root 'TripIt' 'TripIt' | Out-Null
        $found = @(Get-MultiplexPSModule -Root $root)
        $found.Name | Should -Be @('Delta', 'TripIt')
        $found[0].Service | Should -Be 'Delta'
        $found[0].Manifest | Should -BeLike '*Delta.PowerShell*Delta.psd1'
        $found[0].Project | Should -BeLike '*Delta.PowerShell.csproj'
    }

    It 'skips a .PowerShell folder without a manifest or without a project' {
        $root = Join-Path $TestDrive 'repo2'
        New-ModuleFolder $root 'One' 'One' -NoManifest | Out-Null
        New-ModuleFolder $root 'Two' 'Two' -NoProject | Out-Null
        @(Get-MultiplexPSModule -Root $root) | Should -BeNullOrEmpty
    }

    It 'finds the modules this repository ships' {
        (Get-MultiplexPSModule -Root $script:RepoRoot).Name | Should -Be @('Amazon', 'Delta', 'GoogleFlights', 'GoogleMaps', 'GoogleRecorder', 'Grammarly', 'Pushover', 'Trakt', 'TripIt', 'WhatsApp')
    }
}

Describe 'Test-MultiplexPSModuleChanged' {
    It 'is true for a change to the service''s own sources' {
        Test-MultiplexPSModuleChanged -Service 'Delta' -ChangedPath 'services/Delta/src/Delta/DeltaClient.cs' | Should -BeTrue
    }

    It 'is true for a change to the service''s build settings' -ForEach @(
        @{ Path = 'services/Delta/Directory.Build.props' }
        @{ Path = 'services/Delta/Directory.Build.targets' }
        @{ Path = 'services/Delta/Directory.Packages.props' }
        @{ Path = 'services/Delta/global.json' }
    ) {
        Test-MultiplexPSModuleChanged -Service 'Delta' -ChangedPath $Path | Should -BeTrue
    }

    It 'is true for a change to the repository''s build settings or the packing' -ForEach @(
        @{ Path = 'Directory.Packages.props' }
        @{ Path = 'global.json' }
        @{ Path = '.github/workflows/psmodule-packages.yml' }
        @{ Path = './scripts/Multiplex.PSModules.psm1' }
        @{ Path = 'scripts\Publish-MultiplexPSModules.ps1' }
        @{ Path = 'src/Multiplex.PowerShell/MamlHelp.cs' }
        @{ Path = 'src/Multiplex.Core/SiteGate.cs' }
        @{ Path = 'services/Google/src/Google.Web/GoogleSignIn.cs' }
    ) {
        Test-MultiplexPSModuleChanged -Service 'Delta' -ChangedPath $Path | Should -BeTrue
    }

    It 'is false for a change to another service, a service''s tests, or the docs' -ForEach @(
        @{ Path = 'src/Multiplex.Web/Program.cs' }
        @{ Path = 'src/Multiplex.Hosting/SiteAccount.cs' }
        @{ Path = 'services/TripIt/src/TripIt/TripItClient.cs' }
        @{ Path = 'services/TripIt/Directory.Build.props' }
        @{ Path = 'services/Delta/tests/Delta.Tests/DeltaTests.cs' }
        @{ Path = 'services/Delta/README.md' }
        @{ Path = 'docs/infographic/README.md' }
        @{ Path = 'scripts/Install-Multiplex.ps1' }
        @{ Path = '.github/workflows/ci.yml' }
    ) {
        Test-MultiplexPSModuleChanged -Service 'Delta' -ChangedPath $Path | Should -BeFalse
    }

    It 'does not take a service whose name starts another''s for it' {
        Test-MultiplexPSModuleChanged -Service 'Google' -ChangedPath 'services/GoogleFlights/src/GoogleFlights/Client.cs' | Should -BeFalse
    }

    It 'is false when nothing changed' {
        Test-MultiplexPSModuleChanged -Service 'Delta' -ChangedPath @() | Should -BeFalse
    }
}

Describe 'Get-MultiplexPSModuleVersion' {
    It 'keeps the manifest''s major.minor and takes the build number as the patch' {
        Get-MultiplexPSModuleVersion -ManifestVersion '0.4.0' -BuildNumber 123 | Should -Be ([version]'0.4.123')
    }

    It 'ignores the manifest''s own patch' {
        Get-MultiplexPSModuleVersion -ManifestVersion '1.2.9' -BuildNumber 5 | Should -Be ([version]'1.2.5')
    }
}

Describe 'Set-MultiplexPSModuleVersion' {
    It 'sets the ModuleVersion line and keeps the rest of the manifest' {
        $manifest = "@{`n    # The module.`n    RootModule    = 'Delta.dll'`n    ModuleVersion = '0.1.0'`n    VariablesToExport = @()`n}"
        $stamped = Set-MultiplexPSModuleVersion -Manifest $manifest -Version '0.1.42'
        $stamped | Should -Be ($manifest -replace "'0\.1\.0'", "'0.1.42'")
    }

    It 'refuses a manifest without a ModuleVersion line' {
        { Set-MultiplexPSModuleVersion -Manifest "@{ RootModule = 'x.dll' }" -Version '1.0.1' } | Should -Throw '*0 ModuleVersion*'
    }

    It 'stamps every shipped manifest' -ForEach $shipped {
        $stamped = Set-MultiplexPSModuleVersion -Manifest (Get-Content -Raw -LiteralPath $Manifest) -Version '9.8.7'
        $file = Join-Path $TestDrive "$Name.psd1"
        Set-Content -LiteralPath $file -Value $stamped
        (Import-PowerShellDataFile -LiteralPath $file).ModuleVersion | Should -Be '9.8.7'
    }
}

Describe 'Set-NupkgRepository' {
    It 'names the repository in the package''s .nuspec and keeps the rest' {
        $package = New-Package (Join-Path $TestDrive 'a.nupkg')
        Set-NupkgRepository -Path $package -Url 'https://github.com/IntelliTect-dev/Multiplex'
        $nuspec = Read-Nuspec $package
        $nuspec.package.metadata.repository.type | Should -Be 'git'
        $nuspec.package.metadata.repository.url | Should -Be 'https://github.com/IntelliTect-dev/Multiplex'
        $nuspec.package.metadata.id | Should -Be 'Fake'
        $nuspec.package.metadata.version | Should -Be '0.1.7'
        $nuspec.package.metadata.repository.NamespaceURI | Should -Be 'http://schemas.microsoft.com/packaging/2011/08/nuspec.xsd'
    }

    It 'replaces a repository the package already names' {
        $package = New-Package (Join-Path $TestDrive 'b.nupkg') '<id>Fake</id><version>0.1.7</version><repository type="git" url="https://example.com/old" />'
        Set-NupkgRepository -Path $package -Url 'https://github.com/IntelliTect-dev/Multiplex'
        $repositories = @((Read-Nuspec $package).package.metadata.repository)
        $repositories.Count | Should -Be 1
        $repositories[0].url | Should -Be 'https://github.com/IntelliTect-dev/Multiplex'
    }

    It 'leaves the module''s files in the package' {
        $package = New-Package (Join-Path $TestDrive 'c.nupkg')
        Set-NupkgRepository -Path $package -Url 'https://github.com/IntelliTect-dev/Multiplex'
        $zip = [System.IO.Compression.ZipFile]::OpenRead($package)
        try { $zip.Entries.FullName | Should -Contain 'Fake.psd1' } finally { $zip.Dispose() }
    }
}

Describe 'The module manifests' {
    # The modules target net10.0, which only PowerShell 7.6 (on .NET 10) can load: an older pwsh must refuse the
    # manifest with a clear message instead of failing to load the assembly.
    It '<Name> requires PowerShell 7.6 or later' -ForEach $shipped {
        [version](Import-PowerShellDataFile -LiteralPath $Manifest).PowerShellVersion | Should -BeGreaterOrEqual ([version]'7.6')
    }

    It '<Name> has a description and an author, which publishing needs' -ForEach $shipped {
        $data = Import-PowerShellDataFile -LiteralPath $Manifest
        $data.Description | Should -Not -BeNullOrEmpty
        $data.Author | Should -Not -BeNullOrEmpty
    }
}
