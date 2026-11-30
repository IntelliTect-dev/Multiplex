#Requires -Version 7.2
<#
.SYNOPSIS
Removes a Multiplex provider: an installed one, or a built-in one.

.DESCRIPTION
An installed provider (added with Add-MultiplexProvider.ps1) is named by its folder, and removing it deletes that
folder. A built-in provider (tripit, linkedin, amazon, google-flights) is named by its service's slug; removing it
records the name in providers.json in the providers folder, so it stays off across deploys until
`Add-MultiplexProvider.ps1 -Name <name>` adds it back.

As with adding, the server checks the result before anything changes, and restarts only once it has passed.
A person connected to a removed service gets "not found" from its address until it is added back.

.PARAMETER Name
The provider: an installed provider's folder name, or a built-in service's slug.

.PARAMETER Target
The Linux server's SSH destination, as for Deploy-MultiplexLinux.ps1. Without it, this PC's install.

.EXAMPLE
./scripts/Remove-MultiplexProvider.ps1 -Name polarsteps -Target me@192.168.1.20
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]*$')] [string] $Name,
    [string] $Target)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'Multiplex.Providers.psm1') -Force

$report = Invoke-MultiplexProviderCommand -Action Remove -Name $Name -Target $Target
Write-Host $report
Write-Host "Removed '$Name'; the server restarted without it."
