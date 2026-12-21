#Requires -Version 7.4
<#
.SYNOPSIS
    Packs the PowerShell modules Multiplex builds and, with -ApiKey, publishes them to GitHub Packages (#470).

.DESCRIPTION
    For each services/<Service>/src/*.PowerShell module (all of them, or only those -ChangedPath can change):

      1. dotnet publish the module's project into a staging folder named after the module;
      2. stamp the staged manifest's ModuleVersion with <major>.<minor>.<BuildNumber>;
      3. pack it with Compress-PSResource and name this repository in the package's .nuspec, so GitHub
         Packages links the package to it;
      4. with -ApiKey, push the package with dotnet nuget push --skip-duplicate, so a re-run of the same
         build changes nothing.

    psmodule-packages.yml runs it with -ApiKey on main; ci.yml runs it without, so a packing error shows on
    the pull request. It never prompts.

.PARAMETER BuildNumber
    The patch number of every version this run packs: the workflow's run number.

.PARAMETER ChangedPath
    Paths (relative to the repository root) changed since the last published commit. Omitted: every module.

.PARAMETER Configuration
    The dotnet configuration to publish. Defaults to Release.

.PARAMETER ApiKey
    A token that may write packages to -Source. Omitted: pack only.

.EXAMPLE
    ./scripts/Publish-MultiplexPSModules.ps1 -BuildNumber 1
    Packs every module into out/psmodules without publishing.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateRange(0, [int]::MaxValue)] [int] $BuildNumber,
    [string[]] $ChangedPath,
    [string] $Configuration = 'Release',
    [string] $ApiKey
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Multiplex.PSModules.psm1') -Force

$root = Split-Path -Parent $PSScriptRoot
$source = 'https://nuget.pkg.github.com/IntelliTect-dev/index.json'
$repositoryUrl = 'https://github.com/IntelliTect-dev/Multiplex'
$out = Join-Path $root 'out/psmodules'
$staging = Join-Path $out 'staging'

$modules = @(Get-MultiplexPSModule -Root $root)
if ($modules.Count -eq 0) { throw "No PowerShell modules found under $(Join-Path $root 'services')." }
if ($PSBoundParameters.ContainsKey('ChangedPath')) {
    $modules = @($modules | Where-Object { Test-MultiplexPSModuleChanged -Service $_.Service -ChangedPath $ChangedPath })
}
if ($modules.Count -eq 0) { Write-Information 'No module changed; nothing to pack.' -InformationAction Continue; return }

if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
New-Item -ItemType Directory -Path $staging -Force | Out-Null

foreach ($module in $modules) {
    $folder = Join-Path $staging $module.Name
    Write-Information "== $($module.Name) ($($module.Service))" -InformationAction Continue
    dotnet publish $module.Project -c $Configuration -o $folder --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $($module.Name) (exit $LASTEXITCODE)." }

    $manifest = Join-Path $folder (Split-Path -Leaf $module.Manifest)
    if (-not (Test-Path -LiteralPath $manifest)) { throw "dotnet publish left no $(Split-Path -Leaf $manifest) in $folder; copy it to the output." }
    $version = Get-MultiplexPSModuleVersion -ManifestVersion (Import-PowerShellDataFile -LiteralPath $manifest).ModuleVersion -BuildNumber $BuildNumber
    # Only the ModuleVersion line changes, so the staged manifest keeps its comments and layout.
    $stamped = Set-MultiplexPSModuleVersion -Manifest (Get-Content -Raw -LiteralPath $manifest) -Version $version
    Set-Content -LiteralPath $manifest -Value $stamped -NoNewline -Encoding utf8

    Compress-PSResource -Path $folder -DestinationPath $out
    $package = Join-Path $out "$($module.Name).$version.nupkg"
    if (-not (Test-Path -LiteralPath $package)) { throw "Compress-PSResource left no $(Split-Path -Leaf $package) in $out." }
    Set-NupkgRepository -Path $package -Url $repositoryUrl
    Write-Information "Packed $(Split-Path -Leaf $package)" -InformationAction Continue

    if ($ApiKey) {
        dotnet nuget push $package --source $source --api-key $ApiKey --skip-duplicate
        if ($LASTEXITCODE -ne 0) { throw "dotnet nuget push failed for $($module.Name) (exit $LASTEXITCODE)." }
    }
}
