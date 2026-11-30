#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0' }
# Tests for adding and removing providers (#186): Multiplex.Providers.psm1, Add-MultiplexProvider.ps1 and
# Remove-MultiplexProvider.ps1. The check the scripts rely on (the server's --check-providers) is faked by step,
# except in the last block, which runs the real server build from tests/Multiplex.Tests when it has been built.
BeforeAll {
    Import-Module (Join-Path $PSScriptRoot 'Multiplex.Providers.psm1') -Force

    # A built provider folder, as dotnet publish leaves it.
    function New-ProviderFolder([string] $Parent, [string] $Name = 'polarsteps', [string] $Assembly = 'Multiplex.Polarsteps') {
        $folder = New-Item -ItemType Directory -Force -Path (Join-Path $Parent $Name)
        Set-Content -LiteralPath (Join-Path $folder "$Assembly.deps.json") -Value '{}'
        Set-Content -LiteralPath (Join-Path $folder "$Assembly.dll") -Value 'not really'
        $folder.FullName
    }

    # What --check-providers prints for a server with these providers.
    function New-Report([string[]] $Lines) { (@('Providers (installed ones from /providers):') + ($Lines | ForEach-Object { "  $_" })) -join "`n" }
}

Describe 'Get-MultiplexProviderFolderProblem' {
    It 'accepts a folder holding one built provider' {
        Get-MultiplexProviderFolderProblem -Path (New-ProviderFolder $TestDrive 'ok') | Should -BeNullOrEmpty
    }

    It 'refuses a folder that does not exist' {
        Get-MultiplexProviderFolderProblem -Path (Join-Path $TestDrive 'nowhere') | Should -Match 'is not a folder'
    }

    It 'refuses a folder without a built provider' {
        $empty = New-Item -ItemType Directory -Path (Join-Path $TestDrive 'empty')
        Get-MultiplexProviderFolderProblem -Path $empty.FullName | Should -Match 'no \*\.deps\.json'
    }

    It 'refuses a folder with two built providers' {
        $two = New-ProviderFolder $TestDrive 'two' 'One'
        Set-Content -LiteralPath (Join-Path $two 'Two.deps.json') -Value '{}'
        Get-MultiplexProviderFolderProblem -Path $two | Should -Match '2 \*\.deps\.json'
    }

    It 'refuses a built provider without its assembly' {
        $folder = New-ProviderFolder $TestDrive 'nodll'
        Remove-Item -LiteralPath (Join-Path $folder 'Multiplex.Polarsteps.dll')
        Get-MultiplexProviderFolderProblem -Path $folder | Should -Match 'Multiplex\.Polarsteps\.dll'
    }

    It 'refuses the name of the file that records removed built-in providers' {
        Get-MultiplexProviderFolderProblem -Path (New-ProviderFolder $TestDrive 'providers.json') | Should -Match 'providers\.json'
    }

    It 'refuses a folder name a provider folder cannot have' {
        Get-MultiplexProviderFolderProblem -Path (New-ProviderFolder $TestDrive '.hidden') | Should -Match 'name'
    }
}

Describe 'Set-MultiplexProviderRemoved' {
    It 'records a removed built-in provider, once' {
        $json = Set-MultiplexProviderRemoved -Json '' -Name 'amazon' -Removed $true
        $json = Set-MultiplexProviderRemoved -Json $json -Name 'amazon' -Removed $true
        (ConvertFrom-Json $json).Disabled | Should -Be @('amazon')
    }

    It 'adds a removed built-in provider back' {
        $json = Set-MultiplexProviderRemoved -Json '{ "Disabled": [ "amazon", "linkedin" ] }' -Name 'amazon' -Removed $false
        @((ConvertFrom-Json $json).Disabled) | Should -Be @('linkedin')
    }
}

