#Requires -Version 7.0
#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0.0' }

# Behavior tests for the PowerShell side of the coverage pass (#306):
# `Invoke-HarCoverage`, and the tail step `Invoke-HarCapture` runs after the
# catalogue. What the pass COMPUTES is pinned by coverage.test.js; this pins how
# the two front doors run it.
#
#   NON-INTERACTIVE: stdin redirected -> no prompt, gaps.json written, exit 0.
#   THE PIPELINE: `Get-HarCapture <filter> | Invoke-HarCoverage` runs the pass
#   on EVERY piped capture, through the module command as well as the script.
#   A capture it cannot read is skipped with a warning, not a failure.
#   THE TAIL: a recording ends with gaps.json in its session directory; a pass
#   that fails is a warning, and the catalogue rows and the recorder's exit
#   code are unchanged.
#
# Every fixture is invented: no byte comes from a real capture.

BeforeAll {
    $script:RepoRoot   = Resolve-Path (Join-Path $PSScriptRoot '..') | Select-Object -ExpandProperty Path
    $script:CaptureDir = Join-Path $script:RepoRoot 'skills/web-api-discovery/scripts/capture'
    $script:CoveragePs1 = Join-Path $script:CaptureDir 'Invoke-HarCoverage.ps1'
    $script:InvokePs1  = Join-Path $script:CaptureDir 'Invoke-HarCapture.ps1'
    $script:ListPs1    = Join-Path $script:CaptureDir 'Get-HarCapture.ps1'
    $script:Pwsh       = (Get-Process -Id $PID).Path
    $script:RealNode   = (Get-Command node -CommandType Application | Select-Object -First 1).Source

    function script:New-FixtureCapture {
        param([Parameter(Mandatory)][string]$Root, [Parameter(Mandatory)][string]$Stamp)

        $dir = Join-Path $Root '.har-captures' | Join-Path -ChildPath 'www.flights.example.test' | Join-Path -ChildPath $Stamp
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
        [ordered]@{
            uri = 'https://www.flights.example.test/'; describe = 'search one one-way flight'
            sessionDir = $dir; startedUtc = '2026-01-02T10:00:00.000Z'; endedUtc = '2026-01-02T10:05:00.000Z'
            cdpEndpoint = 'http://127.0.0.1:1'; postProcess = @{}
        } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dir 'session.json') -Encoding utf8
        @{ log = @{ version = '1.2'; creator = @{ name = 'fixture'; version = '1' }; entries = @(
                    @{ startedDateTime = '2026-01-02T10:00:00.000Z'; time = 5; _resourceType = 'xhr'
                        request = @{ method = 'GET'; headers = @(); queryString = @()
                            url = 'https://www.flights.example.test/api/search?tripType=ONE_WAY&cabin=ECONOMY' }
                        response = @{ status = 200; headers = @(); content = @{ mimeType = 'application/json'; text = '{}' } } }) } } |
            ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $dir 'scrubbed.har') -Encoding utf8
        ConvertTo-Json -InputObject @(@{
                Action = 'get-api-search'; Description = 'Search flights'; Methods = @('GET'); EntryCount = 1
                Endpoints = @('www.flights.example.test/api/search'); Status = 'Observed' }) -Depth 5 |
            Set-Content -LiteralPath (Join-Path $dir 'catalogue.json') -Encoding utf8
        return $dir
    }
}

Describe 'Invoke-HarCoverage' {

    # CI IS SET for every case that is not about the question, so none of them
    # can stop at a prompt when the suite is run from a terminal.
    BeforeEach {
        $script:SavedCI = $env:CI
        $env:CI = 'true'
    }
    AfterEach {
        if ($null -ne $script:SavedCI) { $env:CI = $script:SavedCI } else { Remove-Item Env:CI -ErrorAction SilentlyContinue }
    }

    It 'with stdin redirected: asks nothing, writes gaps.json, exits 0' {
        $dir = New-FixtureCapture -Root (Join-Path $TestDrive 'redirected') -Stamp '2026-01-02-100000'
        $errFile = Join-Path $TestDrive 'redirected.err'
        Remove-Item Env:CI -ErrorAction SilentlyContinue  # this case is about stdin alone

        # A pick on stdin that nobody should read: a prompt would consume it.
        '1-2 ai' | & $script:Pwsh -NoProfile -NonInteractive -File $script:CoveragePs1 $dir 2> $errFile | Out-Null
        $LASTEXITCODE | Should -Be 0

        $gapsPath = Join-Path $dir 'gaps.json'
        $gapsPath | Should -Exist
        $gaps = Get-Content -LiteralPath $gapsPath -Raw | ConvertFrom-Json
        $gaps.prompted | Should -BeFalse
        $gaps.picks | Should -BeNullOrEmpty
        $gaps.notPromptedBecause | Should -Be 'stdin is not a terminal'
        @($gaps.deepen | Where-Object parameter -eq 'tripType').Count | Should -Be 1

        $err = Get-Content -LiteralPath $errFile -Raw
        $err | Should -Match 'Deepen what you did \(search one one-way flight\)'
        $err | Should -Match 'Not asking for picks'
        $err | Should -Not -Match 'Pick \(e\.g\.'
    }

    It 'runs on every capture piped from Get-HarCapture, through the module command too' {
        $root = Join-Path $TestDrive 'piped'
        $first = New-FixtureCapture -Root $root -Stamp '2026-01-02-100000'
        $second = New-FixtureCapture -Root $root -Stamp '2026-01-02-110000'
        # A capture this pass cannot read: no session.json.
        $imported = Join-Path $root '.har-captures/www.flights.example.test/2026-01-02-120000'
        New-Item -ItemType Directory -Path $imported -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $imported 'raw.mitm') -Value 'not-a-har'

        $module = Import-Module (Join-Path $script:RepoRoot 'WebApiDiscovery.psd1') -Force -PassThru
        try {
            $warnings = $null
            Get-HarCapture -Path (Join-Path $root '.har-captures') |
                Invoke-HarCoverage -WarningVariable warnings -WarningAction SilentlyContinue 2>$null
        }
        finally { Remove-Module $module }

        (Join-Path $first 'gaps.json') | Should -Exist
        (Join-Path $second 'gaps.json') | Should -Exist -Because 'a proxy without a process block binds only the last piped item'
        (Join-Path $imported 'gaps.json') | Should -Not -Exist
        @($warnings | Where-Object { "$_" -match 'not a capture the coverage pass can read' }).Count | Should -Be 1
    }
}

