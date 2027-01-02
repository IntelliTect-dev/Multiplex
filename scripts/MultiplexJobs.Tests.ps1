#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0' }
# Tests for the host's scheduled jobs (#396): deploy/linux/jobs/MultiplexJobs.psm1 with Pushover and Docker
# faked, in a temporary ~/multiplex ($env:MULTIPLEX_ROOT). No network, no server.
Describe 'the host''s scheduled jobs (#396)' {
    BeforeAll {
        $script:ModulePath = Join-Path $PSScriptRoot '..' 'deploy' 'linux' 'jobs' 'MultiplexJobs.psm1'
        Import-Module $script:ModulePath -Force

        function New-HttpError([string] $Message, [string] $Body) {
            $record = [System.Management.Automation.ErrorRecord]::new([Exception]::new($Message), 'HttpError', 'InvalidOperation', $null)
            if ($Body) { $record.ErrorDetails = [System.Management.Automation.ErrorDetails]::new($Body) }
            return $record
        }

        function Set-Pushover { Set-Content -Path (Join-Path $env:MULTIPLEX_ROOT 'pushover.env') -Value "PUSHOVER_APP_TOKEN='app-secret'`nPUSHOVER_USER_KEY=user-secret"
            if (-not $IsWindows) { chmod 600 (Join-Path $env:MULTIPLEX_ROOT 'pushover.env') }
        }
    }

    BeforeEach {
        $env:MULTIPLEX_ROOT = Join-Path ([IO.Path]::GetTempPath()) "mx-jobs-$([guid]::NewGuid().ToString('N'))"
        New-Item -ItemType Directory -Path $env:MULTIPLEX_ROOT | Out-Null
        $script:Sent = [System.Collections.Generic.List[hashtable]]::new()
        Mock Invoke-RestMethod -ModuleName MultiplexJobs -ParameterFilter { $Uri -like 'https://api.pushover.net/*' } -MockWith {
            $script:Sent.Add($Body); [pscustomobject]@{ status = 1 }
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

        It 'has a timer that runs the job file the deploy installs, every hour' {
            $jobs = Join-Path $PSScriptRoot '..' 'deploy' 'linux' 'jobs'
            $service = Get-Content -Raw (Join-Path $jobs 'multiplex-secrets.service')
            $service -match '(?m)^ExecStart=/usr/bin/env pwsh -NoProfile -NonInteractive -File %h/multiplex/jobs/(\S+)$' | Should -BeTrue
            Test-Path (Join-Path $jobs $Matches[1]) | Should -BeTrue
            Get-Content -Raw (Join-Path $jobs 'multiplex-secrets.timer') | Should -Match '(?m)^OnCalendar=\*:30$'
        }

        It 'ends the run 1, saying why and without prompting, when its settings are wrong' {
            Set-Settings
            Set-Content (Join-Path $env:MULTIPLEX_ROOT 'jobs' 'secrets-sync.json') 'nonsense'
            $output = $null | pwsh -NoProfile -NonInteractive -File (Join-Path $PSScriptRoot '..' 'deploy' 'linux' 'jobs' 'Sync-MultiplexSecrets.ps1') 2>&1
            $LASTEXITCODE | Should -Be 1
            "$output" | Should -Match 'FAILED: .*must be'
        }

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
