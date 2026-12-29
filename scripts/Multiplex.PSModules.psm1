#Requires -Version 7.4
# Packing and publishing the PowerShell modules Multiplex builds (#470): every services/<Service>/src/*.PowerShell
# project that ships a module manifest. Publish-MultiplexPSModules.ps1 uses these; psmodule-packages.yml runs it on
# main to publish to GitHub Packages, and ci.yml runs it on every pull request to pack without publishing.
# Multiplex.PSModules.Tests.ps1 tests them.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Paths outside a service whose change can change every module: the repository's build settings and the packing.
# Of src/, only the projects modules reference: the shared module helpers and the client-side site plumbing (#473),
# not the app or its packages; and services/Google/src/, the shared Google sign-in code the Google Maps module builds on.
$script:SharedPrefixes = @('src/Multiplex.PowerShell/', 'src/Multiplex.Core/', 'services/Google/src/', 'scripts/Multiplex.PSModules.psm1', 'scripts/Publish-MultiplexPSModules.ps1',
    '.github/workflows/psmodule-packages.yml', 'global.json', 'Directory.Build.props', 'Directory.Build.targets',
    'Directory.Packages.props', 'NuGet.config', 'nuget.config')

# A service's own files, beside its src/ folder, that change how its module builds.
$script:ServiceBuildFiles = @('Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props', 'global.json')

function Get-MultiplexPSModule {
    <#
    .SYNOPSIS
        The modules under -Root: one per services/<Service>/src/<Project>.PowerShell folder with one .psd1 and one .csproj.
    #>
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
    <#
    .SYNOPSIS
        Whether a change to -ChangedPath (paths relative to the repository root) can change -Service's module.
    #>
    [CmdletBinding()] [OutputType([bool])]
    param([Parameter(Mandatory)] [string] $Service, [AllowEmptyCollection()] [string[]] $ChangedPath = @())
    # Per service, not per project: a change to a service's MCP project publishes its module too, which is safe.
    $own = "services/$Service/"
    foreach ($path in $ChangedPath) {
        $p = ($path -replace '\\', '/') -replace '^(\./)+', ''
        if ($p.StartsWith("${own}src/", [StringComparison]::OrdinalIgnoreCase)) { return $true }
        foreach ($file in $script:ServiceBuildFiles) { if ($p -ieq "$own$file") { return $true } }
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
    <#
    .SYNOPSIS
        The version a build publishes: the manifest's major.minor, then the build number (hosting-package.yml's rule).
    #>
    [CmdletBinding()] [OutputType([version])]
    param([Parameter(Mandatory)] [version] $ManifestVersion, [Parameter(Mandatory)] [ValidateRange(0, [int]::MaxValue)] [int] $BuildNumber)
    return [version]::new($ManifestVersion.Major, $ManifestVersion.Minor, $BuildNumber)
}

function Set-MultiplexPSModuleVersion {
    <#
    .SYNOPSIS
        The manifest text -Manifest with its ModuleVersion = '...' line set to -Version; every other line kept.
    #>
    [CmdletBinding()] [OutputType([string])]
    param([Parameter(Mandatory)] [string] $Manifest, [Parameter(Mandatory)] [version] $Version)
    $pattern = [regex]::new("(?m)^(\s*ModuleVersion\s*=\s*)(['""])[^'""]*\2", 'None', [timespan]::FromSeconds(1))
    $found = $pattern.Matches($Manifest).Count
    if ($found -ne 1) { throw "The manifest has $found ModuleVersion = '...' lines; it needs exactly one to stamp." }
    return $pattern.Replace($Manifest, { param($m) "$($m.Groups[1].Value)'$Version'" })
}

function Set-NupkgRepository {
    <#
    .SYNOPSIS
        Writes <repository type="git" url="-Url"/> into the .nuspec of the package at -Path, replacing any there.
    .DESCRIPTION
        GitHub Packages links a package to the repository it names, so the repository's workflows may update it.
    #>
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

Export-ModuleMember -Function Get-MultiplexPSModule, Test-MultiplexPSModuleChanged, Get-MultiplexPSModuleVersion,
    Set-MultiplexPSModuleVersion, Set-NupkgRepository
