#Requires -Version 7.4
# Packing and publishing the PowerShell modules Multiplex builds (#470): every services/<Service>/src/*.PowerShell
# project that ships a module manifest. Publish-MultiplexPSModules.ps1 uses these; psmodule-packages.yml runs it on
# main to publish to GitHub Packages, and ci.yml runs it on every pull request to pack without publishing.
# Multiplex.PSModules.Tests.ps1 tests them.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Paths outside a service whose change can change every module: the shared sources, the build settings, and the
# packing itself.
$script:SharedPrefixes = @('src/', 'scripts/Multiplex.PSModules.psm1', 'scripts/Publish-MultiplexPSModules.ps1',
    '.github/workflows/psmodule-packages.yml', 'global.json', 'Directory.Build.props', 'Directory.Build.targets',
    'Directory.Packages.props', 'NuGet.config', 'nuget.config')

function Get-MultiplexPSModule {
    <# The modules under -Root: one per services/<Service>/src/<Project>.PowerShell folder holding a .psd1. #>
    [CmdletBinding()] [OutputType([pscustomobject])]
    param([Parameter(Mandatory)] [string] $Root)
    $services = Join-Path $Root 'services'
    if (-not (Test-Path -LiteralPath $services -PathType Container)) { return }
    foreach ($folder in Get-ChildItem -Path (Join-Path $services '*/src/*.PowerShell') -Directory | Sort-Object FullName) {
        $manifest = @(Get-ChildItem -LiteralPath $folder.FullName -Filter '*.psd1' -File)
        $project = @(Get-ChildItem -LiteralPath $folder.FullName -Filter '*.csproj' -File)
        if ($manifest.Count -ne 1 -or $project.Count -ne 1) { continue }
        [pscustomobject]@{
            Name     = $manifest[0].BaseName
            Service  = $folder.Parent.Parent.Name
            Project  = $project[0].FullName
            Manifest = $manifest[0].FullName
        }
    }
}

function Test-MultiplexPSModuleChanged {
    <# Whether a change to -ChangedPath (paths relative to the repository root) can change -Service's module. #>
    [CmdletBinding()] [OutputType([bool])]
    param([Parameter(Mandatory)] [string] $Service, [AllowEmptyCollection()] [string[]] $ChangedPath = @())
    $own = "services/$Service/src/"
    foreach ($path in $ChangedPath) {
        $p = ($path -replace '\\', '/') -replace '^(\./)+', ''
        if ($p.StartsWith($own, [StringComparison]::OrdinalIgnoreCase)) { return $true }
        foreach ($shared in $script:SharedPrefixes) {
            if ($shared.EndsWith('/')) {
                if ($p.StartsWith($shared, [StringComparison]::OrdinalIgnoreCase)) { return $true }
            }
            elseif ($p -ieq $shared) { return $true }
        }
    }
    return $false
}

function Get-MultiplexPSModuleVersion {
    <# The version a build publishes: the manifest's major.minor, then the build number (hosting-package.yml's rule). #>
    [CmdletBinding()] [OutputType([version])]
    param([Parameter(Mandatory)] [version] $ManifestVersion, [Parameter(Mandatory)] [ValidateRange(0, [int]::MaxValue)] [int] $BuildNumber)
    return [version]::new($ManifestVersion.Major, $ManifestVersion.Minor, $BuildNumber)
}

function Set-NupkgRepository {
    <# Writes <repository type="git" url="-Url"/> into the .nuspec of the package at -Path, replacing any there.
       GitHub Packages links a package to the repository it names, so the repository's workflows may update it. #>
    [CmdletBinding(SupportsShouldProcess)]
    param([Parameter(Mandatory)] [string] $Path, [Parameter(Mandatory)] [string] $Url)
    Add-Type -AssemblyName System.IO.Compression
    $full = (Resolve-Path -LiteralPath $Path).ProviderPath
    if (-not $PSCmdlet.ShouldProcess($full, "Set the repository to $Url")) { return }
    $zip = [System.IO.Compression.ZipFile]::Open($full, [System.IO.Compression.ZipArchiveMode]::Update)
    try {
        $entry = @($zip.Entries | Where-Object { $_.FullName -notmatch '/' -and $_.Name -like '*.nuspec' })
        if ($entry.Count -ne 1) { throw "'$full' holds $($entry.Count) .nuspec files at its root; a package holds one." }
        $reader = [System.IO.StreamReader]::new($entry[0].Open())
        try { $xml = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }

        $ns = $xml.DocumentElement.NamespaceURI
        $metadata = $xml.DocumentElement.ChildNodes | Where-Object LocalName -eq 'metadata' | Select-Object -First 1
        if (-not $metadata) { throw "'$full' has a .nuspec without <metadata>." }
        foreach ($old in @($metadata.ChildNodes | Where-Object LocalName -eq 'repository')) { [void]$metadata.RemoveChild($old) }
        $repository = $xml.CreateElement('repository', $ns)
        $repository.SetAttribute('type', 'git')
        $repository.SetAttribute('url', $Url)
        [void]$metadata.AppendChild($repository)

        $name = $entry[0].FullName
        $entry[0].Delete()
        $writer = [System.IO.StreamWriter]::new($zip.CreateEntry($name).Open(), [System.Text.UTF8Encoding]::new($false))
        try { $xml.Save($writer) } finally { $writer.Dispose() }
    }
    finally { $zip.Dispose() }
}

Export-ModuleMember -Function Get-MultiplexPSModule, Test-MultiplexPSModuleChanged, Get-MultiplexPSModuleVersion, Set-NupkgRepository
