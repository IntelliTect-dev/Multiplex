#Requires -Version 7.2
# Adding and removing Multiplex providers (#186), on this PC or on the Linux server. A provider is a folder of
# built output (dotnet publish) that Multiplex loads at startup; the installed ones live in a providers folder
# beside the app, not in it, so a deploy keeps them. A built-in provider is removed by recording its name in that
# folder's providers.json. Every change is checked by the server itself (--check-providers) on a copy of the
# folder before it replaces the folder in use, so the running server is never left with a provider it refuses.
# Add-MultiplexProvider.ps1 and Remove-MultiplexProvider.ps1 use these; Multiplex.Providers.Tests.ps1 tests them.
Set-StrictMode -Version Latest
# A failed move or copy must stop the change, wherever the caller's preference is (a script run with & keeps its own).
$ErrorActionPreference = 'Stop'

$script:SettingsFile = 'providers.json'
$script:RemoteRoot = 'multiplex'

function Get-MultiplexProviderFolderProblem {
    <# Why -Path is not a built provider folder (exactly one *.deps.json, its assembly beside it), or nothing. #>
    [CmdletBinding()] [OutputType([string])]
    param([Parameter(Mandatory)] [string] $Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { return "'$Path' is not a folder." }
    $name = Split-Path -Leaf $Path
    if ($name -eq $script:SettingsFile) { return "'$name' is the file that records removed built-in providers; give the folder another name." }
    if ($name -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]*$') {
        return "'$name' cannot name a provider folder: use letters, digits, '.', '_' and '-', starting with a letter or digit."
    }
    $deps = @(Get-ChildItem -LiteralPath $Path -Filter '*.deps.json' -File)
    if ($deps.Count -eq 0) { return "'$Path' has no *.deps.json: give the folder dotnet publish wrote for the provider." }
    if ($deps.Count -gt 1) { return "'$Path' has $($deps.Count) *.deps.json files ($(($deps.Name | Sort-Object) -join ', ')); a provider folder holds one built provider." }
    $assembly = $deps[0].Name -replace '\.deps\.json$', '.dll'
    if (-not (Test-Path -LiteralPath (Join-Path $Path $assembly))) { return "'$Path' has $($deps[0].Name) but no $assembly beside it." }
}

function Set-MultiplexProviderRemoved {
    <# providers.json with -Name added to (or taken out of) its list of removed built-in providers. #>
    [CmdletBinding()] [OutputType([string])]
    param([AllowEmptyString()] [string] $Json, [Parameter(Mandatory)] [string] $Name, [Parameter(Mandatory)] [bool] $Removed)
    $current = if ($Json.Trim()) { @((ConvertFrom-Json $Json -AsHashtable)['Disabled'] ?? @()) } else { @() }
    $list = @($current | Where-Object { $_ -ne $Name })
    if ($Removed) { $list += $Name }
    return (ConvertTo-Json @{ Disabled = @($list | Sort-Object -Unique) } -Depth 3)
}

function Test-MultiplexProviderReport {
    <#
    Whether --check-providers' report shows -Name as -Expect: Installed (an installed provider's folder), BuiltIn (a
    built-in provider served), Removed (a built-in provider removed) or Absent (no installed provider of that name).
    #>
    [CmdletBinding()] [OutputType([bool])]
    param(
        [Parameter(Mandatory)] [AllowEmptyString()] [string] $Report,
        [Parameter(Mandatory)] [string] $Name,
        [Parameter(Mandatory)] [ValidateSet('Installed', 'BuiltIn', 'Removed', 'Absent')] [string] $Expect)
    $lines = @($Report -split "`r?`n" | ForEach-Object { $_.Trim() })
    $installed = [bool]($lines | Where-Object { $_.StartsWith("installed '$Name':", [StringComparison]::Ordinal) })
    switch ($Expect) {
        'Installed' { return $installed }
        'Absent' { return -not $installed }
        'Removed' { return [bool]($lines | Where-Object { $_ -ceq "removed: $Name" }) }
        'BuiltIn' {
            return [bool]($lines | Where-Object { $_.StartsWith('built in: ', [StringComparison]::Ordinal) } |
                Where-Object { $_.Substring('built in: '.Length) -split ', ' | Where-Object { $_ -ceq $Name } })
        }
    }
}

