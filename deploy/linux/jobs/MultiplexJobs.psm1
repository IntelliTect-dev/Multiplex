#Requires -Version 7.2
# Scheduled jobs on the Linux host (#396): small PowerShell jobs that systemd user timers run, with no person and no
# Claude in the loop. auto-deploy.sh installs them from the verified image into ~/multiplex/jobs and enables their timers.
#
# Send-Notification is the one way a job tells the owner something (Pushover). The TripIt job is an OAuth client of
# the server's own TripIt MCP endpoint, like Claude's connector: a service that uses a person's site account always
# needs a token (#80), so the job holds a refresh token that Connect-TripItJob.ps1 gets once, in a browser.
#
# Nothing here ever prompts: a missing setting fails the run with a message that says how to fix it.

Set-StrictMode -Version Latest

# The TripIt service's address on the server, below Multiplex__PublicBaseUrl.
$script:TripItSlug = 'tripit'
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

# ---------------------------------------------------------------- the server's TripIt service, as an OAuth client

function Get-TripItJobCredentialPath { Join-Path (Get-MultiplexJobRoot) 'jobs' 'tripit-job.json' }

function Get-TripItJobConnectCommand {
    "ssh -L 8765:127.0.0.1:8765 $([Environment]::UserName)@<this server> pwsh -NoProfile -File ~/multiplex/jobs/Connect-TripItJob.ps1"
}