Describe 'Invoke-HarCapture ends with the coverage pass' {

    BeforeAll {
        # A STAND-IN RECORDER: `node` on PATH answers capture-har.js with the
        # one line of JSON a finished recording prints (exit 7, a catalogue over
        # advisory findings), and hands every other script -- coverage.js -- to
        # the real node.
        function script:Invoke-WithStubRecorder {
            param([Parameter(Mandatory)][string]$SessionDir, [Parameter(Mandatory)][string]$Work)

            $stubDir = Join-Path $Work 'stub'
            New-Item -ItemType Directory -Path $stubDir -Force | Out-Null
            $reportFile = Join-Path $stubDir 'report.json'
            @{ capture = 'complete'; sessionDir = $SessionDir; outputPath = $SessionDir
                cataloguePath = (Join-Path $SessionDir 'catalogue.json') } |
                ConvertTo-Json -Compress | Set-Content -LiteralPath $reportFile -Encoding ascii
            if ($IsWindows) {
                Set-Content -LiteralPath (Join-Path $stubDir 'node.cmd') -Encoding ascii -Value @(
                    '@echo off'
                    'if /i "%~nx1"=="capture-har.js" ('
                    "  type `"$reportFile`""
                    '  exit /b 7'
                    ')'
                    "`"$script:RealNode`" %*"
                    'exit /b %ERRORLEVEL%')
            }
            else {
                $stub = Join-Path $stubDir 'node'
                [System.IO.File]::WriteAllText($stub, (@(
                            '#!/bin/sh'
                            'case "$1" in'
                            "  *capture-har.js) cat '$reportFile'; exit 7;;"
                            'esac'
                            "exec '$script:RealNode' `"`$@`"") -join "`n") + "`n", [System.Text.UTF8Encoding]::new($false))
                & chmod +x $stub
            }
            $warnFile = Join-Path $Work 'warn.txt'
            $savedPath = $env:PATH
            $savedCI = $env:CI
            $env:PATH = $stubDir + [System.IO.Path]::PathSeparator + $savedPath
            $env:CI = 'true'
            try {
                $rows = @(& $script:InvokePs1 -Uri 'https://www.flights.example.test/' -Describe 'pester fixture' `
                        3> $warnFile 6> $null 2> $null)
                $code = $LASTEXITCODE
            }
            finally {
                $env:PATH = $savedPath
                if ($null -ne $savedCI) { $env:CI = $savedCI } else { Remove-Item Env:CI -ErrorAction SilentlyContinue }
            }
            return [pscustomobject]@{ Rows = $rows; Code = $code; Warnings = (Get-Content -LiteralPath $warnFile -Raw) }
        }
    }

    It 'writes gaps.json into the session directory, and keeps the rows and the recorder''s exit code' {
        $work = Join-Path $TestDrive 'tail'
        $dir = New-FixtureCapture -Root $work -Stamp '2026-01-02-100000'
        $result = Invoke-WithStubRecorder -SessionDir $dir -Work $work

        (Join-Path $dir 'gaps.json') | Should -Exist
        $result.Rows.Count | Should -Be 1
        $result.Rows[0].Action | Should -Be 'get-api-search'
        $result.Code | Should -Be 7 -Because 'the exit code is the recorder''s, whatever the coverage pass answered'
    }

    It 'a pass that fails is a warning naming the command to re-run it; nothing else changes' {
        $work = Join-Path $TestDrive 'tail-fails'
        $dir = New-FixtureCapture -Root $work -Stamp '2026-01-02-100000'
        Set-Content -LiteralPath (Join-Path $dir 'session.json') -Value 'not json'
        $result = Invoke-WithStubRecorder -SessionDir $dir -Work $work

        (Join-Path $dir 'gaps.json') | Should -Not -Exist
        $result.Warnings | Should -Match 'the coverage pass did not finish'
        $result.Warnings | Should -Match 'Invoke-HarCoverage'
        $result.Rows.Count | Should -Be 1
        $result.Code | Should -Be 7
    }
}