function Get-MultiplexProviderReportProblem {
    # What to say when the server accepted the change but its report does not show it.
    param([string] $Name, [string] $Expect)
    switch ($Expect) {
        'Installed' { "The server did not load '$Name' from the new folder." }
        'Absent' { "The server still loads a provider named '$Name'." }
        'Removed' { "Multiplex has no built-in provider named '$Name' to remove, and no installed one." }
        'BuiltIn' { "Multiplex has no built-in provider named '$Name' to add back." }
    }
}

function Invoke-MultiplexProviderCheck {
    <#
    Runs the server in -App (a published Multiplex.Web) with --check-providers against -ProvidersDir: it loads and
    checks every provider and exits without serving. Returns @{ ExitCode; Output }.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)] [string] $App, [Parameter(Mandatory)] [string] $ProvidersDir)
    $saved = @{}
    $settings = @{
        Multiplex__Providers__Path = $ProvidersDir
        Multiplex__DataPath = Join-Path ([IO.Path]::GetTempPath()) "multiplex-check-$([guid]::NewGuid().ToString('N'))"
    }
    foreach ($key in $settings.Keys) { $saved[$key] = [Environment]::GetEnvironmentVariable($key); [Environment]::SetEnvironmentVariable($key, $settings[$key]) }
    Push-Location $App
    try {
        $output = & dotnet (Join-Path $App 'Multiplex.Web.dll') --check-providers 2>&1
        return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = (@($output | ForEach-Object { "$_" }) -join "`n") }
    }
    finally {
        Pop-Location
        foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
        Remove-Item -LiteralPath $settings.Multiplex__DataPath -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Invoke-MultiplexProviderChange {
    <#
    Changes the providers folder on this PC without ever leaving the server with a set it refuses: copies the folder
    to <folder>.next, applies -Change there, has the server check the copy (-Check, given the copy's path, returns
    @{ ExitCode; Output }), and confirms the report shows -Name as -Expect. Any failure so far removes the copy and
    changes nothing. Then -StopServer runs (the server may hold a provider's files open), the copy is swapped in,
    -StartServer runs, and -Healthy says whether the server came up. If it did not, the previous set goes back and the
    server is started with it. Returns the server's report.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] [string] $ProvidersDir,
        [Parameter(Mandatory)] [string] $Name,
        [Parameter(Mandatory)] [ValidateSet('Installed', 'BuiltIn', 'Removed', 'Absent')] [string] $Expect,
        [Parameter(Mandatory)] [scriptblock] $Change,
        [Parameter(Mandatory)] [scriptblock] $Check,
        [scriptblock] $StopServer = {},
        [scriptblock] $StartServer = {},
        [scriptblock] $Healthy = { $true })
    $ProvidersDir = $ProvidersDir.TrimEnd('\', '/')
    $staging = "$ProvidersDir.next"
    $previous = "$ProvidersDir.old"
    if (-not (Test-Path -LiteralPath $ProvidersDir) -and (Test-Path -LiteralPath $previous)) {
        Move-Item -LiteralPath $previous -Destination $ProvidersDir   # an interrupted swap: restore the last good set
    }
    foreach ($leftover in $staging, $previous) {
        if (Test-Path -LiteralPath $leftover) { Remove-Item -LiteralPath $leftover -Recurse -Force }
    }

    try {
        if (Test-Path -LiteralPath $ProvidersDir) { Copy-Item -LiteralPath $ProvidersDir -Destination $staging -Recurse }
        else { New-Item -ItemType Directory -Path $staging | Out-Null }
        & $Change $staging
        $result = & $Check $staging
        if ($result.ExitCode -ne 0) { throw "$($result.Output)`nThe server refused the change, so nothing was changed." }
        if (-not (Test-MultiplexProviderReport -Report "$($result.Output)" -Name $Name -Expect $Expect)) {
            throw "$(Get-MultiplexProviderReportProblem -Name $Name -Expect $Expect) Nothing was changed.`n$($result.Output)"
        }
    }
    catch {
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
        throw
    }

    & $StopServer
    $hadPrevious = Test-Path -LiteralPath $ProvidersDir
    try {
        if ($hadPrevious) { Move-Item -LiteralPath $ProvidersDir -Destination $previous }
        Move-Item -LiteralPath $staging -Destination $ProvidersDir
    }
    catch {
        # Whichever move failed (a file held open, say), the folder in use goes back as it was and the server starts.
        if ($hadPrevious -and -not (Test-Path -LiteralPath $ProvidersDir) -and (Test-Path -LiteralPath $previous)) {
            Move-Item -LiteralPath $previous -Destination $ProvidersDir
        }
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
        & $StartServer
        throw
    }
    & $StartServer
    if (& $Healthy) {
        Remove-Item -LiteralPath $previous -Recurse -Force -ErrorAction SilentlyContinue
        return "$($result.Output)"
    }

    # The check passed, yet the server did not come up: put the previous set back so it runs as before. The new set is
    # renamed aside first, never deleted before the previous one is back in place.
    & $StopServer
    $failed = "$ProvidersDir.failed"
    if (Test-Path -LiteralPath $failed) { Remove-Item -LiteralPath $failed -Recurse -Force }
    Move-Item -LiteralPath $ProvidersDir -Destination $failed
    if ($hadPrevious) { Move-Item -LiteralPath $previous -Destination $ProvidersDir }
    else { New-Item -ItemType Directory -Path $ProvidersDir | Out-Null }
    Remove-Item -LiteralPath $failed -Recurse -Force -ErrorAction SilentlyContinue
    & $StartServer
    throw "The server did not come up with the new providers, so the previous providers were put back and the server restarted with them. See its log (logs\server.log in the install folder)."
}

function Invoke-MultiplexLinuxProviderChange {
    <#
    The same change on the Linux server Deploy-MultiplexLinux.ps1 runs (~/multiplex): its providers folder is
    ~/multiplex/providers, mounted read-only into the server's container. The new set is staged beside it, checked
    with the image the server runs, then swapped in, and the server's container is recreated to load it.
    -Action Add with -Folder installs a provider (named -Name); Add without -Folder adds a removed built-in provider
    back; Remove takes out an installed provider, or removes a built-in one. -Remote and -Upload are as for
    Invoke-MultiplexLinuxDeploy. Returns the server's report.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] [scriptblock] $Remote,
        [Parameter(Mandatory)] [scriptblock] $Upload,
        [Parameter(Mandatory)] [ValidateSet('Add', 'Remove')] [string] $Action,
        [Parameter(Mandatory)] [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]*$')] [string] $Name,
        [string] $Folder,
        [TimeSpan] $HealthTimeout = [TimeSpan]::FromMinutes(2),
        [TimeSpan] $PollInterval = [TimeSpan]::FromSeconds(3))
    $root = $script:RemoteRoot
    $step = {
        param([string] $Step, [string] $Body, [switch] $AllowFailure)
        $result = & $Remote "# step: $Step`nset -e`ncd `"`$HOME`"`n$Body"
        if ($result.ExitCode -ne 0 -and -not $AllowFailure) { throw "The server could not $Step ($($result.ExitCode)):`n$($result.Output)" }
        $result
    }

    # An interrupted swap left providers.old and no providers: put it back before anything else.
    $state = & $step 'providers-state' @"
test -f '$root/.env' || { echo 'Multiplex is not deployed on this server yet: run Deploy-MultiplexLinux.ps1 first.'; exit 1; }
[ ! -d '$root/providers' ] && [ -d '$root/providers.old' ] && mv '$root/providers.old' '$root/providers'
grep '^MULTIPLEX_IMAGE=' '$root/.env' | tr -d "'" || true
if [ -d '$root/providers/$Name' ]; then echo installed=yes; else echo installed=no; fi
cat '$root/providers/$script:SettingsFile' 2>/dev/null || true
"@
    # ssh may print a warning first, so each fact is found by its own prefix.
    $stateLines = @("$($state.Output)" -split "`r?`n")
    $marker = [Array]::FindIndex($stateLines, [Predicate[string]] { param($l) $l -match '^installed=(yes|no)$' })
    if ($marker -lt 0) { throw "The server did not say what it has installed:`n$($state.Output)" }
    $installed = $stateLines[$marker] -eq 'installed=yes'
    $settings = ($stateLines | Select-Object -Skip ($marker + 1)) -join "`n"
    $image = @($stateLines | Where-Object { $_ -match '^MULTIPLEX_IMAGE=(\S+)$' } | ForEach-Object { $_.Substring('MULTIPLEX_IMAGE='.Length) })
    if (-not $image -or $image[0] -notmatch '^[A-Za-z0-9_.:/@-]+$') {
        throw 'The server runs no Multiplex image that can be named (MULTIPLEX_IMAGE in ~/multiplex/.env): run Deploy-MultiplexLinux.ps1 first.'
    }
    $image = $image[0]

    $change = switch ($true) {
        { $Action -eq 'Add' -and $Folder } {
            if ($problem = Get-MultiplexProviderFolderProblem -Path $Folder) { throw $problem }
            $bundle = Join-Path ([IO.Path]::GetTempPath()) "multiplex-provider-$([guid]::NewGuid().ToString('N')).tgz"
            try {
                & tar -czf $bundle -C $Folder .
                if ($LASTEXITCODE) { throw "tar could not pack $Folder (exit $LASTEXITCODE)." }
                & $Upload $bundle "$root/incoming-provider.tgz" | Out-Host
            }
            finally { Remove-Item -LiteralPath $bundle -Force -ErrorAction SilentlyContinue }
            $expect = 'Installed'
            "rm -rf '$root/providers.next/$Name' && mkdir -p '$root/providers.next/$Name' && tar -xzf '$root/incoming-provider.tgz' -C '$root/providers.next/$Name' && chmod -R a+rX '$root/providers.next/$Name'"
            break
        }
        { $Action -eq 'Remove' -and $installed } {
            $expect = 'Absent'
            "rm -rf '$root/providers.next/$Name'"
            break
        }
        default {
            $expect = $Action -eq 'Add' ? 'BuiltIn' : 'Removed'
            $json = Set-MultiplexProviderRemoved -Json $settings -Name $Name -Removed ($Action -eq 'Remove')
            $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($json))
            # The server's container runs as its own user, so the file must be readable by everyone.
            "printf '%s' '$b64' | base64 -d > '$root/providers.next/$script:SettingsFile' && chmod 644 '$root/providers.next/$script:SettingsFile'"
        }
    }

    $cleanup = "rm -rf '$root/providers.next' '$root/incoming-provider.tgz'"
    # The server's container runs as its own user, so the folder must be readable by everyone, whatever the umask.
    & $step 'providers-stage' "rm -rf '$root/providers.next' && mkdir -p '$root/providers' && cp -a '$root/providers' '$root/providers.next' && chmod 755 '$root/providers.next'`n$change" | Out-Null

    $check = & $step 'providers-check' -AllowFailure @"
docker run --rm --entrypoint dotnet -e Multiplex__DataPath=/tmp/multiplex-check -e Multiplex__Providers__Path=/providers -v "`$HOME/$root/providers.next:/providers:ro" '$image' /app/Multiplex.Web.dll --check-providers 2>&1
"@
    $problem = if ($check.ExitCode -ne 0) { "$($check.Output)`nThe server refused the change, so nothing was changed." }
               elseif (-not (Test-MultiplexProviderReport -Report "$($check.Output)" -Name $Name -Expect $expect)) {
                   "$(Get-MultiplexProviderReportProblem -Name $Name -Expect $expect) Nothing was changed.`n$($check.Output)"
               }
    if ($problem) {
        & $step 'providers-cleanup' $cleanup -AllowFailure | Out-Null
        throw $problem
    }

    # The previous set is kept as providers.old until the server answers with the new one.
    & $step 'providers-swap' @"
rm -rf '$root/providers.old' && mv '$root/providers' '$root/providers.old' && mv '$root/providers.next' '$root/providers'
rm -f '$root/incoming-provider.tgz'
cd '$root' && docker compose up -d --force-recreate multiplex 2>&1
"@ | Out-Null

    $deadline = [DateTime]::UtcNow + $HealthTimeout
    while ($true) {
        $health = & $step 'health' "cd '$root' && docker compose exec -T tailscale wget -qO- -T 5 http://127.0.0.1:5190/healthz 2>&1" -AllowFailure
        if ($health.ExitCode -eq 0) { break }
        if ([DateTime]::UtcNow -ge $deadline) {
            $rollback = & $step 'providers-rollback' -AllowFailure @"
rm -rf '$root/providers.failed' && mv '$root/providers' '$root/providers.failed' && mv '$root/providers.old' '$root/providers' && rm -rf '$root/providers.failed'
cd '$root' && docker compose up -d --force-recreate multiplex 2>&1
"@
            if ($rollback.ExitCode -ne 0) {
                throw "The server did not answer /healthz within $([int]$HealthTimeout.TotalSeconds) s with the new providers, and it could not put the previous providers back ($($rollback.ExitCode)): $($rollback.Output). On the server, in ~/multiplex: if providers.old exists, run 'rm -rf providers && mv providers.old providers && docker compose up -d --force-recreate multiplex'."
            }
            throw "The server did not answer /healthz within $([int]$HealthTimeout.TotalSeconds) s with the new providers, so the previous providers were put back and the server restarted with them. See 'docker compose logs multiplex' in ~/multiplex."
        }
        if ($PollInterval -gt [TimeSpan]::Zero) { Start-Sleep -Milliseconds ([int]$PollInterval.TotalMilliseconds) }
    }
    & $step 'providers-cleanup' "rm -rf '$root/providers.old'" -AllowFailure | Out-Null
    return "$($check.Output)"
}

