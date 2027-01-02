#Requires -Version 7.2
<#
.SYNOPSIS
The hourly secrets job (#567): keeps the server's own secrets in ~/multiplex the same as in the owner's Bitwarden.

.DESCRIPTION
multiplex-secrets.timer runs this on the Linux host every hour. It never prompts. Without ~/multiplex/jobs/secrets-sync.json
it does nothing. It ends 0 when everything worked and 1 otherwise, with the reason in the log:
  journalctl --user -u multiplex-secrets
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'MultiplexJobs.psm1') -Force

try {
    if (Invoke-SecretsSyncJob) { exit 0 }
}
catch {
    Write-Host "FAILED: $($_.Exception.Message)"
}
exit 1
