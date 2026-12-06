#Requires -Version 7.2
<#
.SYNOPSIS
Makes a Linux server that runs Multiplex deploy every green build of main by itself (#328).

.DESCRIPTION
Run it once, from this PC, after Multiplex has been deployed there with Deploy-MultiplexLinux.ps1.

After every green ci run on a push to main, GitHub's deploy-image workflow builds the server image,
pushes it to ghcr.io/intellitect-dev/multiplex-server and attests where it was built. This installs
~/multiplex/auto-deploy.sh on the server and a systemd user timer that runs it every 5 minutes: it
verifies the newest image with cosign (built by this repository's deploy-image.yml on main) before
running anything from it, checks the installed providers with it, starts it, checks /healthz and
Chrome, and puts the previous image back if any of that fails. The server only reads from the
registry and Sigstore: nothing can reach into it, and nobody needs to approve a deploy.

Where lingering cannot be turned on for the SSH user, a crontab line runs the job instead.

The server needs Docker with the Compose (2.24 or newer) and buildx plugins, and cosign for the SSH
user (~/.local/bin/cosign is fine); this lists everything missing at once and changes nothing until
all of it is there. It never prompts: ssh runs in BatchMode.

Deploy-MultiplexLinux.ps1 stays the manual way to deploy, for example a branch: what it deploys runs
until the next image from main. The job's log: journalctl --user -u multiplex-auto-deploy on the
server. When ~/multiplex/notify-failure exists and is executable, a failed deploy calls it with a
one-line message (for example to send a phone notification).

Re-run this to update the job on the server; the job also updates itself from every image it deploys.

.PARAMETER Target
The server's SSH destination: user@host (for example me@192.168.1.20) or an alias from your SSH config.

.EXAMPLE
./scripts/Install-MultiplexAutoDeploy.ps1 -Target me@192.168.1.20
#>
[CmdletBinding()]
param([Parameter(Mandatory)] [string] $Target)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Multiplex.Linux.psm1') -Force

if (-not (Test-MultiplexSshTarget $Target)) { throw "'$Target' is not an SSH destination: give user@host or an SSH config alias." }
$sshOptions = @('-o', 'BatchMode=yes', '-o', 'ConnectTimeout=15', '-o', 'ServerAliveInterval=30')
$ssh = Get-MultiplexTool ssh

$probe = & $ssh @sshOptions $Target 'true' 2>&1
if ($LASTEXITCODE) {
    throw "Could not sign in to $Target with this PC's SSH key (ssh asks for nothing here): $($probe -join ' ')`nDeploy-MultiplexLinux.ps1 -Target $Target explains how to set up the key."
}

$remote = {
    param([string] $Script)
    $call = Get-MultiplexRemoteInvocation -Script $Script
    $output = $call.Input | & $ssh @sshOptions $Target $call.Command 2>&1
    [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = ($output | ForEach-Object { "$_" }) -join "`n" }
}

$result = Invoke-MultiplexAutoDeployInstall -Remote $remote
$log = if ($result.Mode -eq 'systemd') { 'journalctl --user -u multiplex-auto-deploy -f' } else { 'journalctl -t multiplex-auto-deploy -f' }
Write-Host @"
The auto-deploy is installed on $Target ($($result.Mode)): every 5 minutes it runs the newest attested
image from main. $(if ($result.Mode -eq 'systemd') { 'A first run has started.' } else { 'The first run starts within 5 minutes.' }) To follow it, on the server:
  $log
"@
