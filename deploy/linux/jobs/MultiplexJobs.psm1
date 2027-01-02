#Requires -Version 7.2
# Scheduled jobs on the Linux host (#396): small PowerShell jobs that systemd user timers run, with no person and no
# Claude in the loop. auto-deploy.sh installs them from the verified image into ~/multiplex/jobs and enables their timers.
#
# Send-Notification is the one way a job tells the owner something (Pushover). A job that acts on a person's site account
# runs inside the server instead (src/Multiplex.Web/Jobs), on the sign-in their connector keeps, so it needs none of its own (#568).
#
# Nothing here ever prompts: a missing setting fails the run with a message that says how to fix it.

Set-StrictMode -Version Latest

$script:PushoverUrl = 'https://api.pushover.net/1/messages.json'

<#
.SYNOPSIS
The folder the jobs keep their settings and state in: $env:MULTIPLEX_ROOT, else ~/multiplex.
#>
function Get-MultiplexJobRoot {
    if ($env:MULTIPLEX_ROOT) { return $env:MULTIPLEX_ROOT }
    return Join-Path $HOME 'multiplex'
}

<#
.SYNOPSIS
Reads KEY=VALUE lines (quotes around the value dropped; blank lines and # comments skipped) into a hashtable.
#>
function Read-MultiplexEnvFile {
    param([Parameter(Mandatory)] [string] $Path)
    $values = @{}
    foreach ($line in Get-Content -LiteralPath $Path) {
        if ($line -match '^\s*(#|$)') { continue }
        if ($line -match '^\s*([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.*?)\s*$') {
            $key, $value = $Matches[1], $Matches[2]
            if ($value -match '^([''"])(.*)\1$') { $value = $Matches[2] }
            $values[$key] = $value
        }
    }
    return $values
}

# Throws when a secrets file can be read by anyone but its owner (Linux and macOS only).
function Assert-OwnerOnly {
    param([Parameter(Mandatory)] [string] $Path, [Parameter(Mandatory)] [string] $Fix)
    if ($IsWindows) { return }
    $others = [IO.UnixFileMode]::GroupRead -bor [IO.UnixFileMode]::GroupWrite -bor [IO.UnixFileMode]::GroupExecute -bor
        [IO.UnixFileMode]::OtherRead -bor [IO.UnixFileMode]::OtherWrite -bor [IO.UnixFileMode]::OtherExecute
    if ((Get-Item -LiteralPath $Path).UnixFileMode -band $others) {
        throw "$Path holds secrets but others can read it. To fix it, run: $Fix"
    }
}

# Writes $Content to $Path readable by its owner only, through a temporary file and a rename, so a crash never
# leaves half a file behind.
function Write-OwnerOnlyFile {
    param([Parameter(Mandatory)] [string] $Path, [Parameter(Mandatory)] [string] $Content)
    $folder = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $folder)) { New-Item -ItemType Directory -Path $folder -Force | Out-Null }
    $temp = "$Path.tmp"
    [IO.File]::WriteAllText($temp, '')
    if (-not $IsWindows) { [IO.File]::SetUnixFileMode($temp, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite) }
    [IO.File]::WriteAllText($temp, $Content)
    Move-Item -LiteralPath $temp -Destination $Path -Force
}

<#
.SYNOPSIS
The Pushover app token and user key from ~/multiplex/pushover.env. Throws, saying how to add them, when they are missing.
#>
function Get-PushoverSetting {
    $path = Join-Path (Get-MultiplexJobRoot) 'pushover.env'
    $howTo = "Add them on the server in $path (mode 600) as PUSHOVER_APP_TOKEN=<app token> and PUSHOVER_USER_KEY=<user key>."
    if (-not (Test-Path -LiteralPath $path)) { throw "Pushover is not set up: $path is missing. $howTo" }
    Assert-OwnerOnly -Path $path -Fix "chmod 600 $path"
    $values = Read-MultiplexEnvFile -Path $path
    $missing = @('PUSHOVER_APP_TOKEN', 'PUSHOVER_USER_KEY') | Where-Object { -not $values[$_] }
    if ($missing) { throw "Pushover is not set up: $path has no $($missing -join ' or '). $howTo" }
    return [pscustomobject]@{ AppToken = $values.PUSHOVER_APP_TOKEN; UserKey = $values.PUSHOVER_USER_KEY }
}

<#
.SYNOPSIS
Sends one notification to the owner through Pushover. Throws when it was not sent.

