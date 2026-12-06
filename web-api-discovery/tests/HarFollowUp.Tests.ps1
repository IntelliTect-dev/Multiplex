#Requires -Version 7.0
#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0.0' }

# Behavior tests for follow-up captures (#307), as Invoke-HarCapture runs them:
# the picks recorded at the coverage pass become captures of their own, linked
# to the capture they came from. What each follow-up IS -- its goal, where it
# starts -- is pinned by follow-up.test.js; this pins how they are run.
#
#   THE SAME WINDOW: with the capture browser still answering, every follow-up
#   attaches to it -- no --port, --profile or --browser, so nothing relaunches.
#   ME FIRST, BY HAND: a "me" pick records with no --ai; an "ai" pick is an -AI
#   run whose goal is the recorded action and its variations.
#   THE CHAIN: each follow-up's session.json names its parent, and
#   Get-HarCapture shows it. Their rows are emitted after the parent's, and the
#   exit code stays the parent recorder's.
#   NO PICKS, NO FOLLOW-UPS: a run that took no picks records nothing more.
#
# The recorder and the coverage pass are stand-ins (a `node` on PATH that hands
# capture-har.js and coverage.js to a script here); follow-up.js is real, and so
# is the browser endpoint it probes -- a loopback /json/version. Every fixture
# is invented: no byte comes from a real capture.

