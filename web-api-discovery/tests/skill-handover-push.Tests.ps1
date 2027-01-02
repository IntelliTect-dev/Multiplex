#Requires -Version 7.0
#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0.0' }

# Behavior tests for issue #58 -- an AI session running a capture sends ONE
# push notification to the owner's phone when the recorder hands the browser
# to a person, and that notification NEVER carries the phone link or its token.
# The rule lives in SKILL.md, next to the rule for relaying the link.

BeforeAll {
    $script:RepoRoot  = Resolve-Path (Join-Path $PSScriptRoot '..\') | Select-Object -ExpandProperty Path
    $script:SkillPath = Join-Path $script:RepoRoot 'skills/web-api-discovery/SKILL.md'
    $script:SkillText = Get-Content -LiteralPath $script:SkillPath -Raw
    # The push rule: from its bold lead-in to the end of its paragraph.
    if ($script:SkillText -match '(?s)\*\*On a hand-over, an AI session sends one push notification\*\*(.*?)(?=\n\s*\n|\n  `HAR_CAPTURE_TAILSCALE`)') {
        # One line, no emphasis: the prose wraps wherever it wraps.
        $script:PushRule = ($Matches[1] -replace '\*\*', '') -replace '\s+', ' '
    } else {
        $script:PushRule = $null
    }
}

Describe 'web-api-discovery SKILL.md hand-over push (issue #58)' {

    It 'states the push rule' {
        $script:PushRule | Should -Not -BeNullOrEmpty -Because 'an AI session must be told to notify the phone on a hand-over'
    }

    It 'sits next to the rule for relaying the phone link' {
        $relay = $script:SkillText.IndexOf('never opens, fetches or')
        $push  = $script:SkillText.IndexOf('**On a hand-over, an AI session sends one push notification**')
        $relay | Should -BeGreaterThan 0
        $push  | Should -BeGreaterThan $relay
        ($push - $relay) | Should -BeLessThan 400 -Because 'the two rules are read together'
    }

    It 'never puts the phone link or its token in the notification' {
        $script:PushRule | Should -Match '(?i)never (carries|includes|contains) the phone link or its token'
    }

    It 'sends one per hand-over, and none for pauses or resumes' {
        $script:PushRule | Should -Match '(?i)\bone per hand-over\b'
        $script:PushRule | Should -Match '(?i)none for a pause or a resume'
    }

    It 'keeps the notification to one short line that leads with what to do and names the site and the check' {
        $script:PushRule | Should -Match '(?i)one line, under 200 characters'
        $script:PushRule | Should -Match '(?i)site''s origin'
        $script:PushRule | Should -Match '(?i)kind of check'
    }

    It 'changes nothing when there is no notification tool, and the recorder itself sends none' {
        $script:PushRule | Should -Match '(?i)without a notification tool'
        $script:PushRule | Should -Match '(?i)recorder itself sends no notification'
    }
}
