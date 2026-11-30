#Requires -Version 7.2
<#
.SYNOPSIS
Installs a Multiplex provider built in another repository, or adds back a built-in provider that was removed.

.DESCRIPTION
Every service Multiplex hosts comes from a provider (#186). The built-in ones (TripIt, LinkedIn, Amazon, Google
Flights) ship with Multiplex and are served by default. Others, such as Polarsteps, are built in their own
repository with `dotnet publish` and installed with this script.

An installed provider is copied to the providers folder beside the app, not into it, so a deploy keeps it:
~\.multiplex\providers on this PC, ~/multiplex/providers on the Linux server (-Target). The folder keeps its own
name, which is the provider's name for Remove-MultiplexProvider.ps1; installing a folder of the same name again
replaces it.

Nothing changes until the server has checked the result: it is staged beside the providers folder, the server
loads and checks every provider in it (--check-providers), and only then does it replace the folder in use and the
server restart. A provider that does not fit (a version of Multiplex.Hosting newer than the server's, a tool name
without its slug, and so on) is refused with the reason, and the running server is left as it was.

.PARAMETER Path
The provider's built output: the folder `dotnet publish` wrote, holding exactly one *.deps.json.

.PARAMETER Name
A built-in provider removed earlier with Remove-MultiplexProvider.ps1, to serve again.

.PARAMETER Target
The Linux server's SSH destination, as for Deploy-MultiplexLinux.ps1 (user@host or an SSH config alias). Without
it, the provider is installed on this PC (Install-Multiplex.ps1's install).

.EXAMPLE
./scripts/Add-MultiplexProvider.ps1 -Path ..\CodiwomplerSocialMedia\out\polarsteps -Target me@192.168.1.20

.EXAMPLE
./scripts/Add-MultiplexProvider.ps1 -Name amazon
#>
[CmdletBinding(DefaultParameterSetName = 'Path')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Path')] [string] $Path,
    [Parameter(Mandatory, ParameterSetName = 'Name')] [string] $Name,
    [string] $Target)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Multiplex.Providers.psm1') -Force

if ($PSCmdlet.ParameterSetName -eq 'Path') {
    $Path = (Resolve-Path -LiteralPath $Path).Path.TrimEnd('\', '/')
    if ($problem = Get-MultiplexProviderFolderProblem -Path $Path) { throw $problem }
    $Name = Split-Path -Leaf $Path
}

$report = Invoke-MultiplexProviderCommand -Action Add -Name $Name -Folder ($PSCmdlet.ParameterSetName -eq 'Path' ? $Path : '') -Target $Target
Write-Host $report
Write-Host ($PSCmdlet.ParameterSetName -eq 'Path' ? "Installed '$Name'; the server restarted with it." : "'$Name' is served again; the server restarted.")
