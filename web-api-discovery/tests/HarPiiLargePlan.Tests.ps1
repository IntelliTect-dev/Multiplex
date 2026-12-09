#Requires -Version 7.0
#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0.0' }

# Behavior test: planning typed-PII replacements for a capture with very many
# detections must not overflow the stack (#377). Delegates to the zero-dep
# `pii-large-plan.test.js` and asserts exit 0.

BeforeAll {
    $script:RepoRoot = Resolve-Path (Join-Path $PSScriptRoot '..\') | Select-Object -ExpandProperty Path
    $script:TestJs   = Join-Path $script:RepoRoot 'skills/web-api-discovery/scripts/har/pii-large-plan.test.js'
}

Describe 'typed-PII plan for a large capture' {
    It 'plans a replacement for every value without overflowing the stack' {
        $out = & node $script:TestJs 2>&1
        $LASTEXITCODE | Should -Be 0 -Because ($out -join "`n")
        ($out -join "`n") | Should -Match 'All pii-large-plan tests passed'
    }
}
