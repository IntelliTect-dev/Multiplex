#Requires -Version 7.0
#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0.0' }

# Tab completion for Invoke-HarCapture -Profile (#419): the fixed choices, the
# named profiles, and the Google account of every signed-in Chrome profile.
# LOCALAPPDATA points at a synthetic folder, so no real profile is read.

BeforeAll {
    $script:Front = Join-Path $PSScriptRoot '..' 'skills' 'web-api-discovery' 'scripts' 'capture' 'Invoke-HarCapture.ps1' |
        Resolve-Path | Select-Object -ExpandProperty Path

    function script:Get-ProfileCompletion([string]$Typed) {
        $line = "& '$script:Front' -Profile $Typed"
        (TabExpansion2 -inputScript $line -cursorColumn $line.Length).CompletionMatches.CompletionText
    }

    function script:New-ChromeUserData([string]$Dir, [hashtable]$Accounts) {
        New-Item -ItemType Directory -Force -Path $Dir | Out-Null
        $info = @{}
        foreach ($key in $Accounts.Keys) {
            $info[$key] = @{ user_name = $Accounts[$key] }
            New-Item -ItemType Directory -Force -Path (Join-Path $Dir $key) | Out-Null
        }
        @{ profile = @{ info_cache = $info } } | ConvertTo-Json -Depth 5 |
            Set-Content -LiteralPath (Join-Path $Dir 'Local State') -Encoding utf8NoBOM
    }
}

Describe 'Invoke-HarCapture -Profile completion' {
    BeforeEach {
        $script:SavedLocalAppData = $env:LOCALAPPDATA
        $script:SavedXdgConfig = $env:XDG_CONFIG_HOME
        $env:LOCALAPPDATA = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        $env:XDG_CONFIG_HOME = Join-Path $env:LOCALAPPDATA 'config'
        # The everyday Chrome folder is where Chrome keeps it on this platform.
        # (macOS reads the home folder, so its everyday account is not planted.)
        $everyday = if ($IsWindows) { Join-Path $env:LOCALAPPDATA 'Google' 'Chrome' 'User Data' }
                    elseif ($IsLinux) { Join-Path $env:XDG_CONFIG_HOME 'google-chrome' }
        New-ChromeUserData (Join-Path $env:LOCALAPPDATA 'har-capture' 'profile') @{ 'Profile 1' = 'owner@example.com' }
        New-ChromeUserData (Join-Path $env:LOCALAPPDATA 'har-capture' 'profile-flights') @{ Default = '' }
        if ($everyday) { New-ChromeUserData $everyday @{ Default = 'third@example.net' } }
    }
    AfterEach {
        $env:LOCALAPPDATA = $script:SavedLocalAppData
        $env:XDG_CONFIG_HOME = $script:SavedXdgConfig
    }

    It 'offers the fixed choices first, then named profiles and signed-in accounts' {
        $offered = @(Get-ProfileCompletion '')
        $offered[0..2] | Should -Be @('minimal', 'blank', 'clean')
        $offered | Should -Contain 'flights'
        $offered | Should -Contain 'owner@example.com'
        if ($IsWindows -or $IsLinux) { $offered | Should -Contain 'third@example.net' }
    }

    It 'narrows to what was typed' {
        @(Get-ProfileCompletion 'own') | Should -Be @('owner@example.com')
    }
}