function Invoke-MultiplexProviderCommand {
    <#
    What Add-MultiplexProvider.ps1 and Remove-MultiplexProvider.ps1 do. With -Target, on the Linux server over SSH
    (Invoke-MultiplexLinuxProviderChange); without it, on this PC's install (Install-Multiplex.ps1), whose server is
    checked from its own app folder and restarted through its "Multiplex" scheduled task. -Action Add with -Folder
    installs that folder as provider -Name; Add without -Folder serves a removed built-in provider again; Remove
    takes out an installed provider, or removes a built-in one. Returns the server's report.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] [ValidateSet('Add', 'Remove')] [string] $Action,
        [Parameter(Mandatory)] [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]*$')] [string] $Name,
        [string] $Folder,
        [string] $Target,
        # This PC's install folder; Install-Multiplex.ps1's default when not given.
        [string] $Root)
    if ($Target) {
        Import-Module (Join-Path $PSScriptRoot 'Multiplex.Linux.psm1') -Force
        if (-not (Test-MultiplexSshTarget $Target)) { throw "'$Target' is not an SSH destination: give user@host or an SSH config alias." }
        $sshOptions = @('-o', 'BatchMode=yes', '-o', 'ConnectTimeout=15', '-o', 'ServerAliveInterval=30')
        $ssh = Get-MultiplexTool ssh
        $scp = Get-MultiplexTool scp
        $remote = {
            param([string] $Script)
            $call = Get-MultiplexRemoteInvocation -Script $Script
            $output = $call.Input | & $ssh @sshOptions $Target $call.Command 2>&1
            [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = ($output | ForEach-Object { "$_" }) -join "`n" }
        }
        $upload = {
            param([string] $LocalFile, [string] $RemotePath)
            & $scp @sshOptions -q $LocalFile "${Target}:$RemotePath"
            if ($LASTEXITCODE) { throw "scp could not upload to $Target (exit $LASTEXITCODE)." }
        }
        return Invoke-MultiplexLinuxProviderChange -Remote $remote -Upload $upload -Action $Action -Name $Name -Folder $Folder
    }

    Import-Module (Join-Path $PSScriptRoot 'Multiplex.Install.psm1') -Force
    $root = Get-MultiplexRoot -Root $Root
    $app = Join-Path $root 'app'
    if (-not (Test-Path -LiteralPath (Join-Path $app 'Multiplex.Web.dll'))) {
        throw "Multiplex is not installed on this PC ($app): run Install-Multiplex.ps1 first, or give -Target for the Linux server."
    }
    $providersDir = Join-Path $root 'providers'
    $installed = Test-Path -LiteralPath (Join-Path $providersDir $Name) -PathType Container
    if ($Action -eq 'Add' -and $Folder) {
        if ($problem = Get-MultiplexProviderFolderProblem -Path $Folder) { throw $problem }
        $expect = 'Installed'
        $change = {
            param($Staging)
            $destination = Join-Path $Staging $Name
            if (Test-Path -LiteralPath $destination) { Remove-Item -LiteralPath $destination -Recurse -Force }
            Copy-Item -LiteralPath $Folder -Destination $destination -Recurse
        }
    }
    elseif ($Action -eq 'Remove' -and $installed) {
        $expect = 'Absent'
        $change = { param($Staging) Remove-Item -LiteralPath (Join-Path $Staging $Name) -Recurse -Force }
    }
    else {
        $expect = $Action -eq 'Add' ? 'BuiltIn' : 'Removed'
        $change = {
            param($Staging)
            $file = Join-Path $Staging $script:SettingsFile
            $json = (Test-Path -LiteralPath $file) ? (Get-Content -Raw -LiteralPath $file) : ''
            Set-Content -LiteralPath $file -Value (Set-MultiplexProviderRemoved -Json $json -Name $Name -Removed ($Action -eq 'Remove'))
        }
    }
    # The server runs from the "Multiplex" scheduled task (Install-Multiplex.ps1). Without one, nothing is stopped or
    # started here, and the change loads when the server is next started.
    $task = if (Get-Command Get-ScheduledTask -ErrorAction SilentlyContinue) { Get-ScheduledTask -TaskName 'Multiplex' -ErrorAction SilentlyContinue }
    if (-not $task) { Write-Warning 'There is no Multiplex scheduled task: restart the server yourself to load the change.' }
    $stopServer = {
        if (-not $task) { return }
        if ((Get-ScheduledTask -TaskName 'Multiplex').State -eq 'Running') { Stop-ScheduledTask -TaskName 'Multiplex' }
        Get-Process -Name 'Multiplex.Web' -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -and (Test-MultiplexPathUnder -Path $_.Path -Folder $app) } |
            Stop-Process -Force -PassThru | Wait-Process -Timeout 30 -ErrorAction SilentlyContinue
    }
    $startServer = { if ($task) { Start-ScheduledTask -TaskName 'Multiplex' } }
    $healthy = {
        if (-not $task) { return $true }
        $port = (Read-MultiplexConfig -Path (Join-Path $root 'multiplex.config.json')).Port
        $deadline = (Get-Date).AddSeconds(90)
        do {
            Start-Sleep -Seconds 2
            $up = try { (Invoke-WebRequest "http://localhost:$port/healthz" -TimeoutSec 3 -SkipHttpErrorCheck).StatusCode -eq 200 } catch { $false }
        } until ($up -or (Get-Date) -gt $deadline)
        $up
    }
    return Invoke-MultiplexProviderChange -ProvidersDir $providersDir -Name $Name -Expect $expect -Change $change `
        -StopServer $stopServer -StartServer $startServer -Healthy $healthy `
        -Check { param($Staging) Invoke-MultiplexProviderCheck -App $app -ProvidersDir $Staging }
}

Export-ModuleMember -Function Get-MultiplexProviderFolderProblem, Set-MultiplexProviderRemoved, Test-MultiplexProviderReport,
    Invoke-MultiplexProviderCheck, Invoke-MultiplexProviderChange, Invoke-MultiplexLinuxProviderChange, Invoke-MultiplexProviderCommand