Describe 'Test-MultiplexProviderReport' {
    BeforeAll {
        $script:Report = New-Report @('built in: tripit', 'built in: google-flights', "installed 'polarsteps': polarsteps (Beta)", 'removed: amazon')
    }

    It 'finds an installed provider' { Test-MultiplexProviderReport -Report $Report -Name 'polarsteps' -Expect Installed | Should -BeTrue }
    It 'finds a built-in provider served' { Test-MultiplexProviderReport -Report $Report -Name 'google-flights' -Expect BuiltIn | Should -BeTrue }
    It 'finds a built-in provider removed' { Test-MultiplexProviderReport -Report $Report -Name 'amazon' -Expect Removed | Should -BeTrue }
    It 'does not take a removed provider for a served one' { Test-MultiplexProviderReport -Report $Report -Name 'amazon' -Expect BuiltIn | Should -BeFalse }
    It 'does not take part of a name for the name' { Test-MultiplexProviderReport -Report $Report -Name 'google' -Expect BuiltIn | Should -BeFalse }
    It 'knows an installed provider is gone' { Test-MultiplexProviderReport -Report $Report -Name 'facebook' -Expect Absent | Should -BeTrue }
    It 'knows an installed provider is still there' { Test-MultiplexProviderReport -Report $Report -Name 'polarsteps' -Expect Absent | Should -BeFalse }
}

Describe 'Invoke-MultiplexProviderChange (this PC)' {
    BeforeEach {
        $script:Providers = Join-Path $TestDrive "providers-$([guid]::NewGuid().ToString('N'))"
        New-ProviderFolder $Providers 'existing' 'Multiplex.Existing' | Out-Null
        $script:Events = [System.Collections.Generic.List[string]]::new()
        $script:Stop = { $script:Events.Add("stop:$(@(Get-ChildItem -LiteralPath $Providers -Directory -ErrorAction SilentlyContinue).Name -join ',')") }
        $script:Start = { $script:Events.Add("start:$(@(Get-ChildItem -LiteralPath $Providers -Directory).Name -join ',')") }
        $script:Checked = $null
    }

    It 'installs a provider, checks the new set with the server, swaps it in and restarts the server' {
        $source = New-ProviderFolder $TestDrive 'polarsteps'
        $check = { param($Staging) $script:Checked = @(Get-ChildItem -LiteralPath $Staging -Directory | ForEach-Object Name); [pscustomobject]@{ ExitCode = 0; Output = (New-Report @("installed 'existing': existing", "installed 'polarsteps': polarsteps (Beta)")) } }

        $report = Invoke-MultiplexProviderChange -ProvidersDir $Providers -Name 'polarsteps' -Expect Installed -Check $check -StopServer $Stop -StartServer $Start -Change {
            param($Staging) Copy-Item -LiteralPath $source -Destination (Join-Path $Staging 'polarsteps') -Recurse
        }

        $Checked | Should -Be @('existing', 'polarsteps')
        Test-Path (Join-Path $Providers 'polarsteps' 'Multiplex.Polarsteps.dll') | Should -BeTrue
        Test-Path (Join-Path $Providers 'existing') | Should -BeTrue
        Test-Path "$Providers.next" | Should -BeFalse
        Test-Path "$Providers.old" | Should -BeFalse
        # The server is stopped before its folder is swapped (it may hold a provider's files open), and started after.
        $Events | Should -Be @('stop:existing', 'start:existing,polarsteps')
        $report | Should -Match "installed 'polarsteps'"
    }

    It 'changes nothing and restarts nothing when the server refuses the new set, and says why' {
        $check = { param($Staging) [pscustomobject]@{ ExitCode = 1; Output = "Multiplex cannot start: a provider does not fit.`n- provider 'polarsteps': tool 'list' does not start with 'polarsteps_'" } }

        { Invoke-MultiplexProviderChange -ProvidersDir $Providers -Name 'polarsteps' -Expect Installed -Check $check -StopServer $Stop -StartServer $Start -Change {
                param($Staging) New-ProviderFolder $Staging 'polarsteps' | Out-Null
            } } | Should -Throw "*does not start with 'polarsteps_'*nothing was changed*"

        Test-Path (Join-Path $Providers 'polarsteps') | Should -BeFalse
        Test-Path "$Providers.next" | Should -BeFalse
        $Events | Should -BeNullOrEmpty
    }

    It 'changes nothing when the server does not report the change it was asked for' {
        $check = { param($Staging) [pscustomobject]@{ ExitCode = 0; Output = (New-Report @('built in: tripit')) } }

        { Invoke-MultiplexProviderChange -ProvidersDir $Providers -Name 'nosuch' -Expect Removed -Check $check -StopServer $Stop -StartServer $Start -Change {
                param($Staging) Set-Content -LiteralPath (Join-Path $Staging 'providers.json') -Value '{ "Disabled": [ "nosuch" ] }'
            } } | Should -Throw "*no built-in provider named 'nosuch'*"

        Test-Path (Join-Path $Providers 'providers.json') | Should -BeFalse
        $Events | Should -BeNullOrEmpty
    }

    It 'puts the previous set back when the server does not come up with the new one' {
        $check = { param($Staging) [pscustomobject]@{ ExitCode = 0; Output = (New-Report @("installed 'existing': existing", "installed 'polarsteps': polarsteps")) } }

        { Invoke-MultiplexProviderChange -ProvidersDir $Providers -Name 'polarsteps' -Expect Installed -Check $check -StopServer $Stop -StartServer $Start `
                -Healthy { $false } -Change { param($Staging) New-ProviderFolder $Staging 'polarsteps' | Out-Null } } |
            Should -Throw '*did not come up*previous providers were put back*'

        @(Get-ChildItem -LiteralPath $Providers -Directory).Name | Should -Be @('existing')
        Test-Path "$Providers.old" | Should -BeFalse
        $Events | Should -Be @('stop:existing', 'start:existing,polarsteps', 'stop:existing,polarsteps', 'start:existing')
    }

    It 'starts the server again, with its folder as it was, when the folder cannot be moved aside' {
        # On Windows a terminal or an Explorer window open in the folder makes the move fail.
        Mock Move-Item -ModuleName Multiplex.Providers -ParameterFilter { $Destination -like '*.old' } { throw 'The process cannot access the file because it is being used by another process.' }
        $check = { param($Staging) [pscustomobject]@{ ExitCode = 0; Output = (New-Report @("installed 'existing': existing", "installed 'polarsteps': polarsteps")) } }

        { Invoke-MultiplexProviderChange -ProvidersDir $Providers -Name 'polarsteps' -Expect Installed -Check $check -StopServer $Stop -StartServer $Start `
                -Change { param($Staging) New-ProviderFolder $Staging 'polarsteps' | Out-Null } } | Should -Throw '*being used by another process*'

        @(Get-ChildItem -LiteralPath $Providers -Directory).Name | Should -Be @('existing')
        Test-Path "$Providers.next" | Should -BeFalse
        $Events | Should -Be @('stop:existing', 'start:existing')
    }

    It 'starts from an empty set when no provider was ever installed' {
        $fresh = Join-Path $TestDrive "fresh-$([guid]::NewGuid().ToString('N'))"
        $check = { param($Staging) [pscustomobject]@{ ExitCode = 0; Output = (New-Report @('removed: amazon')) } }

        Invoke-MultiplexProviderChange -ProvidersDir $fresh -Name 'amazon' -Expect Removed -Check $check -StopServer $Stop -StartServer $Start -Change {
            param($Staging) Set-Content -LiteralPath (Join-Path $Staging 'providers.json') -Value '{ "Disabled": [ "amazon" ] }'
        } | Out-Null

        (Get-Content -Raw (Join-Path $fresh 'providers.json') | ConvertFrom-Json).Disabled | Should -Be @('amazon')
    }
}

