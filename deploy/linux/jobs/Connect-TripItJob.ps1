#Requires -Version 7.2
<#
.SYNOPSIS
Signs the hourly TripIt job (#396) in to this server's TripIt service, once.

.DESCRIPTION
The job calls the server's TripIt service the way Claude's connector does, with a token issued to you. This gets
the first one: it registers the job as a client, prints a sign-in link, and waits up to 10 minutes for your browser
to come back to http://127.0.0.1:8765 -- which reaches this server through the SSH tunnel you start it with. Then it
keeps the refresh token in ~/multiplex/jobs/tripit-job.json, readable by this account only, and checks it with a
read-only call. Run it again to sign the job in again; the old sign-in stays until it expires or you remove it.

Run it from your PC, so the link opens in your own browser:
  ssh -L 8765:127.0.0.1:8765 <user>@<server> pwsh -NoProfile -File ~/multiplex/jobs/Connect-TripItJob.ps1
It never prompts.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'MultiplexJobs.psm1') -Force

$port = 8765
$redirect = "http://127.0.0.1:$port/callback"
$envFile = Join-Path (Get-MultiplexJobRoot) 'multiplex.env'
if (-not (Test-Path -LiteralPath $envFile)) { throw "$envFile is missing: deploy Multiplex on this server first." }
$server = (Read-MultiplexEnvFile -Path $envFile).Multiplex__PublicBaseUrl
if (-not $server) { throw "$envFile has no Multiplex__PublicBaseUrl." }
$server = $server.TrimEnd('/')

$listener = [System.Net.HttpListener]::new()
$listener.Prefixes.Add("http://127.0.0.1:$port/")
try { $listener.Start() }
catch { throw "Port $port on this server is in use, so the sign-in cannot come back here: $($_.Exception.Message)" }

try {
    $signIn = New-TripItJobSignIn -Server $server -RedirectUri $redirect -ClientName "Multiplex jobs on $([Environment]::MachineName)"
    Write-Host @"
Open this link in the browser on the PC this SSH session came from, and sign in as the TripIt account the job acts for:

$($signIn.AuthorizeUrl)

Waiting up to 10 minutes for the browser to come back to http://127.0.0.1:$port (through this SSH tunnel).
It says every minute that it is still waiting. Press Ctrl+C to stop.
"@
    $code = Wait-TripItJobCallback -Listener $listener -State $signIn.State -Address "http://127.0.0.1:$port"
}
finally {
    $listener.Stop()
    $listener.Close()
}

Complete-TripItJobSignIn -SignIn $signIn -Code $code
$token = Get-TripItJobAccessToken
$found = Invoke-MultiplexMcpTool -Server $token.Server -Slug tripit -AccessToken $token.AccessToken -Tool 'tripit_find_misfiled_plans' | ConvertFrom-Json
Write-Host "Signed in. A read-only check works: $(@($found.misfiled).Count) misfiled plan(s) and $(@($found.skipped).Count) skipped right now. The hourly job uses this sign-in from its next run."
