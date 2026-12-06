#!/usr/bin/env pwsh
#Requires -Version 7.0

<#
.SYNOPSIS
    List what a capture missed: variations of what was recorded, and features
    of the site nothing has recorded yet.

.DESCRIPTION
    The coverage pass (#306). Invoke-HarCapture runs it after every recording,
    once the catalogue exists; this command runs it on a capture made earlier:

        Get-HarCapture .har-captures/www.example.com | Invoke-HarCoverage

    A capture records exactly what the operator did, and that is usually
    narrow. The pass prints two numbered lists and writes them to gaps.json in
    the capture's directory:

      Deepen what you did   variations of the recorded action -- the discovery
                            checklist (discovery-checklist.md) applied to each
                            request parameter the capture observed and each
                            form control on the pages used: other values, every
                            option, paging, error cases.
      Other features        features of the site with no row in this capture's
                            catalogue or the host's committed one,
                            docs/har-reference/<host>/catalogue.json.

    THE SITE IS READ ONLY WHEN ITS BROWSER IS STILL OPEN. -Browser Native and
    -Attach leave the capture browser running; the pass reads the controls and
    navigation of each of its tabs on the capture's site -- read-only: no
    click, no navigation, no form input, no value anyone typed -- and then
    detaches, leaving the browser as it was. When no browser answers at the
    capture's endpoint, the lists come from the catalogues and the observed
    request parameters alone, and the run says so.

    NEVER THE RAW CAPTURE. raw.har, raw.ndjson and agent-stream.jsonl carry
    live session cookies and are not opened. Request parameters are read from
    scrubbed.har, and only their names and short, choice-like values are kept.

    AT A TERMINAL it then asks which items to pursue:

        Pick (e.g. "1-8 ai  10 me"; numbers alone mean ai), or Enter to skip:

    and records the answer in gaps.json for the follow-up capture to consume.
    It never drives anything itself.

    WITHOUT ONE -- stdin redirected or piped, or CI set -- nothing is asked:
    gaps.json is written, the lists are printed, and it says why it did not
    ask.

    Nothing is written to the success stream; the lists go to the console and
    the data is gaps.json.

.PARAMETER Path
    The capture's directory -- what Get-HarCapture reports as Path, which is
    how a piped capture binds to it.

.EXAMPLE
    Get-HarCapture .har-captures/www.example.com | Invoke-HarCoverage

    Every capture of one site, each with its own gaps.json.

.EXAMPLE
    Invoke-HarCoverage .har-captures/www.example.com/2026-01-02-143000

    One capture, by its directory.

.EXAMPLE
    Get-HarCapture | Where-Object { $_.RunId -and $_.RunId -eq $run } | Invoke-HarCoverage

    One run's captures.
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0, ValueFromPipelineByPropertyName)]
    [string]$Path
)

begin {
    $ErrorActionPreference = 'Stop'
    $PSNativeCommandUseErrorActionPreference = $false
    if (-not $PSBoundParameters.ContainsKey('InformationAction')) {
        $InformationPreference = 'Continue'
    }
    $coverageJs = Join-Path $PSScriptRoot 'coverage.js'
    $nodeMissing = -not (Get-Command node -ErrorAction SilentlyContinue)
    $failed = $false
    # -NonInteractive is honoured with stdin closed: the pass then sees no
    # terminal to ask on, even when one is attached.
    $nonInteractive = [Environment]::GetCommandLineArgs() -contains '-NonInteractive'
}

process {
    if ($nodeMissing) {
        Write-Error 'node not found on PATH -- install Node.js >= 18 to run the coverage pass.' -ErrorAction Continue
        $failed = $true
        return
    }
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) {
        Write-Error "no capture directory at $Path" -ErrorAction Continue
        $failed = $true
        return
    }
    $directory = (Resolve-Path -LiteralPath $Path).ProviderPath

    # stdout is the pass's one line of JSON; its lists, and the question, are on
    # stderr and reach the console as they are written. stdin is the console's,
    # so the pass itself decides whether a person is there to answer.
    $report = if ($nonInteractive) { $null | & node $coverageJs $directory } else { & node $coverageJs $directory }
    $code = $LASTEXITCODE
    if ($code -eq 3) {
        Write-Warning "$directory is not a capture the coverage pass can read -- the reason is above. Skipped."
        return
    }
    if ($code -ne 0) {
        Write-Error "the coverage pass failed for $directory (exit $code)." -ErrorAction Continue
        $failed = $true
        return
    }
    Write-Verbose "coverage: $report"
}

end {
    if ($failed) { exit 1 }
}