.DESCRIPTION
The shared notify step for every scheduled job. Pushover's limits apply: the message is cut to 1024 characters and
the title to 250. The error never contains the app token or user key.

.EXAMPLE
Send-Notification -Message 'Readwise: repaired 3 highlights'
#>
function Send-Notification {
    [CmdletBinding()]
    param([Parameter(Mandatory)] [string] $Message, [string] $Title)
    $setting = Get-PushoverSetting
    $body = @{ token = $setting.AppToken; user = $setting.UserKey; message = (Limit-Text $Message 1024) }
    if ($Title) { $body.title = Limit-Text $Title 250 }
    try {
        $response = Invoke-RestMethod -Method Post -Uri $script:PushoverUrl -Body $body -TimeoutSec 30
    }
    catch {
        $detail = $_.ErrorDetails.Message
        $errors = try { ($detail | ConvertFrom-Json).errors -join '; ' } catch { $null }
        throw "Pushover did not take the notification: $(if ($errors) { $errors } else { $_.Exception.Message })"
    }
    if ($response.status -ne 1) { throw "Pushover did not take the notification: $(@($response.errors) -join '; ')" }
}

function Limit-Text([string] $Text, [int] $Max) {
    if ($Text.Length -le $Max) { return $Text }
    return $Text.Substring(0, $Max - 1) + '…'
}

# ---------------------------------------------------------------- the server's own secrets, in the owner's Bitwarden

# The files the server reads its environment from (compose.yaml): a changed value there applies when it restarts.
$script:ServerEnvFiles = 'identity.env', 'pushover.env'
# Failed runs in a row before the owner hears of them: one Bitwarden outage of an hour or two changes nothing here.
$script:SecretsSyncNotifyAfter = 3

function Get-SecretsSyncSettingPath { Join-Path (Get-MultiplexJobRoot) 'jobs' 'secrets-sync.json' }
function Get-SecretsSyncStatePath { Join-Path (Get-MultiplexJobRoot) 'jobs' 'secrets-sync-state.json' }

<#
.SYNOPSIS
Whose Bitwarden holds the server's own secrets, and which names of which files: ~/multiplex/jobs/secrets-sync.json, as
{"owner":"you@example.com","files":{"pushover.env":["PUSHOVER_APP_TOKEN","PUSHOVER_USER_KEY"]}}. $null when there is no
such file: the files are then the only place the secrets are kept.
#>
function Get-SecretsSyncSetting {
    $path = Get-SecretsSyncSettingPath
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    $setting = try { Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable } catch { $null }
    $valid = $setting -is [System.Collections.IDictionary] -and $setting['owner'] -is [string] -and $setting['owner'] -match '^[^\s@]+@[^\s@]+\z' -and
        $setting['files'] -is [System.Collections.IDictionary] -and $setting['files'].Count -gt 0
    if ($valid) {
        foreach ($file in $setting['files'].Keys) {
            $names = @($setting['files'][$file])
            if ($file -cnotmatch '^[a-z0-9-]+\.env\z' -or -not $names.Count -or ($names | Where-Object { $_ -notmatch '^[A-Za-z_][A-Za-z0-9_]*\z' })) { $valid = $false }
        }
    }
    if (-not $valid) { throw "$path must be {`"owner`":`"<email>`",`"files`":{`"<name>.env`":[`"<setting>`"]}}." }
    return $setting
}

# Runs the server's --sync-secrets command (#567) in its container. Values go in and come out on standard input and output
# only, never on a command line. Returns the values by name. Throws the command's own message, which holds no value; what
# Docker writes may quote a line of an env file, so none of that is passed on.
function Invoke-ServerSecretsSync {
    param([Parameter(Mandatory)] [string] $Owner, [Parameter(Mandatory)] [string] $Set, [Parameter(Mandatory)] [System.Collections.IDictionary] $Values)
    $errorFile = New-TemporaryFile
    Push-Location (Get-MultiplexJobRoot)
    try {
        $lines = @($Values.Keys | ForEach-Object { "$_=$($Values[$_])" })
        $answer = @($lines | & timeout 300 docker compose exec -T multiplex dotnet /app/Multiplex.Web.dll --sync-secrets $Owner $Set 2>$errorFile.FullName)
        $exit = $LASTEXITCODE
        $message = @(Get-Content -LiteralPath $errorFile.FullName) -match '^sync-secrets: ' -replace '^sync-secrets: ', '' -join ' '
    }
    finally {
        Pop-Location
        Remove-Item -LiteralPath $errorFile.FullName -Force -ErrorAction SilentlyContinue
    }
    if ($exit) { throw $(if ($message) { $message } else { "The server did not run the command (exit $exit). On the server, run: cd ~/multiplex && docker compose ps" }) }
    $result = @{}
    foreach ($line in $answer) { if ($line -match '^([A-Za-z_][A-Za-z0-9_]*)=(.+)$') { $result[$Matches[1]] = $Matches[2] } }
    if ($Values.Keys | Where-Object { -not $result[$_] }) { throw 'The server did not answer with every value.' }
    return $result
}