function ConvertTo-Base64Url([byte[]] $Bytes) { [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') }

<#
.SYNOPSIS
Starts the one-time sign-in of the TripIt job: registers it as a client of the server (public, PKCE) and returns the
link to open, with the state and verifier Complete-TripItJobSignIn needs.
#>
function New-TripItJobSignIn {
    param([Parameter(Mandatory)] [string] $Server, [Parameter(Mandatory)] [string] $RedirectUri, [Parameter(Mandatory)] [string] $ClientName)
    $registration = @{
        client_name = $ClientName; redirect_uris = @($RedirectUri); grant_types = @('authorization_code', 'refresh_token')
        response_types = @('code'); token_endpoint_auth_method = 'none'
    } | ConvertTo-Json -Compress
    $client = Invoke-RestMethod -Method Post -Uri "$Server/oauth/register" -ContentType 'application/json' -Body $registration -TimeoutSec 60
    $verifier = ConvertTo-Base64Url ([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    $challenge = ConvertTo-Base64Url ([Security.Cryptography.SHA256]::HashData([Text.Encoding]::ASCII.GetBytes($verifier)))
    $state = ConvertTo-Base64Url ([Security.Cryptography.RandomNumberGenerator]::GetBytes(16))
    $resource = "$Server/$script:TripItSlug/mcp"
    $query = [ordered]@{
        response_type = 'code'; client_id = $client.client_id; redirect_uri = $RedirectUri; state = $state
        code_challenge = $challenge; code_challenge_method = 'S256'; resource = $resource; scope = $script:TripItSlug
    }
    $url = "$Server/oauth/authorize?" + (($query.GetEnumerator() | ForEach-Object { "$($_.Key)=$([Uri]::EscapeDataString($_.Value))" }) -join '&')
    return [pscustomobject]@{
        Server = $Server; ClientId = $client.client_id; RedirectUri = $RedirectUri; Resource = $resource
        State = $state; Verifier = $verifier; AuthorizeUrl = $url
    }
}

<#
.SYNOPSIS
Waits for the browser to come back to the listener with the sign-in's code, and returns the code.

.DESCRIPTION
Says every ProgressEvery that it is still waiting, and whether anything reached the listener yet. Answers every
request with a short page. Throws when the browser comes back with an error (with its description), or when the
time runs out -- saying whether anything came back, and what to check (#404).
#>
function Wait-TripItJobCallback {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] [System.Net.HttpListener] $Listener,
        [Parameter(Mandatory)] [string] $State,
        [Parameter(Mandatory)] [string] $Address,
        [TimeSpan] $Timeout = [TimeSpan]::FromMinutes(10),
        [ValidateScript({ $_ -gt [TimeSpan]::Zero })] [TimeSpan] $ProgressEvery = [TimeSpan]::FromMinutes(1)
    )
    Add-Type -AssemblyName System.Web
    $deadline = [DateTime]::UtcNow + $Timeout
    $others = 0
    $pending = $null
    while ($true) {
        if (-not $pending) { $pending = $Listener.GetContextAsync() }
        $left = $deadline - [DateTime]::UtcNow
        if ($left -le [TimeSpan]::Zero -and -not $pending.IsCompleted) {
            $seen = if ($others) {
                "$others request(s) came back to $Address, but not for this sign-in -- perhaps from an older link."
            }
            else {
                "Nothing came back to $Address, so the browser never finished the sign-in."
            }
            throw @"
$seen Nothing was saved. Check that:
- you opened the link in a browser on the PC that ran 'ssh -L 8765:127.0.0.1:8765 ...', while that SSH window was open;
- you finished the Microsoft sign-in to Multiplex, then the TripIt page that follows it;
- the browser showed no error page on the way.
Then run this again; it prints a new link.
"@
        }
        $slice = if ($left -lt $ProgressEvery) { $left } else { $ProgressEvery }
        if ($slice -lt [TimeSpan]::Zero) { $slice = [TimeSpan]::Zero }
        if (-not $pending.Wait($slice)) {
            $remaining = $deadline - [DateTime]::UtcNow
            if ($remaining -gt [TimeSpan]::Zero) {
                $what = if ($others) { "$others request(s) came back, but not for this sign-in." } else { "Nothing has come back to $Address yet." }
                Write-Information -InformationAction Continue ("Still waiting ({0:m\:ss} left). {1}" -f [TimeSpan]::FromSeconds([Math]::Round($remaining.TotalSeconds)), $what)
            }
            continue
        }

        $context = $pending.Result
        $pending = $null
        $query = [System.Web.HttpUtility]::ParseQueryString($context.Request.Url.Query)
        $ours = $context.Request.Url.AbsolutePath -eq '/callback' -and $query['state'] -ceq $State
        $code = $null
        $failure = $null
        if (-not $ours) {
            $others++
            $page = 'Not the sign-in this job is waiting for. Use the newest link the SSH window printed.'
        }
        elseif ($query['error']) {
            $failure = "The sign-in was refused: $($query['error'])$(if ($query['error_description']) { " -- $($query['error_description'])" }). Nothing was saved. Run this again."
            $page = $failure
        }
        elseif ($query['code']) {
            $code = $query['code']
            $page = 'Signed in. You can close this tab and go back to the SSH window.'
        }
        else {
            $failure = 'The browser came back with neither a code nor an error. Nothing was saved. Run this again.'
            $page = $failure
        }
        $bytes = [Text.Encoding]::UTF8.GetBytes($page)
        # A browser that drops the connection must not lose a code already received, or end the wait.
        try {
            $context.Response.ContentType = 'text/plain; charset=utf-8'
            $context.Response.OutputStream.Write($bytes, 0, $bytes.Length)
            $context.Response.Close()
        }
        catch [System.Net.HttpListenerException], [System.IO.IOException], [System.ObjectDisposedException] { $context.Response.Abort() }
        if ($failure) { throw $failure }
        if ($code) {
            Write-Information -InformationAction Continue 'The browser came back. Finishing the sign-in...'
            return $code
        }
    }
}

<#
.SYNOPSIS
Finishes the one-time sign-in: trades the code for tokens and keeps the refresh token, readable by this account only.
#>
function Complete-TripItJobSignIn {
    param([Parameter(Mandatory)] $SignIn, [Parameter(Mandatory)] [string] $Code)
    $form = @{
        grant_type = 'authorization_code'; code = $Code; redirect_uri = $SignIn.RedirectUri; code_verifier = $SignIn.Verifier
        client_id = $SignIn.ClientId; resource = $SignIn.Resource
    }
    $tokens = Invoke-RestMethod -Method Post -Uri "$($SignIn.Server)/oauth/token" -Body $form -TimeoutSec 60
    $credential = [pscustomobject]@{ server = $SignIn.Server; client_id = $SignIn.ClientId; refresh_token = $tokens.refresh_token }
    Write-OwnerOnlyFile -Path (Get-TripItJobCredentialPath) -Content ($credential | ConvertTo-Json)
}

<#
.SYNOPSIS
An access token for the server's TripIt service, from the stored refresh token. The new refresh token is saved
before this returns: the server ends the whole sign-in when a used refresh token comes back.
#>
function Get-TripItJobAccessToken {
    $path = Get-TripItJobCredentialPath
    if (-not (Test-Path -LiteralPath $path)) {
        throw "The TripIt job is not signed in: $path is missing. Sign it in once, from your PC: $(Get-TripItJobConnectCommand)"
    }
    Assert-OwnerOnly -Path $path -Fix "chmod 600 $path"
    $credential = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    $form = @{
        grant_type = 'refresh_token'; refresh_token = $credential.refresh_token; client_id = $credential.client_id
        resource = "$($credential.server)/$script:TripItSlug/mcp"
    }
    try {
        $response = Invoke-RestMethod -Method Post -Uri "$($credential.server)/oauth/token" -Body $form -TimeoutSec 60
    }
    catch {
        $oauth = try { $_.ErrorDetails.Message | ConvertFrom-Json } catch { $null }
        if ($oauth -and $oauth.PSObject.Properties['error'] -and $oauth.error -eq 'invalid_grant') {
            throw "The TripIt job's sign-in to Multiplex ended ($($oauth.error_description)). Sign it in again, from your PC: $(Get-TripItJobConnectCommand)"
        }
        throw "Multiplex did not give the TripIt job a token: $($_.Exception.Message)"
    }
    $credential.refresh_token = $response.refresh_token
    Write-OwnerOnlyFile -Path $path -Content ($credential | ConvertTo-Json)
    return [pscustomobject]@{ Server = $credential.server; AccessToken = $response.access_token }
}

<#
.SYNOPSIS
Calls one tool of a service on the server (stateless MCP over HTTP) and returns the tool's text. Throws on any error,
the tool's own error included.
#>
function Invoke-MultiplexMcpTool {
    param(
        [Parameter(Mandatory)] [string] $Server,
        [Parameter(Mandatory)] [string] $Slug,
        [Parameter(Mandatory)] [string] $AccessToken,
        [Parameter(Mandatory)] [string] $Tool,
        [hashtable] $Arguments = @{})
    $request = @{ jsonrpc = '2.0'; id = 1; method = 'tools/call'; params = @{ name = $Tool; arguments = $Arguments } } |
        ConvertTo-Json -Depth 10 -Compress
    $headers = @{ Authorization = "Bearer $AccessToken"; Accept = 'application/json, text/event-stream' }
    try {
        $response = Invoke-WebRequest -Method Post -Uri "$Server/$Slug/mcp" -Headers $headers -ContentType 'application/json' `
            -Body $request -TimeoutSec 600
    }
    catch {
        $status = try { [int]$_.Exception.Response.StatusCode } catch { 0 }
        if ($status) { throw "Multiplex answered $status to $Tool." }
        throw "Multiplex did not answer: $($_.Exception.Message)"
    }
    $message = ConvertFrom-McpResponse -Content ([string]$response.Content)
    if ($message.PSObject.Properties['error'] -and $message.error) { throw "Multiplex refused $Tool`: $($message.error.message)" }
    $text = (@($message.result.content) | Where-Object { $_.type -eq 'text' } | ForEach-Object text) -join "`n"
    if ($message.result.PSObject.Properties['isError'] -and $message.result.isError) { throw $text }
    return $text
}

# The JSON-RPC response in a plain JSON body or in a text/event-stream body (its first "data:" line with an id).
function ConvertFrom-McpResponse([string] $Content) {
    $trimmed = $Content.TrimStart()
    if ($trimmed.StartsWith('{')) { return $trimmed | ConvertFrom-Json }
    foreach ($line in $Content -split "`r?`n") {
        if ($line -notmatch '^data:\s?(.*)$') { continue }
        $message = $Matches[1] | ConvertFrom-Json
        if ($message.PSObject.Properties['id']) { return $message }
    }
    throw 'Multiplex sent an answer the job cannot read.'
}

# ---------------------------------------------------------------- what to tell the owner

<#
.SYNOPSIS
A plan label without its confirmation code and with short dates: "NZ 5061 AKL → ZQN 2026-12-08 (ABC123)" becomes
"NZ 5061 AKL → ZQN Dec 8".
#>
function Format-TripItPlanLabel {
    param([Parameter(Mandatory)] [AllowEmptyString()] [string] $Plan)
    $label = $Plan -replace '\s*\([^()]*\)\s*$', ''
    $invariant = [Globalization.CultureInfo]::InvariantCulture
    return [regex]::Replace($label, '\b\d{4}-\d{2}-\d{2}\b', {
        param($m)
        $date = [datetime]::MinValue
        # A date that does not parse stays as it is: a label must never stop a run that has already moved plans.
        if ([datetime]::TryParseExact($m.Value, 'yyyy-MM-dd', $invariant, [Globalization.DateTimeStyles]::None, [ref]$date)) {
            return $date.ToString('MMM d', $invariant)
        }
        return $m.Value
    })
}

function Format-TripItPlan($Item) {
    $label = Format-TripItPlanLabel ([string]$Item.plan)
    $people = @($Item.people) -join ', '
    if ($people) { return "$label ($people)" }
    return $label
}

<#
.SYNOPSIS
The notifications for one run's result of tripit_move_misfiled_plans, and the state to keep for the next run.

.DESCRIPTION
Every moved plan is reported. A skipped plan is reported once: its plan ID and reason are kept, and only a plan
skipped for a new reason, or skipped again after it was not, is reported again. A successful run ends any error, so a
later failure is reported again. Nothing changed means no messages.
#>
function Get-TripItMisfiledNotice {
    param([Parameter(Mandatory)] $Result, [Parameter(Mandatory)] [hashtable] $State)
    $messages = [System.Collections.Generic.List[string]]::new()
    foreach ($moved in @($Result.moved)) {
        $messages.Add("TripIt: moved $(Format-TripItPlan $moved) to '$($moved.to_trip.name)'")
    }
    $seen = @{}
    foreach ($skipped in @($Result.skipped)) {
        $id = if ($skipped.plan_uuid) { $skipped.plan_uuid } else { "$($skipped.type) $($skipped.plan)" }
        $key = "$id|$($skipped.reason)"
        if (-not $State.skipped.ContainsKey($key)) {
            # Trip IDs in a reason mean nothing on a phone.
            $reason = $skipped.reason -replace '\s*\((?:[0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12})\)', ''
            $messages.Add("TripIt: left $(Format-TripItPlan $skipped) in '$($skipped.from_trip.name)': $reason")
        }
        $seen[$key] = $true
    }
    return [pscustomobject]@{ Messages = $messages.ToArray(); State = @{ skipped = $seen; error = $null; pending = @($State.pending) } }
}

<#
.SYNOPSIS
The notification for a failed run: one per distinct error, none while the same error repeats.
#>
function Get-TripItErrorNotice {
    param([Parameter(Mandatory)] [string] $Message, [Parameter(Mandatory)] [hashtable] $State)
    $next = @{ skipped = $State.skipped; error = $Message; pending = @($State.pending) }
    $messages = if ($State.error -eq $Message) { @() } else { @("TripIt job failed: $Message") }
    return [pscustomobject]@{ Messages = $messages; State = $next }
}

function Get-TripItJobStatePath { Join-Path (Get-MultiplexJobRoot) 'jobs' 'tripit-job-state.json' }

function Read-TripItJobState {
    $path = Get-TripItJobStatePath
    $state = @{ skipped = @{}; error = $null; pending = @() }
    if (Test-Path -LiteralPath $path) {
        $saved = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
        if ($saved.skipped) { $state.skipped = $saved.skipped }
        if ($saved.error) { $state.error = [string]$saved.error }
        if ($saved.pending) { $state.pending = @($saved.pending) }
    }
    return $state
}

function Save-TripItJobState([hashtable] $State) {
    Write-OwnerOnlyFile -Path (Get-TripItJobStatePath) -Content ($State | ConvertTo-Json -Depth 5)
}

<#
.SYNOPSIS
One run of the hourly TripIt job: moves every misfiled plan and tells the owner what it did. Never prompts.

.DESCRIPTION
Pushover must be set up first, or nothing runs: a move nobody hears of is worse than none. Messages Pushover did not
take are kept and sent first on the next run. Returns $true when the run succeeded and every message was sent.
#>
function Invoke-TripItMisfiledJob {
    [CmdletBinding()]
    param()
    $null = Get-PushoverSetting
    # One run at a time: two runs would present the same refresh token, and the server then ends the sign-in.
    $lockPath = Join-Path (Get-MultiplexJobRoot) 'jobs' '.tripit-job.lock'
    New-Item -ItemType Directory -Force -Path (Split-Path $lockPath) | Out-Null
    try { $lock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None') }
    catch {
        if (-not ($_.Exception -is [IO.IOException] -or $_.Exception.InnerException -is [IO.IOException])) { throw }
        Write-Host 'Another run of the TripIt job is in progress; skipping this one.'
        return $true
    }
    try { return Invoke-TripItMisfiledRun }
    finally { $lock.Dispose() }
}

function Invoke-TripItMisfiledRun {
    $state = Read-TripItJobState
    $succeeded = $true
    try {
        $token = Get-TripItJobAccessToken
        $text = Invoke-MultiplexMcpTool -Server $token.Server -Slug $script:TripItSlug -AccessToken $token.AccessToken -Tool 'tripit_move_misfiled_plans'
        $result = $text | ConvertFrom-Json
        $notice = Get-TripItMisfiledNotice -Result $result -State $state
        Write-Host "Moved $(@($result.moved).Count), skipped $(@($result.skipped).Count)."
    }
    catch {
        $succeeded = $false
        Write-Host "FAILED: $($_.Exception.Message)"
        $notice = Get-TripItErrorNotice -Message $_.Exception.Message -State $state
    }

    $unsent = [System.Collections.Generic.List[string]]::new()
    foreach ($message in @($state.pending) + @($notice.Messages)) {
        try { Send-Notification -Message $message }
        catch { Write-Host $_.Exception.Message; $unsent.Add($message) }
    }
    $notice.State.pending = $unsent.ToArray()
    Save-TripItJobState $notice.State
    if ($unsent.Count) { Write-Host "$($unsent.Count) notification(s) not sent; the next run tries again." }
    return ($succeeded -and $unsent.Count -eq 0)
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
    Get-TripItJobCredentialPath, Get-TripItJobConnectCommand, New-TripItJobSignIn, Wait-TripItJobCallback, Complete-TripItJobSignIn, Get-TripItJobAccessToken, Invoke-MultiplexMcpTool,
    Format-TripItPlanLabel, Get-TripItMisfiledNotice, Get-TripItErrorNotice, Read-TripItJobState, Invoke-TripItMisfiledJob,
    Get-SecretsSyncSetting, Set-MultiplexEnvValue, Invoke-SecretsSyncJob