BeforeAll {
    $script:RepoRoot  = Resolve-Path (Join-Path $PSScriptRoot '..') | Select-Object -ExpandProperty Path
    $script:InvokePs1 = Join-Path $script:RepoRoot 'skills/web-api-discovery/scripts/capture/Invoke-HarCapture.ps1'
    $script:RealNode  = (Get-Command node -CommandType Application | Select-Object -First 1).Source

    # A BROWSER THAT ANSWERS: /json/version on loopback, on a port it chooses.
    $script:PortFile = Join-Path $TestDrive 'endpoint-port.txt'
    $server = @"
const http = require('http');
const s = http.createServer((q, r) => { r.writeHead(q.url === '/json/version' ? 200 : 404); r.end('{}'); });
s.listen(0, '127.0.0.1', () => require('fs').writeFileSync(process.argv[2], String(s.address().port)));
"@
    $serverJs = Join-Path $TestDrive 'endpoint.js'
    Set-Content -LiteralPath $serverJs -Value $server -Encoding utf8
    $script:Server = Start-Process -FilePath $script:RealNode -ArgumentList @("`"$serverJs`"", "`"$script:PortFile`"") -PassThru -NoNewWindow
    $deadline = (Get-Date).AddSeconds(15)
    while (-not (Test-Path -LiteralPath $script:PortFile) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 100 }
    $script:Endpoint = "http://127.0.0.1:$((Get-Content -LiteralPath $script:PortFile -Raw).Trim())"

    function script:New-FixtureCapture {
        param(
            [Parameter(Mandatory)][string]$Root,
            [Parameter(Mandatory)][string]$Stamp,
            [Parameter(Mandatory)][string]$CaptureId,
            [Parameter(Mandatory)][string]$Action,
            [string]$Endpoint = 'http://127.0.0.1:1',
            [object]$Picks
        )
        $dir = Join-Path $Root '.har-captures' | Join-Path -ChildPath 'www.flights.example.test' | Join-Path -ChildPath $Stamp
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
        [ordered]@{
            uri = 'https://www.flights.example.test/'; describe = 'search one one-way flight'; captureId = $CaptureId
            sessionDir = $dir; startedUtc = '2026-01-02T10:00:00.000Z'; endedUtc = '2026-01-02T10:05:00.000Z'
            cdpEndpoint = $Endpoint; postProcess = @{}
        } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dir 'session.json') -Encoding utf8
        ConvertTo-Json -InputObject @(@{
                Action = $Action; Description = 'invented'; Methods = @('GET'); EntryCount = 1
                Endpoints = @('www.flights.example.test/api/search'); Status = 'Observed' }) -Depth 5 |
            Set-Content -LiteralPath (Join-Path $dir 'catalogue.json') -Encoding utf8
        if ($Picks) {
            [ordered]@{
                version = 1; generatedUtc = '2026-01-02T10:06:00.000Z'
                deepen = @(
                    [ordered]@{ n = 1; title = 'Every option of cabin'; basis = 'parameter'; parameter = 'cabin'
                        detail = 'seen ECONOMY'; observed = @('ECONOMY'); options = @('BUSINESS', 'FIRST') },
                    [ordered]@{ n = 2; title = 'Error cases'; basis = 'checklist'; detail = 'no availability, an invalid input' })
                other = @()
                prompted = $true; picks = $Picks; earlierPicks = @()
            } | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $dir 'gaps.json') -Encoding utf8
        }
        return $dir
    }

    # THE STAND-INS. stub.js answers for capture-har.js (call k reports
    # sessionDir reports[k] and exits codes[k], and logs its argv) and for
    # coverage.js (picks for the parent only). Everything else is the real node.
    function script:Invoke-WithStubs {
        param(
            [Parameter(Mandatory)][string]$Work,
            [Parameter(Mandatory)][string[]]$Reports,
            [Parameter(Mandatory)][int[]]$Codes,
            [string]$PickedDir,
            [hashtable]$Extra = @{ Browser = 'Native' }
        )
        $stubDir = Join-Path $Work 'stub'
        New-Item -ItemType Directory -Path $stubDir -Force | Out-Null
        @{ reports = $Reports; codes = $Codes; pickedDir = $PickedDir } | ConvertTo-Json |
            Set-Content -LiteralPath (Join-Path $stubDir 'config.json') -Encoding utf8
        $stubJs = Join-Path $stubDir 'stub.js'
        Set-Content -LiteralPath $stubJs -Encoding utf8 -Value @'
const fs = require('fs');
const path = require('path');
const here = __dirname;
const config = JSON.parse(fs.readFileSync(path.join(here, 'config.json'), 'utf8'));
const [script, ...args] = process.argv.slice(2);
if (path.basename(script) === 'capture-har.js') {
    const log = path.join(here, 'recorder-calls.jsonl');
    fs.appendFileSync(log, JSON.stringify(args) + '\n');
    fs.appendFileSync(path.join(here, 'events.txt'), 'record\n');
    const k = fs.readFileSync(log, 'utf8').trim().split('\n').length - 1;
    const dir = config.reports[k];
    process.stdout.write(JSON.stringify({ capture: 'complete', sessionDir: dir, outputPath: dir,
        cataloguePath: path.join(dir, 'catalogue.json'), captureId: 'x' }) + '\n');
    process.exit(config.codes[k]);
}
fs.appendFileSync(path.join(here, 'events.txt'), 'coverage ' + path.basename(args[0]) + '\n');
const picked = config.pickedDir && path.resolve(args[0]) === path.resolve(config.pickedDir);
process.stdout.write(JSON.stringify({ picks: picked ? { ai: [{ n: 1 }], me: [{ n: 2 }] } : null }) + '\n');
process.exit(0);
'@
        if ($IsWindows) {
            Set-Content -LiteralPath (Join-Path $stubDir 'node.cmd') -Encoding ascii -Value @(
                '@echo off'
                'if /i "%~nx1"=="capture-har.js" goto stub'
                'if /i "%~nx1"=="coverage.js" goto stub'
                "`"$script:RealNode`" %*"
                'exit /b %ERRORLEVEL%'
                ':stub'
                "`"$script:RealNode`" `"$stubJs`" %*"
                'exit /b %ERRORLEVEL%')
        }
        else {
            $stub = Join-Path $stubDir 'node'
            [System.IO.File]::WriteAllText($stub, (@(
                        '#!/bin/sh'
                        'case "$1" in'
                        "  *capture-har.js|*coverage.js) exec '$script:RealNode' '$stubJs' `"`$@`";;"
                        'esac'
                        "exec '$script:RealNode' `"`$@`"") -join "`n") + "`n", [System.Text.UTF8Encoding]::new($false))
            & chmod +x $stub
        }
        $savedPath = $env:PATH
        $savedCI = $env:CI
        $env:PATH = $stubDir + [System.IO.Path]::PathSeparator + $savedPath
        $env:CI = 'true'
        try {
            $rows = @(& $script:InvokePs1 -Uri 'https://www.flights.example.test/' -Describe 'search one one-way flight' `
                    @Extra 3> (Join-Path $Work 'warn.txt') 6> (Join-Path $Work 'info.txt') 2> $null)
            $code = $LASTEXITCODE
        }
        finally {
            $env:PATH = $savedPath
            if ($null -ne $savedCI) { $env:CI = $savedCI } else { Remove-Item Env:CI -ErrorAction SilentlyContinue }
        }
        $callsFile = Join-Path $stubDir 'recorder-calls.jsonl'
        return [pscustomobject]@{
            Rows  = $rows
            Code  = $code
            Calls = @(Get-Content -LiteralPath $callsFile | ForEach-Object { , @($_ | ConvertFrom-Json) })
            Info  = (Get-Content -LiteralPath (Join-Path $Work 'info.txt') -Raw)
            Warnings = "$(Get-Content -LiteralPath (Join-Path $Work 'warn.txt') -Raw)"
            Events = @(Get-Content -LiteralPath (Join-Path $stubDir 'events.txt'))
        }
    }

    function script:Get-ArgValue {
        param([string[]]$Call, [string]$Name)
        $i = [Array]::IndexOf($Call, $Name)
        if ($i -lt 0) { return $null }
        return $Call[$i + 1]
    }
}

AfterAll {
    if ($script:Server -and -not $script:Server.HasExited) { Stop-Process -Id $script:Server.Id -Force -ErrorAction SilentlyContinue }
}

Describe 'Invoke-HarCapture runs the follow-ups the coverage pass picked' {

    It 'attaches each follow-up to the open capture browser, me first, and links each to its parent' {
        $work = Join-Path $TestDrive 'picked'
        $picks = [ordered]@{ raw = '1 ai 2 me'; ai = @(@{ n = 1; title = 'Every option of cabin' }); me = @(@{ n = 2; title = 'Error cases' }) }
        $parent = New-FixtureCapture -Root $work -Stamp '2026-01-02-100000' -CaptureId 'cap-parent' -Action 'search' -Endpoint $script:Endpoint -Picks $picks
        $me = New-FixtureCapture -Root $work -Stamp '2026-01-02-110000' -CaptureId 'cap-me' -Action 'search-errors'
        $ai = New-FixtureCapture -Root $work -Stamp '2026-01-02-120000' -CaptureId 'cap-ai' -Action 'search-cabins'

        $result = Invoke-WithStubs -Work $work -Reports @($parent, $me, $ai) -Codes @(7, 0, 0) -PickedDir $parent

        $result.Calls.Count | Should -Be 3 -Because 'the capture, then one follow-up per pick'
        foreach ($call in $result.Calls[1..2]) {
            Get-ArgValue -Call $call -Name '--attach' | Should -Be $script:Endpoint -Because 'the same window: no relaunch'
            $call | Should -Not -Contain '--port'
            $call | Should -Not -Contain '--profile'
            $call | Should -Not -Contain '--browser'
        }
        # me first, by hand
        $result.Calls[1] | Should -Not -Contain '--ai'
        Get-ArgValue -Call $result.Calls[1] -Name '--describe' | Should -Match 'Follow-up to search one one-way flight: Error cases'
        # then the -AI run, whose goal is the action and its variations
        $result.Calls[2] | Should -Contain '--ai'
        $goal = Get-ArgValue -Call $result.Calls[2] -Name '--describe'
        $goal | Should -Match 'search one one-way flight'
        $goal | Should -Match '\[BUSINESS\], \[FIRST\]'
        $goal | Should -Match 'print your variation plan and an estimate'

        foreach ($pair in @(@($me, 2, 'me'), @($ai, 1, 'ai'))) {
            $session = Get-Content -LiteralPath (Join-Path $pair[0] 'session.json') -Raw | ConvertFrom-Json
            $session.parentSession | Should -Be 'cap-parent'
            $session.followUp.n | Should -Be $pair[1]
            $session.followUp.kind | Should -Be $pair[2]
        }

        $listed = @(& (Join-Path $script:RepoRoot 'skills/web-api-discovery/scripts/capture/Get-HarCapture.ps1') -Path (Join-Path $work '.har-captures'))
        ($listed | Where-Object CaptureId -eq 'cap-ai').ParentSession | Should -Be 'cap-parent'
        ($listed | Where-Object CaptureId -eq 'cap-ai').FollowUp | Should -Be 'Every option of cabin'
        ($listed | Where-Object CaptureId -eq 'cap-parent').ParentSession | Should -BeNullOrEmpty

        $result.Rows.Action | Should -Be @('search', 'search-errors', 'search-cabins') -Because 'the follow-ups'' rows follow the capture''s'
        $result.Code | Should -Be 7 -Because 'the exit code is the capture''s own recorder''s'
        $result.Info | Should -Match 'Follow-up 1 of 2 -- item 2, me'
        $result.Warnings | Should -Not -Match 'follow-up|did not finish' -Because 'only the capture''s own exit-7 warning'
        # ONE LEVEL AT A TIME: both follow-ups are recorded before either asks
        # its own question.
        $result.Events | Should -Be @('record', 'coverage 2026-01-02-100000', 'record', 'record',
            'coverage 2026-01-02-110000', 'coverage 2026-01-02-120000')
    }

    It 'a follow-up that breaks is a warning: the capture keeps its rows and code, and the next follow-up runs' {
        $work = Join-Path $TestDrive 'broken'
        $picks = [ordered]@{ raw = '1 ai 2 me'; ai = @(@{ n = 1; title = 'Every option of cabin' }); me = @(@{ n = 2; title = 'Error cases' }) }
        $parent = New-FixtureCapture -Root $work -Stamp '2026-01-02-100000' -CaptureId 'cap-parent' -Action 'search' -Endpoint $script:Endpoint -Picks $picks
        $broken = New-FixtureCapture -Root $work -Stamp '2026-01-02-110000' -CaptureId 'cap-me' -Action 'unused'
        Set-Content -LiteralPath (Join-Path $broken 'catalogue.json') -Value 'not json'
        $ai = New-FixtureCapture -Root $work -Stamp '2026-01-02-120000' -CaptureId 'cap-ai' -Action 'search-cabins'

        $result = Invoke-WithStubs -Work $work -Reports @($parent, $broken, $ai) -Codes @(7, 0, 0) -PickedDir $parent

        $result.Calls.Count | Should -Be 3 -Because 'the second follow-up still runs'
        $result.Rows.Action | Should -Be @('search', 'search-cabins')
        $result.Code | Should -Be 7
        $result.Warnings | Should -Match 'follow-up 2 did not finish'
    }

    It 'an ai follow-up with no browser to attach to relaunches with this run''s -Port and -Profile, never -Isolated' {
        $work = Join-Path $TestDrive 'relaunch-ai'
        $picks = [ordered]@{ raw = '1 ai'; ai = @(@{ n = 1; title = 'Every option of cabin' }); me = @() }
        $parent = New-FixtureCapture -Root $work -Stamp '2026-01-02-100000' -CaptureId 'cap-parent' -Action 'search' -Picks $picks
        $ai = New-FixtureCapture -Root $work -Stamp '2026-01-02-120000' -CaptureId 'cap-ai' -Action 'search-cabins'

        $result = Invoke-WithStubs -Work $work -Reports @($parent, $ai) -Codes @(0, 0) -PickedDir $parent `
            -Extra @{ Port = 9444; Profile = 'invented-profile' }

        $call = $result.Calls[1]
        $call | Should -Contain '--ai'
        $call | Should -Not -Contain '--attach'
        $call | Should -Not -Contain '--isolated'
        $call | Should -Not -Contain '--browser'
        Get-ArgValue -Call $call -Name '--port' | Should -Be '9444'
        Get-ArgValue -Call $call -Name '--profile' | Should -Be 'invented-profile'
    }

    It 'launches its own browser when the capture browser has closed' {
        $work = Join-Path $TestDrive 'closed'
        $picks = [ordered]@{ raw = '2 me'; ai = @(); me = @(@{ n = 2; title = 'Error cases' }) }
        $parent = New-FixtureCapture -Root $work -Stamp '2026-01-02-100000' -CaptureId 'cap-parent' -Action 'search' -Picks $picks
        $me = New-FixtureCapture -Root $work -Stamp '2026-01-02-110000' -CaptureId 'cap-me' -Action 'search-errors'

        $result = Invoke-WithStubs -Work $work -Reports @($parent, $me) -Codes @(0, 0) -PickedDir $parent

        $result.Calls.Count | Should -Be 2
        $result.Calls[1] | Should -Not -Contain '--attach'
        Get-ArgValue -Call $result.Calls[1] -Name '--browser' | Should -Be 'native' -Because 'this run''s typed -Browser is how a by-hand follow-up relaunches'
        $result.Info | Should -Match 'capture browser is not open'
        (Get-Content -LiteralPath (Join-Path $me 'session.json') -Raw | ConvertFrom-Json).parentSession | Should -Be 'cap-parent'
    }

    It 'records nothing more when nothing was picked' {
        $work = Join-Path $TestDrive 'none'
        $parent = New-FixtureCapture -Root $work -Stamp '2026-01-02-100000' -CaptureId 'cap-parent' -Action 'search'

        $result = Invoke-WithStubs -Work $work -Reports @($parent) -Codes @(0)

        $result.Calls.Count | Should -Be 1
        $result.Rows.Count | Should -Be 1
        $result.Code | Should -Be 0
    }
}