Describe 'Invoke-MultiplexLinuxProviderChange (the Linux server)' {
    BeforeAll {
        # A fake server, answering by step like Deploy-MultiplexLinux.Tests.ps1's.
        function New-FakeProviderServer {
            param([string] $State = 'installed=no', [int] $CheckExit = 0, [string] $CheckOutput, [bool] $Healthy = $true,
                [string] $Image = "MULTIPLEX_IMAGE=multiplex-server:20261130-0900-abc1234")
            $server = [pscustomobject]@{
                Steps = [System.Collections.Generic.List[string]]::new()
                Scripts = [System.Collections.Generic.List[string]]::new()
                Uploads = [System.Collections.Generic.List[string]]::new()
            }
            $remote = {
                param([string] $Script)
                $step = if ($Script -match '(?m)^# step: (\S+)') { $Matches[1] }
                $server.Steps.Add($step)
                $server.Scripts.Add($Script)
                switch ($step) {
                    'providers-state' { return [pscustomobject]@{ ExitCode = 0; Output = "$Image`n$State" } }
                    'providers-check' { return [pscustomobject]@{ ExitCode = $CheckExit; Output = $CheckOutput } }
                    'health' { return [pscustomobject]@{ ExitCode = ($Healthy ? 0 : 1); Output = '' } }
                    default { return [pscustomobject]@{ ExitCode = 0; Output = '' } }
                }
            }.GetNewClosure()
            $upload = { param([string] $LocalFile, [string] $RemotePath) $server.Uploads.Add($RemotePath) }.GetNewClosure()
            $server | Add-Member -NotePropertyName Remote -NotePropertyValue $remote
            $server | Add-Member -NotePropertyName Upload -NotePropertyValue $upload
            $server
        }
    }

    It 'uploads the provider, checks it with the image the server runs, then swaps it in and restarts the server' {
        $server = New-FakeProviderServer -CheckOutput (New-Report @("installed 'polarsteps': polarsteps (Beta)"))

        Invoke-MultiplexLinuxProviderChange -Remote $server.Remote -Upload $server.Upload -Action Add -Name 'polarsteps' `
            -Folder (New-ProviderFolder $TestDrive 'polarsteps') -HealthTimeout ([TimeSpan]::FromSeconds(5)) -PollInterval ([TimeSpan]::Zero) | Out-Null

        $server.Uploads | Should -Be @('multiplex/incoming-provider.tgz')
        $server.Steps | Should -Be @('providers-state', 'providers-stage', 'providers-check', 'providers-swap', 'health', 'providers-cleanup')
        $server.Scripts[5] | Should -Match "rm -rf 'multiplex/providers.old'"
        $server.Scripts[2] | Should -Match '--check-providers'
        $server.Scripts[2] | Should -Match 'providers\.next:/providers:ro'
        $server.Scripts[3] | Should -Match 'docker compose up -d --force-recreate multiplex'
    }

    It 'leaves the running server alone when the check fails' {
        $server = New-FakeProviderServer -CheckExit 1 -CheckOutput "- provider 'polarsteps': it needs Multiplex.Hosting 2.0.0.0"

        { Invoke-MultiplexLinuxProviderChange -Remote $server.Remote -Upload $server.Upload -Action Add -Name 'polarsteps' `
                -Folder (New-ProviderFolder $TestDrive 'polarsteps2' ) } | Should -Throw '*Multiplex.Hosting 2.0.0.0*nothing was changed*'

        $server.Steps | Should -Not -Contain 'providers-swap'
        $server.Steps[-1] | Should -Be 'providers-cleanup'
    }

    It 'puts the previous set back and restarts the server with it when the server does not come up' {
        $server = New-FakeProviderServer -Healthy $false -CheckOutput (New-Report @("installed 'polarsteps': polarsteps (Beta)"))

        { Invoke-MultiplexLinuxProviderChange -Remote $server.Remote -Upload $server.Upload -Action Add -Name 'polarsteps' `
                -Folder (New-ProviderFolder $TestDrive 'polarsteps3') -HealthTimeout ([TimeSpan]::Zero) -PollInterval ([TimeSpan]::Zero) } |
            Should -Throw '*did not answer /healthz*previous providers were put back*'

        $server.Steps[-1] | Should -Be 'providers-rollback'
        $server.Scripts[-1] | Should -Match "mv 'multiplex/providers.old' 'multiplex/providers'"
        $server.Scripts[-1] | Should -Match 'docker compose up -d --force-recreate multiplex'
        # The previous set is kept until the server answers, never deleted at the swap.
        $server.Scripts[$server.Steps.IndexOf('providers-swap')] | Should -Not -Match "mv 'multiplex/providers.next' 'multiplex/providers'\s*\r?\n\s*rm -rf 'multiplex/providers.old'"
        $server.Steps | Should -Not -Contain 'providers-cleanup'
    }

    It 'says so when putting the previous set back fails too' {
        $server = New-FakeProviderServer -Healthy $false -CheckOutput (New-Report @("installed 'polarsteps': polarsteps (Beta)"))
        $failingRollback = { param([string] $Script) if ($Script -match '# step: providers-rollback') { return [pscustomobject]@{ ExitCode = 255; Output = 'Connection closed' } }; & $server.Remote $Script }.GetNewClosure()

        { Invoke-MultiplexLinuxProviderChange -Remote $failingRollback -Upload $server.Upload -Action Add -Name 'polarsteps' `
                -Folder (New-ProviderFolder $TestDrive 'polarsteps4') -HealthTimeout ([TimeSpan]::Zero) -PollInterval ([TimeSpan]::Zero) } |
            Should -Throw '*could not put the previous providers back*providers.old*'
    }

    It 'accepts an image pinned by digest' {
        $server = New-FakeProviderServer -Image 'MULTIPLEX_IMAGE=multiplex-server@sha256:0123abcd' -CheckOutput (New-Report @('removed: amazon'))

        Invoke-MultiplexLinuxProviderChange -Remote $server.Remote -Upload $server.Upload -Action Remove -Name 'amazon' -PollInterval ([TimeSpan]::Zero) | Out-Null

        $server.Scripts[2] | Should -Match "'multiplex-server@sha256:0123abcd' /app/Multiplex.Web.dll"
    }

    It 'reads the server''s state even when ssh prints a warning first, and checks with the image the server runs' {
        $server = New-FakeProviderServer -State "Warning: Permanently added 'box' to the list of known hosts.`ninstalled=yes" `
            -CheckOutput (New-Report @('built in: tripit'))

        Invoke-MultiplexLinuxProviderChange -Remote $server.Remote -Upload $server.Upload -Action Remove -Name 'polarsteps' -PollInterval ([TimeSpan]::Zero) | Out-Null

        $server.Scripts[1] | Should -Match "rm -rf 'multiplex/providers.next/polarsteps'"
        $server.Scripts[2] | Should -Match "'multiplex-server:20261130-0900-abc1234' /app/Multiplex.Web.dll --check-providers"
    }

    It 'stops before changing anything when the server runs no Multiplex image' {
        $server = New-FakeProviderServer -Image 'MULTIPLEX_IMAGE=' -CheckOutput ''

        { Invoke-MultiplexLinuxProviderChange -Remote $server.Remote -Upload $server.Upload -Action Remove -Name 'amazon' } |
            Should -Throw '*Deploy-MultiplexLinux.ps1*'
        $server.Steps | Should -Be @('providers-state')
    }

    It 'recovers the providers folder from an interrupted swap, and lets the server''s user read it' {
        $server = New-FakeProviderServer -CheckOutput (New-Report @('removed: amazon'))

        Invoke-MultiplexLinuxProviderChange -Remote $server.Remote -Upload $server.Upload -Action Remove -Name 'amazon' -PollInterval ([TimeSpan]::Zero) | Out-Null

        $server.Scripts[0] | Should -Match "\[ ! -d 'multiplex/providers' \] && \[ -d 'multiplex/providers.old' \] && mv 'multiplex/providers.old' 'multiplex/providers'"
        $server.Scripts[1] | Should -Match "chmod 755 'multiplex/providers.next'"
    }

    It 'removes an installed provider by its folder' {
        $server = New-FakeProviderServer -State 'installed=yes' -CheckOutput (New-Report @('built in: tripit'))

        Invoke-MultiplexLinuxProviderChange -Remote $server.Remote -Upload $server.Upload -Action Remove -Name 'polarsteps' -PollInterval ([TimeSpan]::Zero) | Out-Null

        $server.Uploads | Should -BeNullOrEmpty
        $server.Scripts[1] | Should -Match "rm -rf 'multiplex/providers.next/polarsteps'"
    }

    It 'removes a built-in provider by recording it, readable by the server' {
        $server = New-FakeProviderServer -State "installed=no`n{ `"Disabled`": [ `"linkedin`" ] }" -CheckOutput (New-Report @('removed: amazon', 'removed: linkedin'))

        Invoke-MultiplexLinuxProviderChange -Remote $server.Remote -Upload $server.Upload -Action Remove -Name 'amazon' -PollInterval ([TimeSpan]::Zero) | Out-Null

        $server.Scripts[1] -match "printf '%s' '([A-Za-z0-9+/=]+)' \| base64 -d > 'multiplex/providers.next/providers.json'" | Should -BeTrue
        $written = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($Matches[1])) | ConvertFrom-Json
        @($written.Disabled) | Should -Be @('amazon', 'linkedin')
        $server.Scripts[1] | Should -Match "chmod 644 'multiplex/providers.next/providers.json'"
    }
}

Describe 'Invoke-MultiplexProviderCheck with the real server build' -Skip:(-not (Test-Path (Join-Path $PSScriptRoot '..' 'tests' 'Multiplex.Tests' 'bin' 'Debug' 'net10.0' 'Multiplex.Web.dll'))) {
    BeforeAll {
        $script:App = (Resolve-Path (Join-Path $PSScriptRoot '..' 'tests' 'Multiplex.Tests' 'bin' 'Debug' 'net10.0')).Path
    }

    It 'accepts the fake provider and lists it' {
        $result = Invoke-MultiplexProviderCheck -App $App -ProvidersDir (Join-Path $App 'test-providers' 'good')
        $result.ExitCode | Should -Be 0
        Test-MultiplexProviderReport -Report $result.Output -Name 'fake' -Expect Installed | Should -BeTrue
    }

    It 'refuses the provider that breaks the rules, saying why' {
        $result = Invoke-MultiplexProviderCheck -App $App -ProvidersDir (Join-Path $App 'test-providers' 'bad')
        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match "tool 'echo' does not start with 'bad_'"
    }
}

Describe 'Invoke-MultiplexProviderCommand on this PC, with the real server build' -Skip:(-not (Test-Path (Join-Path $PSScriptRoot '..' 'tests' 'Multiplex.Tests' 'bin' 'Debug' 'net10.0' 'Multiplex.Web.dll'))) {
    BeforeAll {
        $script:Build = (Resolve-Path (Join-Path $PSScriptRoot '..' 'tests' 'Multiplex.Tests' 'bin' 'Debug' 'net10.0')).Path
        # An install whose app folder is the test build, and which has no scheduled task to restart.
        $script:Root = Join-Path $TestDrive 'install'
        New-Item -ItemType Directory -Path $Root | Out-Null
        New-Item -ItemType SymbolicLink -Path (Join-Path $Root 'app') -Target $Build | Out-Null
        $script:Fake = Join-Path $Build 'test-providers' 'good' 'fake'
    }

    It 'installs a provider, then removes it' {
        $added = Invoke-MultiplexProviderCommand -Action Add -Name 'fake' -Folder $Fake -Root $Root -WarningAction SilentlyContinue
        $added | Should -Match "installed 'fake': fake \(Beta\)"
        Test-Path (Join-Path $Root 'providers' 'fake' 'Multiplex.FakeProvider.dll') | Should -BeTrue

        Invoke-MultiplexProviderCommand -Action Remove -Name 'fake' -Root $Root -WarningAction SilentlyContinue | Out-Null
        Test-Path (Join-Path $Root 'providers' 'fake') | Should -BeFalse
    }

    It 'removes a built-in provider so it stays off, then adds it back' {
        $removed = Invoke-MultiplexProviderCommand -Action Remove -Name 'amazon' -Root $Root -WarningAction SilentlyContinue
        $removed | Should -Match 'removed: amazon'
        (Get-Content -Raw (Join-Path $Root 'providers' 'providers.json') | ConvertFrom-Json).Disabled | Should -Be @('amazon')

        $back = Invoke-MultiplexProviderCommand -Action Add -Name 'amazon' -Root $Root -WarningAction SilentlyContinue
        $back | Should -Match 'built in: amazon'
    }

    It 'refuses to remove a provider that does not exist, changing nothing' {
        { Invoke-MultiplexProviderCommand -Action Remove -Name 'nosuch' -Root $Root -WarningAction SilentlyContinue } |
            Should -Throw "*no built-in provider named 'nosuch'*"
    }

    It 'refuses a provider the server does not accept, changing nothing' {
        { Invoke-MultiplexProviderCommand -Action Add -Name 'bad' -Folder (Join-Path $Build 'test-providers' 'bad' 'bad') -Root $Root -WarningAction SilentlyContinue } |
            Should -Throw "*tool 'echo' does not start with 'bad_'*nothing was changed*"
        Test-Path (Join-Path $Root 'providers' 'bad') | Should -BeFalse
    }
}
