#Requires -Version 7.2
<#
.SYNOPSIS
The hourly TripIt job (#396): moves every misfiled TripIt plan and tells the owner through Pushover.

.DESCRIPTION
multiplex-tripit-misfiled.timer runs this on the Linux host every hour. It never prompts. It ends 0 when the run
succeeded and every notification was sent, and 1 otherwise, with the reason in the log:
  journalctl --user -u multiplex-tripit-misfiled
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'MultiplexJobs.psm1') -Force

try {
    if (Invoke-TripItMisfiledJob) { exit 0 }
}
catch {
    Write-Host "FAILED: $($_.Exception.Message)"
}
exit 1
