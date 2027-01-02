#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0' }
# Tests for the host's scheduled jobs (#396): deploy/linux/jobs/MultiplexJobs.psm1 with Pushover and the server's
# OAuth and MCP endpoints faked, in a temporary ~/multiplex ($env:MULTIPLEX_ROOT). No network, no server.
Describe 'the host''s scheduled jobs (#396)' {
    BeforeAll {
        $script:ModulePath = Join-Path $PSScriptRoot '..' 'deploy' 'linux' 'jobs' 'MultiplexJobs.psm1'
        Import-Module $script:ModulePath -Force
        Add-Type -AssemblyName System.Web

        $script:Server = 'https://multiplex.example.ts.net'

        function New-HttpError([string] $Message, [string] $Body) {
            $record = [System.Management.Automation.ErrorRecord]::new([Exception]::new($Message), 'HttpError', 'InvalidOperation', $null)
            if ($Body) { $record.ErrorDetails = [System.Management.Automation.ErrorDetails]::new($Body) }
            return $record
        }

        function Set-Pushover { Set-Content -Path (Join-Path $env:MULTIPLEX_ROOT 'pushover.env') -Value "PUSHOVER_APP_TOKEN='app-secret'`nPUSHOVER_USER_KEY=user-secret"
            if (-not $IsWindows) { chmod 600 (Join-Path $env:MULTIPLEX_ROOT 'pushover.env') }
        }
        function Set-SignedIn([string] $Refresh = 'refresh-1') {
            $jobs = Join-Path $env:MULTIPLEX_ROOT 'jobs'
            New-Item -ItemType Directory -Force -Path $jobs | Out-Null
            @{ server = $script:Server; client_id = 'client-1'; refresh_token = $Refresh } | ConvertTo-Json | Set-Content (Join-Path $jobs 'tripit-job.json')
            if (-not $IsWindows) { chmod 600 (Join-Path $jobs 'tripit-job.json') }
        }
        function Get-Saved { Get-Content -Raw (Join-Path $env:MULTIPLEX_ROOT 'jobs' 'tripit-job.json') | ConvertFrom-Json }
        function Get-State { Get-Content -Raw (Join-Path $env:MULTIPLEX_ROOT 'jobs' 'tripit-job-state.json') | ConvertFrom-Json -AsHashtable }

        # What tripit_move_misfiled_plans answers, as the server sends it: an event stream holding the JSON-RPC result.
        function New-ToolAnswer([object] $Result, [switch] $IsError) {
            $text = if ($Result -is [string]) { $Result } else { $Result | ConvertTo-Json -Depth 10 -Compress }
            $message = @{ jsonrpc = '2.0'; id = 1; result = @{ content = @(@{ type = 'text'; text = $text }); isError = [bool]$IsError } } |
                ConvertTo-Json -Depth 10 -Compress
            return [pscustomobject]@{ Content = "event: message`ndata: $message`n`n" }
        }

        $script:Moved = [pscustomobject]@{
            type = 'air'; plan_uuid = 'p1'; plan = 'NZ 5061 AKL → ZQN 2026-12-08 (ABC123)'; people = @('Abigail')
            from_trip = @{ uuid = 't1'; name = 'NZ' }; to_trip = @{ uuid = $null; name = '2026-12: Abigail Queenstown'; new = $true }
        }
        $script:Skipped = [pscustomobject]@{
            type = 'lodging'; plan_uuid = 'p2'; plan = 'Hotel 2026-12-09'; people = @('Hanna'); from_trip = @{ uuid = 't1'; name = 'NZ' }
            reason = 'No trip for Hanna fits these dates.'
        }
    }

    BeforeEach {
        $env:MULTIPLEX_ROOT = Join-Path ([IO.Path]::GetTempPath()) "mx-jobs-$([guid]::NewGuid().ToString('N'))"
        New-Item -ItemType Directory -Path $env:MULTIPLEX_ROOT | Out-Null
        $script:Sent = [System.Collections.Generic.List[hashtable]]::new()
        Mock Invoke-RestMethod -ModuleName MultiplexJobs -ParameterFilter { $Uri -like 'https://api.pushover.net/*' } -MockWith {
            $script:Sent.Add($Body); [pscustomobject]@{ status = 1 }
        }
        Mock Invoke-RestMethod -ModuleName MultiplexJobs -ParameterFilter { $Uri -like '*/oauth/token' } -MockWith {
            [pscustomobject]@{ access_token = 'access-1'; refresh_token = "$($Body.refresh_token)-next"; token_type = 'Bearer' }
        }
    }

    AfterEach { Remove-Item -Recurse -Force $env:MULTIPLEX_ROOT -ErrorAction SilentlyContinue; Remove-Item Env:MULTIPLEX_ROOT }

    Describe 'Send-Notification' {
        It 'fails, naming the file and the settings to add, when Pushover is not set up' {
            { Send-Notification -Message 'hi' } | Should -Throw '*pushover.env is missing*PUSHOVER_APP_TOKEN=<app token>*PUSHOVER_USER_KEY=<user key>*'
            $script:Sent | Should -BeNullOrEmpty
        }

        It 'names a setting that is missing' {
            Set-Content -Path (Join-Path $env:MULTIPLEX_ROOT 'pushover.env') -Value 'PUSHOVER_APP_TOKEN=app'
            if (-not $IsWindows) { chmod 600 (Join-Path $env:MULTIPLEX_ROOT 'pushover.env') }
            { Send-Notification -Message 'hi' } | Should -Throw '*has no PUSHOVER_USER_KEY*'
        }

        It 'refuses a key file others can read' -Skip:$IsWindows {
            Set-Pushover
            chmod 644 (Join-Path $env:MULTIPLEX_ROOT 'pushover.env')
            { Send-Notification -Message 'hi' } | Should -Throw '*others can read it*chmod 600*'
        }

        It 'sends the message with the app token and user key, cut to Pushover''s limit' {
            Set-Pushover
            if (-not $IsWindows) { chmod 600 (Join-Path $env:MULTIPLEX_ROOT 'pushover.env') }
            Send-Notification -Message ('x' * 1100) -Title 'Multiplex'
            $script:Sent | Should -HaveCount 1
            $script:Sent[0].token | Should -Be 'app-secret'
            $script:Sent[0].user | Should -Be 'user-secret'
            $script:Sent[0].title | Should -Be 'Multiplex'
            $script:Sent[0].message.Length | Should -Be 1024
        }

        It 'fails with Pushover''s reason and never shows the keys' {
            Set-Pushover
            if (-not $IsWindows) { chmod 600 (Join-Path $env:MULTIPLEX_ROOT 'pushover.env') }
            Mock Invoke-RestMethod -ModuleName MultiplexJobs -ParameterFilter { $Uri -like 'https://api.pushover.net/*' } -MockWith {
                throw (New-HttpError 'Response status code does not indicate success: 400' '{"user":"invalid","errors":["user identifier is invalid"],"status":0}')
            }
            $failure = { Send-Notification -Message 'hi' } | Should -Throw -PassThru
            $failure.Exception.Message | Should -Match 'user identifier is invalid'
            $failure.Exception.Message | Should -Not -Match 'secret'
        }
    }

    Describe 'Format-TripItPlanLabel' {
        It 'drops the confirmation code and shortens the dates' {
            Format-TripItPlanLabel 'NZ 5061 AKL → ZQN 2026-12-08 (ABC123)' | Should -BeExactly 'NZ 5061 AKL → ZQN Dec 8'
        }
    }

    Describe 'what the TripIt job tells the owner' {
        It 'reports every moved plan, with little personal detail' {
            $notice = Get-TripItMisfiledNotice -Result ([pscustomobject]@{ moved = @($script:Moved); skipped = @() }) -State @{ skipped = @{}; error = $null; pending = @() }
            $notice.Messages | Should -BeExactly @("TripIt: moved NZ 5061 AKL → ZQN Dec 8 (Abigail) to '2026-12: Abigail Queenstown'")
        }

        It 'reports a skipped plan once, and again only for a new reason' {
            $state = @{ skipped = @{}; error = $null; pending = @() }
            $first = Get-TripItMisfiledNotice -Result ([pscustomobject]@{ moved = @(); skipped = @($script:Skipped) }) -State $state
            $first.Messages | Should -BeExactly @("TripIt: left Hotel Dec 9 (Hanna) in 'NZ': No trip for Hanna fits these dates.")
            $second = Get-TripItMisfiledNotice -Result ([pscustomobject]@{ moved = @(); skipped = @($script:Skipped) }) -State $first.State
            $second.Messages | Should -BeNullOrEmpty
            $changed = $script:Skipped.PSObject.Copy(); $changed.reason = 'Two trips fit.'
            (Get-TripItMisfiledNotice -Result ([pscustomobject]@{ moved = @(); skipped = @($changed) }) -State $second.State).Messages | Should -HaveCount 1
        }

        It 'forgets a skipped plan that is no longer skipped, so a later skip is reported' {
            $state = (Get-TripItMisfiledNotice -Result ([pscustomobject]@{ moved = @(); skipped = @($script:Skipped) }) -State @{ skipped = @{}; error = $null; pending = @() }).State
            $cleared = (Get-TripItMisfiledNotice -Result ([pscustomobject]@{ moved = @(); skipped = @() }) -State $state).State
            $cleared.skipped.Count | Should -Be 0
            (Get-TripItMisfiledNotice -Result ([pscustomobject]@{ moved = @(); skipped = @($script:Skipped) }) -State $cleared).Messages | Should -HaveCount 1
        }

        It 'reports an error once while it repeats, and again after a good run' {
            $state = @{ skipped = @{}; error = $null; pending = @() }
            $first = Get-TripItErrorNotice -Message 'TripIt sign-in ended.' -State $state
            $first.Messages | Should -BeExactly @('TripIt job failed: TripIt sign-in ended.')
            (Get-TripItErrorNotice -Message 'TripIt sign-in ended.' -State $first.State).Messages | Should -BeNullOrEmpty
            (Get-TripItErrorNotice -Message 'Multiplex did not answer.' -State $first.State).Messages | Should -HaveCount 1
            $good = Get-TripItMisfiledNotice -Result ([pscustomobject]@{ moved = @(); skipped = @() }) -State $first.State
            $good.Messages | Should -BeNullOrEmpty
            (Get-TripItErrorNotice -Message 'TripIt sign-in ended.' -State $good.State).Messages | Should -HaveCount 1
        }
    }

    Describe 'Invoke-TripItMisfiledJob' {
        It 'runs nothing when Pushover is not set up' {
            Set-SignedIn
            { Invoke-TripItMisfiledJob 6>$null } | Should -Throw '*Pushover is not set up*'
            Should -Invoke Invoke-RestMethod -ModuleName MultiplexJobs -ParameterFilter { $Uri -like '*/oauth/token' } -Times 0 -Exactly
        }

        It 'moves the plans with a fresh token, keeps the new refresh token, and tells the owner' {
            Set-Pushover; Set-SignedIn
            Mock Invoke-WebRequest -ModuleName MultiplexJobs -MockWith { New-ToolAnswer @{ moved = @($script:Moved); skipped = @($script:Skipped) } }
            Invoke-TripItMisfiledJob 6>$null | Should -BeTrue
            Should -Invoke Invoke-WebRequest -ModuleName MultiplexJobs -Times 1 -Exactly -ParameterFilter {
                $Uri -eq "$script:Server/tripit/mcp" -and $Headers.Authorization -eq 'Bearer access-1' -and
                ($Body | ConvertFrom-Json).params.name -eq 'tripit_move_misfiled_plans'
            }
            Should -Invoke Invoke-RestMethod -ModuleName MultiplexJobs -Times 1 -Exactly -ParameterFilter {
                $Uri -eq "$script:Server/oauth/token" -and $Body.grant_type -eq 'refresh_token' -and $Body.refresh_token -eq 'refresh-1' -and
                $Body.client_id -eq 'client-1' -and $Body.resource -eq "$script:Server/tripit/mcp"
            }
            (Get-Saved).refresh_token | Should -Be 'refresh-1-next'
            $script:Sent.message | Should -HaveCount 2

            # The next hour: the same plan is still skipped and nothing moved, so nothing is sent.
            $script:Sent.Clear()
            Mock Invoke-WebRequest -ModuleName MultiplexJobs -MockWith { New-ToolAnswer @{ moved = @(); skipped = @($script:Skipped) } }
            Invoke-TripItMisfiledJob 6>$null | Should -BeTrue
            $script:Sent | Should -BeNullOrEmpty
            (Get-Saved).refresh_token | Should -Be 'refresh-1-next-next'
        }

        It 'tells the owner once, saying how to fix it, when the job is not signed in' {
            Set-Pushover
            Invoke-TripItMisfiledJob 6>$null | Should -BeFalse
            $script:Sent | Should -HaveCount 1
            $script:Sent[0].message | Should -Match 'not signed in.*Connect-TripItJob\.ps1'
            Invoke-TripItMisfiledJob 6>$null | Should -BeFalse
            $script:Sent | Should -HaveCount 1
        }

        It 'says to sign in again when the server ended the job''s sign-in' {
            Set-Pushover; Set-SignedIn
            Mock Invoke-RestMethod -ModuleName MultiplexJobs -ParameterFilter { $Uri -like '*/oauth/token' } -MockWith {
                throw (New-HttpError '400' '{"error":"invalid_grant","error_description":"The refresh token is invalid, expired or revoked."}')
            }
            Invoke-TripItMisfiledJob 6>$null | Should -BeFalse
            $script:Sent[0].message | Should -Match 'sign-in to Multiplex ended.*Sign it in again'
        }

        It 'passes on the tool''s own error, such as an ended TripIt session' {
            Set-Pushover; Set-SignedIn
            Mock Invoke-WebRequest -ModuleName MultiplexJobs -MockWith { New-ToolAnswer 'You are signed out of TripIt. Sign in again at https://multiplex.example.ts.net/connect/tripit.' -IsError }
            Invoke-TripItMisfiledJob 6>$null | Should -BeFalse
            $script:Sent[0].message | Should -BeExactly 'TripIt job failed: You are signed out of TripIt. Sign in again at https://multiplex.example.ts.net/connect/tripit.'
        }

        It 'reports a server that does not answer' {
            Set-Pushover; Set-SignedIn
            Mock Invoke-WebRequest -ModuleName MultiplexJobs -MockWith { throw [System.Net.Http.HttpRequestException]::new('Connection refused') }
            Invoke-TripItMisfiledJob 6>$null | Should -BeFalse
            $script:Sent[0].message | Should -Match 'Multiplex did not answer: Connection refused'
        }

        It 'keeps a message Pushover did not take and sends it on the next run' {
            Set-Pushover; Set-SignedIn
            Mock Invoke-WebRequest -ModuleName MultiplexJobs -MockWith { New-ToolAnswer @{ moved = @($script:Moved); skipped = @() } }
            Mock Invoke-RestMethod -ModuleName MultiplexJobs -ParameterFilter { $Uri -like 'https://api.pushover.net/*' } -MockWith { throw (New-HttpError 'timed out') }
            Invoke-TripItMisfiledJob 6>$null | Should -BeFalse
            @((Get-State).pending) | Should -HaveCount 1

            Mock Invoke-RestMethod -ModuleName MultiplexJobs -ParameterFilter { $Uri -like 'https://api.pushover.net/*' } -MockWith { $script:Sent.Add($Body); [pscustomobject]@{ status = 1 } }
            Mock Invoke-WebRequest -ModuleName MultiplexJobs -MockWith { New-ToolAnswer @{ moved = @(); skipped = @() } }
            Invoke-TripItMisfiledJob 6>$null | Should -BeTrue
            $script:Sent.message | Should -BeExactly @("TripIt: moved NZ 5061 AKL → ZQN Dec 8 (Abigail) to '2026-12: Abigail Queenstown'")
            @((Get-State).pending) | Should -HaveCount 0
        }
    }

    Describe 'Invoke-MultiplexMcpTool' {
        It 'reads a plain JSON answer as well as an event stream' {
            Mock Invoke-WebRequest -ModuleName MultiplexJobs -MockWith {
                [pscustomobject]@{ Content = '{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"ok\":true}"}]}}' }
            }
            Invoke-MultiplexMcpTool -Server $script:Server -Slug tripit -AccessToken t -Tool x | Should -BeExactly '{"ok":true}'
        }
    }

    Describe 'New-TripItJobSignIn' {
        It 'registers a public client and links to the TripIt service with PKCE' {
            Mock Invoke-RestMethod -ModuleName MultiplexJobs -ParameterFilter { $Uri -like '*/oauth/register' } -MockWith { [pscustomobject]@{ client_id = 'new-client' } }
            $signIn = New-TripItJobSignIn -Server $script:Server -RedirectUri 'http://127.0.0.1:8765/callback' -ClientName 'Multiplex jobs'
            Should -Invoke Invoke-RestMethod -ModuleName MultiplexJobs -Times 1 -Exactly -ParameterFilter {
                $request = $Body | ConvertFrom-Json
                $Uri -eq "$script:Server/oauth/register" -and $request.token_endpoint_auth_method -eq 'none' -and
                $request.redirect_uris -contains 'http://127.0.0.1:8765/callback' -and $request.grant_types -contains 'refresh_token'
            }
            $query = [System.Web.HttpUtility]::ParseQueryString(([Uri]$signIn.AuthorizeUrl).Query)
            $query['client_id'] | Should -Be 'new-client'
            $query['resource'] | Should -Be "$script:Server/tripit/mcp"
            $query['code_challenge_method'] | Should -Be 'S256'
            $expected = [Convert]::ToBase64String([Security.Cryptography.SHA256]::HashData([Text.Encoding]::ASCII.GetBytes($signIn.Verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_')
            $query['code_challenge'] | Should -BeExactly $expected
            $query['state'] | Should -BeExactly $signIn.State
        }

        It 'keeps the refresh token from the code, readable by this account only' {
            Mock Invoke-RestMethod -ModuleName MultiplexJobs -ParameterFilter { $Uri -like '*/oauth/token' } -MockWith { [pscustomobject]@{ access_token = 'a'; refresh_token = 'first' } }
            $signIn = [pscustomobject]@{ Server = $script:Server; ClientId = 'c'; RedirectUri = 'http://127.0.0.1:8765/callback'; Resource = "$script:Server/tripit/mcp"; Verifier = 'v' }
            Complete-TripItJobSignIn -SignIn $signIn -Code 'code-1'
            Should -Invoke Invoke-RestMethod -ModuleName MultiplexJobs -Times 1 -Exactly -ParameterFilter {
                $Body.grant_type -eq 'authorization_code' -and $Body.code -eq 'code-1' -and $Body.code_verifier -eq 'v'
            }
            (Get-Saved).refresh_token | Should -Be 'first'
            if (-not $IsWindows) {
                (Get-Item (Join-Path $env:MULTIPLEX_ROOT 'jobs' 'tripit-job.json')).UnixFileMode | Should -Be ([IO.UnixFileMode]'UserRead, UserWrite')
            }
        }
    }

    Describe 'Wait-TripItJobCallback (#404)' {
        BeforeEach {
            $probe = [System.Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
            $probe.Start(); $script:Port = $probe.LocalEndpoint.Port; $probe.Stop()
            $script:Listener = [System.Net.HttpListener]::new()
            $script:Listener.Prefixes.Add("http://127.0.0.1:$script:Port/")
            $script:Listener.Start()
            $script:Http = [System.Net.Http.HttpClient]::new()
            $script:Lines = [System.Collections.Generic.List[string]]::new()
        }
        AfterEach { $script:Listener.Close(); $script:Http.Dispose() }
        BeforeAll {
            # The lines it writes for the person, kept even when it throws.
            function Invoke-Wait([double] $Seconds = 5, [double] $EverySeconds = 60) {
                try {
                    Wait-TripItJobCallback -Listener $script:Listener -State 'state-1' -Address "http://127.0.0.1:$script:Port" `
                        -Timeout ([TimeSpan]::FromSeconds($Seconds)) -ProgressEvery ([TimeSpan]::FromSeconds($EverySeconds)) -InformationVariable info
                }
                finally { $info | ForEach-Object { $script:Lines.Add("$_") } }
            }
            function Send-Browser([string] $PathAndQuery) { $script:Http.GetStringAsync("http://127.0.0.1:$script:Port$PathAndQuery") }
        }

        It 'returns the code the browser brings back, says so, and tells the browser it worked' {
            $page = Send-Browser '/callback?state=state-1&code=code-1'
            $code = Invoke-Wait
            $code | Should -Be 'code-1'
            $page.Result | Should -Match 'Signed in'
            $script:Lines -join "`n" | Should -Match 'The browser came back'
        }

        It 'stops with the error and its description, in the browser and in the SSH window' {
            $page = Send-Browser '/callback?state=state-1&error=access_denied&error_description=You%20cancelled.'
            { Invoke-Wait } | Should -Throw '*access_denied*You cancelled.*'
            $page.Result | Should -Match 'access_denied' -Because 'the browser page names the error'
            $page.Result | Should -Match 'You cancelled\.'
        }

        It 'says every interval that it is still waiting and that nothing has come back yet' {
            { Invoke-Wait -Seconds 2.5 -EverySeconds 0.5 } | Should -Throw
            $waiting = @($script:Lines | Where-Object { $_ -match 'Still waiting' })
            $waiting.Count | Should -BeGreaterOrEqual 2
            $waiting[0] | Should -Match 'Nothing has come back'
        }

        It 'on a timeout with nothing back, says the browser never reached this address and what to check' {
            $failure = { Invoke-Wait -Seconds 0.5 } | Should -Throw -PassThru
            $message = $failure.Exception.Message
            $message | Should -Match "Nothing came back to http://127\.0\.0\.1:$script:Port"
            $message | Should -Match 'ssh -L'
            $message | Should -Match 'Microsoft'
            $message | Should -Match 'nothing was saved'
        }

        It 'on a timeout after an unrelated request, says something came back but not this sign-in' {
            $page = Send-Browser '/callback?state=old-state&code=old'
            $failure = { Invoke-Wait -Seconds 1 } | Should -Throw -PassThru
            $page.Result | Should -Match 'Not the sign-in'
            $failure.Exception.Message | Should -Match 'not for this sign-in'
            $failure.Exception.Message | Should -Not -Match 'Nothing came back'
        }
    }

    Describe 'review follow-ups' {
        It 'leaves a date that does not parse as it is' {
            Format-TripItPlanLabel 'DL 1 MSN → GEG 2026-02-30 (X1)' | Should -BeExactly 'DL 1 MSN → GEG 2026-02-30'
        }

        It 'drops trip IDs from a skip reason' {
            $skipped = $script:Skipped.PSObject.Copy()
            $skipped.reason = "More than one trip could take it: 'Spokane' (0a1b2c3d-4e5f-6789-abcd-ef0123456789)."
            (Get-TripItMisfiledNotice -Result ([pscustomobject]@{ moved = @(); skipped = @($skipped) }) -State @{ skipped = @{}; error = $null; pending = @() }).Messages |
                Should -BeExactly @("TripIt: left Hotel Dec 9 (Hanna) in 'NZ': More than one trip could take it: 'Spokane'.")
        }

        It 'tells apart two skipped plans that have no plan ID' {
            $a = $script:Skipped.PSObject.Copy(); $a.plan_uuid = ''; $a.plan = 'Hotel A 2026-12-09'
            $b = $script:Skipped.PSObject.Copy(); $b.plan_uuid = ''; $b.plan = 'Hotel B 2026-12-10'
            (Get-TripItMisfiledNotice -Result ([pscustomobject]@{ moved = @(); skipped = @($a, $b) }) -State @{ skipped = @{}; error = $null; pending = @() }).Messages |
                Should -HaveCount 2
        }

        It 'skips a run while another one is running' {
            Set-Pushover; Set-SignedIn
            $lockPath = Join-Path $env:MULTIPLEX_ROOT 'jobs' '.tripit-job.lock'
            $held = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
            try { Invoke-TripItMisfiledJob 6>$null | Should -BeTrue }
            finally { $held.Dispose() }
            Should -Invoke Invoke-RestMethod -ModuleName MultiplexJobs -ParameterFilter { $Uri -like '*/oauth/token' } -Times 0 -Exactly
        }

        It 'ends the run 1, saying why and without prompting, when Pushover is not set up' {
            $script = Join-Path $PSScriptRoot '..' 'deploy' 'linux' 'jobs' 'Invoke-TripItMisfiledJob.ps1'
            $output = $null | pwsh -NoProfile -NonInteractive -File $script 2>&1
            $LASTEXITCODE | Should -Be 1
            "$output" | Should -Match 'FAILED: Pushover is not set up'
        }

        It 'has a timer that runs the job file the deploy installs, every hour' {
            $jobs = Join-Path $PSScriptRoot '..' 'deploy' 'linux' 'jobs'
            $service = Get-Content -Raw (Join-Path $jobs 'multiplex-tripit-misfiled.service')
            $service -match '(?m)^ExecStart=/usr/bin/env pwsh -NoProfile -NonInteractive -File %h/multiplex/jobs/(\S+)$' | Should -BeTrue
            Test-Path (Join-Path $jobs $Matches[1]) | Should -BeTrue
            Get-Content -Raw (Join-Path $jobs 'multiplex-tripit-misfiled.timer') | Should -Match '(?m)^OnCalendar=hourly$'
        }
    }

    Describe 'the server''s secrets, in Bitwarden (#567)' -Skip:$IsWindows {
        BeforeAll {
            # docker, timeout and flock as the host has them, except that docker is a script: it plays the server's
            # --sync-secrets command on a folder that stands for Bitwarden, and records each call's arguments.
            function New-FakeDocker {
                $script:Fake = Join-Path $env:MULTIPLEX_ROOT 'fake'
                New-Item -ItemType Directory -Force -Path (Join-Path $script:Fake 'bin'), (Join-Path $script:Fake 'bitwarden') | Out-Null
                Set-Content -Path (Join-Path $script:Fake 'bin' 'docker') -Value @"
#!/bin/bash
F='$($script:Fake)'
echo "`$*" >> "`$F/calls"
case "`$*" in
  *--sync-secrets*)
    [ -f "`$F/down" ] && { echo 'level=warning msg="The leaked-by-docker variable is not set"' >&2; echo 'sync-secrets: Bitwarden is down.' >&2; exit 1; }
    set="`${@: -1}"; out=''
    while IFS= read -r line; do
      name="`${line%%=*}"; file="`$F/bitwarden/`$set.`$name"
      [ -f "`$file" ] || printf '%s' "`${line#*=}" > "`$file"
      out="`$out`$name=`$(cat "`$file")"`$'\n'
    done
    printf '%s' "`$out" ;;
  *wget*) [ ! -f "`$F/unhealthy" ] ;;
esac
"@
                chmod +x (Join-Path $script:Fake 'bin' 'docker')
            }
            function Set-EnvFile([string] $Name, [string] $Text) {
                $path = Join-Path $env:MULTIPLEX_ROOT $Name
                Set-Content -Path $path -Value $Text -NoNewline
                chmod 600 $path
            }
            function Get-EnvFile([string] $Name) { Get-Content -Raw (Join-Path $env:MULTIPLEX_ROOT $Name) }
            function Set-Bitwarden([string] $Key, [string] $Value) { Set-Content -NoNewline -Path (Join-Path $script:Fake 'bitwarden' $Key) -Value $Value }
            function Get-Calls { @(Get-Content (Join-Path $script:Fake 'calls') -ErrorAction SilentlyContinue) }
            function Set-Settings([hashtable] $Files = @{ 'identity.env' = @('Secret'); 'pushover.env' = @('PUSHOVER_APP_TOKEN', 'PUSHOVER_USER_KEY') }) {
                New-Item -ItemType Directory -Force -Path (Join-Path $env:MULTIPLEX_ROOT 'jobs') | Out-Null
                @{ owner = 'owner@example.test'; files = $Files } | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $env:MULTIPLEX_ROOT 'jobs' 'secrets-sync.json')
            }
        }

        BeforeEach {
            New-FakeDocker
            $script:OldPath = $env:PATH
            $env:PATH = "$(Join-Path $script:Fake 'bin'):$env:PATH"
            Set-Pushover
            Set-EnvFile 'identity.env' "# the owner's`nClientId=id-1`nSecret=ms-1`n"
        }

        AfterEach { $env:PATH = $script:OldPath }

        It 'does nothing without a settings file, so the files are the only store' {
            $before = Get-EnvFile 'identity.env'
            Invoke-SecretsSyncJob 6>$null | Should -BeTrue
            Get-Calls | Should -BeNullOrEmpty
            Get-EnvFile 'identity.env' | Should -BeExactly $before
        }

        It 'stores the named settings in Bitwarden, and only those, and changes no file' {
            Set-Settings
            $before = (Get-EnvFile 'identity.env'), (Get-EnvFile 'pushover.env')
            Invoke-SecretsSyncJob 6>$null | Should -BeTrue
            (Get-ChildItem (Join-Path $script:Fake 'bitwarden')).Name | Sort-Object |
                Should -BeExactly 'identity.Secret', 'pushover.PUSHOVER_APP_TOKEN', 'pushover.PUSHOVER_USER_KEY'
            Get-Content -Raw (Join-Path $script:Fake 'bitwarden' 'pushover.PUSHOVER_APP_TOKEN') | Should -BeExactly 'app-secret'
            (Get-EnvFile 'identity.env'), (Get-EnvFile 'pushover.env') | Should -BeExactly $before
            Get-Calls | Should -Not -Match 'up -d'
            $script:Sent | Should -BeNullOrEmpty
        }

        It 'never puts a value on a command line or in the log' {
            Set-Settings
            Invoke-SecretsSyncJob 6>$null | Out-Null
            Set-Bitwarden 'identity.Secret' 'ms-2'
            $log = Invoke-SecretsSyncJob 6>&1 | Out-String
            "$log $(Get-Calls) $($script:Sent | ForEach-Object message)" | Should -Not -Match 'ms-1|ms-2|app-secret|user-secret'
        }

        It 'takes a value changed in Bitwarden, keeps the other lines, restarts the server and tells the owner its name' {
            Set-Settings
            Set-Bitwarden 'identity.Secret' 'ms $2 #x'
            Invoke-SecretsSyncJob 6>$null | Should -BeTrue
            Get-EnvFile 'identity.env' | Should -BeExactly "# the owner's`nClientId=id-1`nSecret='ms `$2 #x'`n"
            (Get-Item (Join-Path $env:MULTIPLEX_ROOT 'identity.env')).UnixFileMode | Should -Be ([IO.UnixFileMode]'UserRead, UserWrite')
            @(Get-Calls) -match 'up -d multiplex' | Should -HaveCount 1
            $script:Sent.message | Should -BeExactly 'Multiplex took a new value from Bitwarden: Secret in identity.env.'
            # The next run finds nothing new.
            Invoke-SecretsSyncJob 6>$null | Should -BeTrue
            @(Get-Calls) -match 'up -d multiplex' | Should -HaveCount 1
        }

        It 'fills in a setting the file does not have, as on a new server' {
            Set-Settings @{ 'identity.env' = @('Secret', 'Other') }
            Set-Bitwarden 'identity.Other' 'from-bitwarden'
            Invoke-SecretsSyncJob 6>$null | Should -BeTrue
            Get-EnvFile 'identity.env' | Should -BeExactly "# the owner's`nClientId=id-1`nSecret=ms-1`nOther=from-bitwarden`n"
        }

        It 'tells names apart by their case' {
            Set-Settings @{ 'other.env' = @('Key') }
            Set-EnvFile 'other.env' "Key=a`nKEY=other`n"
            Set-Bitwarden 'other.Key' 'b'
            Invoke-SecretsSyncJob 6>$null | Should -BeTrue
            Get-EnvFile 'other.env' | Should -BeExactly "Key=b`nKEY=other`n"
        }

        It 'does not restart the server for a file it does not read' {
            Set-Settings @{ 'other.env' = @('Key') }
            Set-EnvFile 'other.env' "Key=a`n"
            Set-Bitwarden 'other.Key' 'b'
            Invoke-SecretsSyncJob 6>$null | Should -BeTrue
            Get-EnvFile 'other.env' | Should -BeExactly "Key=b`n"
            Get-Calls | Should -Not -Match 'up -d'
        }

        It 'leaves every file as it is while Bitwarden is down, and tells the owner once, at the third run' {
            Set-Settings
            New-Item (Join-Path $script:Fake 'down') | Out-Null
            $before = (Get-EnvFile 'identity.env'), (Get-EnvFile 'pushover.env')
            1..2 | ForEach-Object { Invoke-SecretsSyncJob 6>$null | Should -BeFalse }
            $script:Sent | Should -BeNullOrEmpty
            1..3 | ForEach-Object { Invoke-SecretsSyncJob 6>$null | Should -BeFalse }
            $script:Sent | Should -HaveCount 1
            $script:Sent[0].message | Should -Match '3 times in a row.*Bitwarden is down\.'
            $script:Sent[0].message | Should -Not -Match 'leaked-by-docker'
            (Get-EnvFile 'identity.env'), (Get-EnvFile 'pushover.env') | Should -BeExactly $before
            Remove-Item (Join-Path $script:Fake 'down')
            Invoke-SecretsSyncJob 6>$null | Should -BeTrue
        }

        It 'restarts the server at the next run when an automatic deployment is running' {
            Set-Settings
            Set-Bitwarden 'identity.Secret' 'ms-2'
            $lock = Join-Path $env:MULTIPLEX_ROOT '.auto-deploy.lock'
            $holder = Start-Process flock -ArgumentList $lock, 'sleep', '60' -PassThru
            try {
                do { Start-Sleep -Milliseconds 50; & flock -n $lock true } while ($LASTEXITCODE -eq 0)
                Invoke-SecretsSyncJob 6>$null | Should -BeTrue
                @(Get-Calls) -match 'up -d' | Should -HaveCount 0
            }
            finally { & pkill -P $holder.Id; $holder.WaitForExit() }
            Invoke-SecretsSyncJob 6>$null | Should -BeTrue
            @(Get-Calls) -match 'up -d multiplex' | Should -HaveCount 1
        }

        It 'refuses a value the file cannot keep, and a file others can read' {
            Set-Settings
            Set-Bitwarden 'identity.Secret' "it's"
            chmod 644 (Join-Path $env:MULTIPLEX_ROOT 'pushover.env')
            $log = Invoke-SecretsSyncJob 6>&1 | Out-String
            $log | Should -Match 'Secret holds a single quote'
            $log | Should -Match 'others can read it'
            Get-EnvFile 'identity.env' | Should -Match 'Secret=ms-1'
        }

        It 'tells the owner at once, and once, when the server does not come back with a new value' {
            Set-Settings
            Set-Bitwarden 'identity.Secret' 'ms-2'
            New-Item (Join-Path $script:Fake 'unhealthy') | Out-Null
            Mock Start-Sleep -ModuleName MultiplexJobs
            1..2 | ForEach-Object { Invoke-SecretsSyncJob 6>$null | Should -BeFalse }
            @($script:Sent.message) -match '^Multiplex may be down\.' | Should -HaveCount 1
            @($script:Sent.message) -match 'could not check' | Should -HaveCount 0
            Remove-Item (Join-Path $script:Fake 'unhealthy')
            Invoke-SecretsSyncJob 6>$null | Should -BeTrue
        }

        It 'tries a failure notice again when the phone did not take it' {
            Set-Settings
            New-Item (Join-Path $script:Fake 'down') | Out-Null
            Remove-Item (Join-Path $env:MULTIPLEX_ROOT 'pushover.env')
            1..3 | ForEach-Object { Invoke-SecretsSyncJob 6>$null | Should -BeFalse }
            Set-Pushover
            1..2 | ForEach-Object { Invoke-SecretsSyncJob 6>$null | Should -BeFalse }
            $script:Sent | Should -HaveCount 1
        }

        It 'starts afresh from a state file it cannot read' {
            Set-Settings
            Set-Content -Path (Join-Path $env:MULTIPLEX_ROOT 'jobs' 'secrets-sync-state.json') -Value '' -NoNewline
            Invoke-SecretsSyncJob 6>$null | Should -BeTrue
        }

        It 'does not take a value that Docker reads otherwise: <line>' -ForEach @(
            @{ line = 'Secret=a$b' }, @{ line = 'Secret=a #b' }, @{ line = 'Secret="a$b"' }, @{ line = 'export Secret=a' }) {
            Set-Settings
            Set-EnvFile 'identity.env' "$line`n"
            (Invoke-SecretsSyncJob 6>&1 | Out-String) | Should -Match 'Write the value of Secret in single quotes'
            Test-Path (Join-Path $script:Fake 'bitwarden' 'identity.Secret') | Should -BeFalse
            Get-EnvFile 'identity.env' | Should -BeExactly "$line`n"
        }

        It 'takes a quoted value as both read it: <line>' -ForEach @(@{ line = "Secret='a `$b #c'"; value = 'a $b #c' }, @{ line = 'Secret="a b"'; value = 'a b' }) {
            Set-Settings
            Set-EnvFile 'identity.env' "$line`n"
            Invoke-SecretsSyncJob 6>$null | Should -BeTrue
            Get-Content -Raw (Join-Path $script:Fake 'bitwarden' 'identity.Secret') | Should -BeExactly $value
            Get-EnvFile 'identity.env' | Should -BeExactly "$line`n"
        }

        It 'says what the settings file must look like: <text>' -ForEach @(
            @{ text = 'nonsense' }, @{ text = '{"owner":"x@y.z"}' }, @{ text = '{"owner":"x@y.z","files":{"../a.env":["B"]}}' }
            @{ text = '{"owner":"x@y.z","files":{"a.env":[]}}' }, @{ text = '{"owner":"--flag","files":{"a.env":["B"]}}' }) {
            Set-Settings
            Set-Content (Join-Path $env:MULTIPLEX_ROOT 'jobs' 'secrets-sync.json') $text
            (Invoke-SecretsSyncJob 6>&1 | Out-String) | Should -Match 'must be \{"owner"'
            Get-Calls | Should -BeNullOrEmpty
        }
    }
}