<#
.SYNOPSIS
Puts new values into an env file, each on the line its name is on, and leaves every other line as it is.
#>
function Set-MultiplexEnvValue {
    param([Parameter(Mandatory)] [string] $Path, [Parameter(Mandatory)] [System.Collections.IDictionary] $Values)
    $lines = [System.Collections.Generic.List[string]]::new()
    if (Test-Path -LiteralPath $Path) { foreach ($line in @(Get-Content -LiteralPath $Path)) { $lines.Add($line) } }
    foreach ($name in $Values.Keys) {
        $value = [string]$Values[$name]
        # Docker Compose and the jobs read a single-quoted value as it is; neither can read a quote inside one alike.
        if ($value.Contains("'")) { throw "The value of $name holds a single quote, which the file cannot keep." }
        $text = if ($value -match '^[A-Za-z0-9_.~-]+\z') { "$name=$value" } else { "$name='$value'" }
        $at = $lines.FindLastIndex({ param($l) $l -cmatch "^\s*$name\s*=" })
        if ($at -ge 0) { $lines[$at] = $text } else { $lines.Add($text) }
    }
    Write-OwnerOnlyFile -Path $Path -Content (($lines -join "`n") + "`n")
}

# A named value of an env file, for the first copy in Bitwarden. Docker Compose expands or cuts some unquoted values that the
# jobs read as they are, so only a value that both read alike is taken. '' when the file does not have it.
function Get-PlainEnvValue {
    param([Parameter(Mandatory)] [string] $Path, [Parameter(Mandatory)] [string] $Name)
    if (-not (Test-Path -LiteralPath $Path)) { return '' }
    $line = @(Get-Content -LiteralPath $Path) -cmatch "^\s*(export\s+)?$Name\s*=" | Select-Object -Last 1
    if (-not $line) { return '' }
    if ($line -cnotmatch "^\s*$Name\s*=\s*(?:'(?<v>[^']*)'|`"(?<v>[^`"``$\\]*)`"|(?<v>[^\s'`"``$\\#]*))\s*\z") {
        throw "Write the value of $Name in single quotes, so that every program reads it alike."
    }
    return $Matches['v']
}

# Starts the server again with its changed environment, never while auto-deploy.sh works. Returns $false when that job holds
# the lock: the next run tries again.
function Restart-MultiplexServer {
    Push-Location (Get-MultiplexJobRoot)
    try {
        & flock -n -E 75 .auto-deploy.lock docker compose up -d multiplex *> $null
        if ($LASTEXITCODE -eq 75) { return $false }
        if ($LASTEXITCODE) { throw "Docker could not restart the server with its new settings (exit $LASTEXITCODE). On the server, run: cd ~/multiplex && docker compose up -d" }
        for ($try = 0; $try -lt 40; $try++) {
            & docker compose exec -T tailscale wget -qO- -T 5 http://127.0.0.1:5190/healthz *> $null
            if (-not $LASTEXITCODE) { return $true }
            Start-Sleep -Seconds 3
        }
        throw 'The server was restarted with its new settings, but does not answer. Check the value you changed in Bitwarden.'
    }
    finally { Pop-Location }
}

<#
.SYNOPSIS
One run of the secrets job (#567): keeps the named settings in the host's files the same as in the owner's Bitwarden.
Never prompts.

.DESCRIPTION
Bitwarden has the master copy. A setting it does not have yet is stored there from the file. A value changed there is
written to the file, the owner is told its name, and the server restarts when it reads that file. A restart that fails is
told at once. When Bitwarden does not answer, every file stays as it is, and the owner hears of it after several failed
runs in a row.
Returns $true when everything worked, or when there is no settings file.
#>
function Invoke-SecretsSyncJob {
    [CmdletBinding()]
    param()
    $statePath = Get-SecretsSyncStatePath
    # told: the owner has heard of the failure that goes on. down: of a restart that failed.
    $state = @{ failures = 0; restart = $false; told = $false; down = $false }
    if (Test-Path -LiteralPath $statePath) {
        # An unreadable state starts afresh: it must not end the job for good.
        $saved = try { Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json -AsHashtable } catch { $null }
        if ($saved -is [System.Collections.IDictionary]) {
            foreach ($key in @($state.Keys)) { if ($null -ne $saved[$key]) { $state[$key] = $saved[$key] } }
        }
    }
    $errors = [System.Collections.Generic.List[string]]::new()
    $changed = [System.Collections.Generic.List[string]]::new()
    $setting = $null
    try { $setting = Get-SecretsSyncSetting } catch { $errors.Add($_.Exception.Message) }
    if (-not $setting -and -not $errors.Count) {
        Write-Host "No $(Get-SecretsSyncSettingPath): the server's secrets are kept in its files only."
        return $true
    }

    foreach ($file in @(if ($setting) { $setting.files.Keys | Sort-Object })) {
        try {
            $path = Join-Path (Get-MultiplexJobRoot) $file
            if (Test-Path -LiteralPath $path) { Assert-OwnerOnly -Path $path -Fix "chmod 600 $path" }
            $values = [ordered]@{}
            foreach ($name in $setting.files[$file]) { $values[$name] = Get-PlainEnvValue -Path $path -Name $name }
            $kept = Invoke-ServerSecretsSync -Owner $setting.owner -Set ($file -replace '\.env$', '') -Values $values
            $new = [ordered]@{}
            foreach ($name in $values.Keys) { if ($kept[$name] -cne $values[$name]) { $new[$name] = $kept[$name] } }
            if (-not $new.Count) { continue }
            if ($file -in $script:ServerEnvFiles) {
                # Kept before the file changes, so a run cut off here still restarts the server next time.
                $state.restart = $true
                Write-OwnerOnlyFile -Path $statePath -Content ($state | ConvertTo-Json)
            }
            Set-MultiplexEnvValue -Path $path -Values $new
            foreach ($name in $new.Keys) { $changed.Add("$name in $file") }
        }
        catch { $errors.Add("${file}: $($_.Exception.Message)") }
    }
    $restartError = $null
    if ($state.restart) {
        try {
            if (Restart-MultiplexServer) { $state.restart = $false; $state.down = $false }
            else { Write-Host 'An automatic deployment is running; the next run restarts the server.' }
        }
        catch { $restartError = $_.Exception.Message }
    }

    $messages = [System.Collections.Generic.List[string]]::new()
    if ($changed.Count) { $messages.Add("Multiplex took a new value from Bitwarden: $($changed -join ', ').") }
    $state.failures = if ($errors.Count) { [int]$state.failures + 1 } else { 0 }
    if (-not $errors.Count) { $state.told = $false }
    foreach ($problem in @($errors) + @($restartError)) { if ($problem) { Write-Host "FAILED: $problem" } }
    # $true when the phone took it. What it did not take, and still holds, is tried again at the next run.
    $tell = {
        param($message)
        Write-Host $message
        try { Send-Notification -Message $message; $true } catch { Write-Host $_.Exception.Message; $false }
    }
    foreach ($message in $messages) { $null = & $tell $message }
    # A server that is down is told at once; a Bitwarden that does not answer changes nothing here, so it can wait.
    if ($restartError -and -not $state.down) { $state.down = & $tell "Multiplex may be down. $restartError" }
    if ($state.failures -ge $script:SecretsSyncNotifyAfter -and -not $state.told) {
        $state.told = & $tell "Multiplex could not check its secrets in Bitwarden $($state.failures) times in a row. It goes on with the last good values. $($errors -join ' ')"
    }
    Write-OwnerOnlyFile -Path $statePath -Content ($state | ConvertTo-Json)
    $good = -not $errors.Count -and -not $restartError
    if ($good) { Write-Host "The server's secrets are the same as in Bitwarden." }
    return $good
}

Export-ModuleMember -Function Get-MultiplexJobRoot, Read-MultiplexEnvFile, Write-OwnerOnlyFile, Get-PushoverSetting, Send-Notification,
    Get-SecretsSyncSetting, Set-MultiplexEnvValue, Invoke-SecretsSyncJob
