#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0' }
# Tests for the auto-deploy (#328): the installer's helpers in Multiplex.Linux.psm1 against a fake server,
# and deploy/linux/auto-deploy.sh itself run by bash against fake docker, cosign and flock commands, so
# these run anywhere bash does, without SSH, Docker or a registry.
BeforeDiscovery {
    function global:Find-TestBash {
        if (-not $IsWindows) { return (Get-Command bash -ErrorAction SilentlyContinue)?.Source }
        $found = @(Get-Command bash -All -ErrorAction SilentlyContinue | Where-Object { $_.Source -notlike '*System32*' -and $_.Source -like '*Git*' } | ForEach-Object Source)
        if ($found) { return $found[0] }
        $dir = Split-Path (Get-Command git -ErrorAction SilentlyContinue)?.Source
        for ($i = 0; $dir -and $i -lt 3; $i++, ($dir = Split-Path $dir)) {
            foreach ($candidate in (Join-Path $dir 'bin' 'bash.exe'), (Join-Path $dir 'usr' 'bin' 'bash.exe')) { if (Test-Path $candidate) { return $candidate } }
        }
    }
    $hasBash = [bool](Find-TestBash)
}

BeforeAll {
    Import-Module (Join-Path $PSScriptRoot 'Multiplex.Linux.psm1') -Force
    $script:DeployFolder = Join-Path $PSScriptRoot '..' 'deploy' 'linux'
    $script:Ready = "arch=x86_64`ndocker=29.9.1`ncompose=5.6.0`nbuildx=github.com/docker/buildx v0.38.0`ncosign=v3.1.6`ninstalled=yes`nscheduler=systemd`nregistry=ok"

    # A fake server for the installer: answers each "# step: <name>" script and records it.
    function New-FakeAutoServer {
        param([string] $Facts = $script:Ready, [string] $InstallOutput = 'mode=systemd')
        $server = [pscustomobject]@{ Steps = [System.Collections.Generic.List[string]]::new(); Scripts = [System.Collections.Generic.List[string]]::new() }
        $remote = {
            param([string] $Script)
            $step = if ($Script -match '(?m)^# step: (\S+)') { $Matches[1] }
            $server.Steps.Add($step); $server.Scripts.Add($Script)
            switch ($step) {
                'auto-check' { return [pscustomobject]@{ ExitCode = 0; Output = $Facts } }
                'auto-install' { return [pscustomobject]@{ ExitCode = 0; Output = $InstallOutput } }
                default { throw "unexpected step $step" }
            }
        }.GetNewClosure()
        $server | Add-Member -NotePropertyName Remote -NotePropertyValue $remote
        return $server
    }

    # bash: Git for Windows' on Windows (never WSL's, in System32), the system one elsewhere.
    $script:Bash = Find-TestBash

    $script:Digest = 'sha256:' + ('a' * 64)
    $script:Repo = 'ghcr.io/intellitect-dev/multiplex-server'

    function Set-LfFile([string] $Path, [string] $Content) {
        New-Item -ItemType Directory -Force -Path (Split-Path $Path) | Out-Null
        [IO.File]::WriteAllText($Path, ($Content -replace "`r`n", "`n"))
        if (-not $IsWindows) { chmod +x $Path }
    }

    # A host with Multiplex deployed by hand, and fake docker, cosign, flock and sleep on PATH. Files in
    # $HOME/fake change how the fakes answer; every call is logged in $HOME/calls.log.
    function New-FakeHost {
        param([string[]] $Flags = @(), [string] $Last, [switch] $NoCosign, [string] $Serve = 'old serve', [string] $EnvLine = "MULTIPLEX_IMAGE='multiplex-server:manual'", [switch] $Systemd, [switch] $NoPwsh)
        $root = Join-Path ([IO.Path]::GetTempPath()) "mx-auto-$([guid]::NewGuid().ToString('N'))"
        $h = [pscustomobject]@{ Root = $root; Home = (Join-Path $root 'home'); Bin = (Join-Path $root 'bin') }
        $mx = Join-Path $h.Home 'multiplex'
        Set-LfFile (Join-Path $mx '.env') "$EnvLine`n"
        Set-LfFile (Join-Path $mx 'multiplex.env') "Multiplex__PublicBaseUrl='https://multiplex.example.ts.net'`n"
        Set-LfFile (Join-Path $mx 'identity.env') "secret`n"
        Set-LfFile (Join-Path $mx 'compose.yaml') "old compose`n"
        Set-LfFile (Join-Path $mx 'serve.json') "$Serve`n"
        Set-LfFile (Join-Path $mx 'chrome-seccomp.json') "old seccomp`n"
        Set-LfFile (Join-Path $mx 'auto-deploy.sh') "old job`n"
        Set-LfFile (Join-Path $mx 'notify-failure') "#!/bin/bash`nprintf '%s\n' `"`$1`" >> `"`$HOME/notified`"`n"
        if ($Last) { Set-LfFile (Join-Path $mx '.auto-deploy-last') "$Last`n" }
        Set-LfFile (Join-Path $h.Home 'fake' 'digest') $script:Digest
        foreach ($flag in $Flags) { Set-LfFile (Join-Path $h.Home 'fake' $flag) '' }

        Set-LfFile (Join-Path $h.Bin 'docker') @'
#!/bin/bash
echo "docker $*" >> "$HOME/calls.log"
F="$HOME/fake"
case "$*" in
  "buildx imagetools inspect"*) [ -f "$F/registry-down" ] && { echo 'dial tcp: i/o timeout'; exit 1; }
    [ -f "$F/login-refused" ] && { echo 'ERROR: failed to authorize: failed to fetch anonymous token: unexpected status from GET request to https://ghcr.io/token?scope=repository%3Aintellitect-dev%2Fmultiplex-server%3Apull&service=ghcr.io: 401 Unauthorized'; exit 1; }
    cat "$F/digest" ;;
  "pull "*) [ -f "$F/pull-blob-403" ] && { echo 'error pulling: unexpected status from GET request to https://pkg-containers.githubusercontent.com/ghcr1/blobs/sha256:abc: 403 Forbidden'; exit 1; }
    [ -f "$F/pull-login-refused" ] && { echo 'Error response from daemon: error from registry: denied'; exit 1; }; [ -f "$F/pull-fails" ] && exit 1; exit 0 ;;
  "run --rm --entrypoint dotnet"*) [ -f "$F/providers-fail" ] && { echo "provider 'polarsteps' does not fit"; exit 1; }; echo 'built in: tripit' ;;
  "create "*) echo cid123 ;;
  "cp cid123:/deploy/jobs/. "*) [ -f "$F/no-jobs" ] && exit 1; printf 'job\n' > "$3/Job.ps1"; printf 'unit\n' > "$3/mx-job.service"; printf 'timer\n' > "$3/mx-job.timer" ;;
  "cp cid123:/deploy/"*) f="${2#cid123:/deploy/}"; [ -f "$F/missing-$f" ] && exit 1
    if [ "$f" = auto-deploy.sh ] && [ -f "$F/bad-job" ]; then echo 'if then fi (' > "$3"; else printf 'from image: %s\n' "$f" > "$3"; fi ;;
  "rm -f cid123") ;;
  "compose up"*) ;;
  "compose exec -T tailscale wget"*) [ -f "$F/all-unhealthy" ] && exit 1; grep -q "$(cat "$F/digest")" "$HOME/multiplex/.env" && [ -f "$F/new-unhealthy" ] && exit 1; exit 0 ;;
  "compose ps -q multiplex") echo cid-mx ;;
  "inspect --format {{.Config.Image}} cid-mx") [ -f "$F/wrong-image" ] && { echo multiplex-server:other; exit 0; }; sed -n "s/^MULTIPLEX_IMAGE=['\"]\{0,1\}\([^'\"]*\)['\"]\{0,1\}\$/\1/p" "$HOME/multiplex/.env" ;;
  "compose exec -T multiplex sh /check-chrome.sh") ;;
  "compose logs"*) echo 'multiplex-1 | boom' ;;
  "image ls"*) printf '%s\n' "ghcr.io/intellitect-dev/multiplex-server@$(cat "$F/digest")" 'ghcr.io/intellitect-dev/multiplex-server@sha256:0ld' 'ghcr.io/intellitect-dev/multiplex-server@sha256:01d' 'ghcr.io/intellitect-dev/multiplex-server@<none>' ;;
  "image rm"*) ;;
  *) echo "fake docker: unexpected $*" >&2; exit 99 ;;
esac
'@
        if (-not $NoCosign) {
            Set-LfFile (Join-Path $h.Bin 'cosign') @'
#!/bin/bash
echo "cosign $*" >> "$HOME/calls.log"
[ -f "$HOME/fake/unsigned" ] && { echo 'Error: no matching attestations'; exit 1; }
[ -f "$HOME/fake/forged-denied" ] && { echo 'Error: none of the expected identities matched what was in the certificate, got subjects [https://github.com/evil/denied-401-unauthorized/.github/workflows/a.yml@refs/heads/main]' >&2; exit 1; }
[ -f "$HOME/fake/cosign-login-refused" ] && { echo 'Error: GET https://ghcr.io/token?scope=repository%3Aintellitect-dev%2Fmultiplex-server%3Apull&service=ghcr.io: UNAUTHORIZED: authentication required' >&2; exit 1; }
echo '{"payloadType":"application/vnd.in-toto+json"}'
'@
        }
        # Always faked, so the host running the tests never decides: its own pwsh and systemd stay out of it.
        Set-LfFile (Join-Path $h.Bin 'pwsh') "#!/bin/bash
exit $(if ($NoPwsh) { 127 } else { 0 })
"
        if (-not $Systemd) { Set-LfFile (Join-Path $h.Bin 'systemctl') "#!/bin/bash
echo 'Failed to connect to bus' >&2
exit 1
" }
        if ($Systemd) {
            Set-LfFile (Join-Path $h.Bin 'systemctl') @'
#!/bin/bash
echo "systemctl $*" >> "$HOME/calls.log"
[ "$*" = '--user restart mx-job.timer' ] && [ -f "$HOME/fake/timer-fails" ] && { echo 'Failed to enable unit'; exit 1; }
exit 0
'@
        }
        Set-LfFile (Join-Path $h.Bin 'flock') "#!/bin/bash`n[ -f `"`$HOME/fake/locked`" ] && exit 1`nexit 0`n"
        Set-LfFile (Join-Path $h.Bin 'sleep') "#!/bin/bash`nexit 0`n"
        return $h
    }

    function Invoke-AutoDeploy($FakeHost) {
        $job = Join-Path $script:DeployFolder 'auto-deploy.sh'
        $wrapper = 'p() { if command -v cygpath >/dev/null 2>&1; then cygpath -u "$1"; else printf "%s" "$1"; fi; }; unset XDG_CONFIG_HOME; export HOME="$(p "$1")"; export PATH="$(p "$2"):/usr/bin:/bin"; exec bash "$(p "$3")"'
        $output = & $script:Bash --noprofile --norc -c $wrapper '_' $FakeHost.Home $FakeHost.Bin (Resolve-Path $job).Path 2>&1
        $calls = Join-Path $FakeHost.Home 'calls.log'
        $notified = Join-Path $FakeHost.Home 'notified'
        $mx = Join-Path $FakeHost.Home 'multiplex'
        return [pscustomobject]@{
            ExitCode = $LASTEXITCODE
            Output = ($output | ForEach-Object { "$_" }) -join "`n"
            Calls = @(if (Test-Path $calls) { Get-Content $calls })
            Notified = @(if (Test-Path $notified) { Get-Content $notified })
            Env = (Get-Content -Raw (Join-Path $mx '.env')).Trim()
            Last = if (Test-Path (Join-Path $mx '.auto-deploy-last')) { (Get-Content -Raw (Join-Path $mx '.auto-deploy-last')).Trim() }
            File = { param($Name) (Get-Content -Raw (Join-Path $mx $Name)).Trim() }.GetNewClosure()
        }
    }
}

Describe 'Get-MultiplexAutoDeployProblem' {
    It 'finds nothing missing on a ready server' {
        Get-MultiplexAutoDeployProblem -Facts $script:Ready | Should -BeNullOrEmpty
    }

    It 'lists every missing piece at once, saying what to do about each' {
        $facts = "arch=x86_64`ndocker=29.9.1`ncompose=5.6.0`nbuildxerr=docker: 'buildx' is not a docker command.`ncosign=`ninstalled=no`nscheduler=none"
        $problems = Get-MultiplexAutoDeployProblem -Facts $facts
        $problems | Should -HaveCount 4
        $problems -join "`n" | Should -Match 'buildx'
        $problems -join "`n" | Should -Match 'cosign.*https://github.com/sigstore/cosign/releases.*cosign_checksums.txt'
        $problems -join "`n" | Should -Match 'Deploy-MultiplexLinux.ps1'
        $problems -join "`n" | Should -Match 'schedule'
    }

    It 'does not hold the install back when the server may not read the private image yet' {
        Get-MultiplexAutoDeployProblem -Facts ($script:Ready -replace 'registry=ok', 'registry=denied') | Should -BeNullOrEmpty
    }

    It 'accepts a registry that has no image from main yet' {
        Get-MultiplexAutoDeployProblem -Facts ($script:Ready -replace 'registry=ok', 'registry=absent') | Should -BeNullOrEmpty
    }

    It 'refuses a cosign too old to read GitHub''s attestations' {
        Get-MultiplexAutoDeployProblem -Facts ($script:Ready -replace 'cosign=v3.1.6', 'cosign=v2.2.4') | Should -Match '3\.0 or newer'
    }

    It 'reports an old Docker Compose the way the manual deploy does' {
        Get-MultiplexAutoDeployProblem -Facts ($script:Ready -replace 'compose=5.6.0', 'compose=2.20.2') | Should -Match '2\.24 or newer'
    }
}

Describe 'Invoke-MultiplexAutoDeployInstall' {
    It 'changes nothing on a server that is not ready, and names what is missing' {
        $server = New-FakeAutoServer -Facts ($script:Ready -replace 'cosign=\S+', 'cosign=')
        { Invoke-MultiplexAutoDeployInstall -Remote $server.Remote } | Should -Throw '*cosign is not installed*'
        $server.Steps | Should -Be @('auto-check')
    }

    It 'installs the job from deploy/linux unchanged, with a timer, and starts a first run' {
        $server = New-FakeAutoServer
        $result = Invoke-MultiplexAutoDeployInstall -Remote $server.Remote
        $result.Mode | Should -Be 'systemd'
        $install = $server.Scripts[1]
        $m = [regex]::Match($install, "(?m)^# file: multiplex/auto-deploy\.sh\s*\n(?:.*\n)*?printf '%s' '([A-Za-z0-9+/=]+)'")
        $m.Success | Should -BeTrue
        $sent = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($m.Groups[1].Value))
        $sent | Should -BeExactly ((Get-Content -Raw (Join-Path $script:DeployFolder 'auto-deploy.sh')) -replace "`r`n", "`n")
        $sent | Should -Not -Match "`r"
        $install | Should -Match 'chmod 700 "\$HOME/multiplex/auto-deploy.sh"'
        $install | Should -Match '# file: \.config/systemd/user/multiplex-auto-deploy\.timer'
        $install | Should -Match 'loginctl enable-linger'
        $install | Should -Match 'systemctl --user enable multiplex-auto-deploy.timer'
        # A re-install applies a changed timer.
        $install | Should -Match 'systemctl --user restart multiplex-auto-deploy.timer'
        $install | Should -Match 'systemctl --user start --no-block multiplex-auto-deploy.service'
        $install | Should -Not -Match 'identity\.env'
    }

    It 'installs on a server that may not read the private image yet, and says how to sign in to the registry' {
        $server = New-FakeAutoServer -Facts ($script:Ready -replace 'registry=ok', 'registry=denied')
        Invoke-MultiplexAutoDeployInstall -Remote $server.Remote -WarningVariable warned -WarningAction SilentlyContinue 6>$null | Out-Null
        $server.Steps | Should -Contain 'auto-install'
        "$warned" | Should -Match 'docker login ghcr\.io'
        "$warned" | Should -Match 'read:packages'
    }

    It 'reports a crontab install when lingering is not available' {
        (Invoke-MultiplexAutoDeployInstall -Remote (New-FakeAutoServer -InstallOutput 'mode=cron').Remote).Mode | Should -Be 'cron'
    }
}

Describe 'auto-deploy.sh on the host' -Skip:(-not $hasBash) {
    AfterEach { if ($script:FakeHost) { Remove-Item -Recurse -Force $script:FakeHost.Root -ErrorAction SilentlyContinue } }

    It 'verifies, then deploys a new image from main by digest with the compose files from that image' {
        $script:FakeHost = New-FakeHost
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 0 -Because $r.Output
        $r.Env | Should -BeExactly "MULTIPLEX_IMAGE='$($script:Repo)@$($script:Digest)'"
        $r.Last | Should -Be $script:Digest
        & $r.File 'compose.yaml' | Should -Be 'from image: compose.yaml'
        & $r.File 'chrome-seccomp.json' | Should -Be 'from image: chrome-seccomp.json'
        & $r.File 'auto-deploy.sh' | Should -Be 'from image: auto-deploy.sh'
        & $r.File 'identity.env' | Should -Be 'secret'
        $r.Notified | Should -BeNullOrEmpty
        # The check comes first, against the exact signer and issuer; nothing is pulled or run before it.
        $cosign = [array]::IndexOf($r.Calls, ($r.Calls | Where-Object { $_ -like 'cosign *' } | Select-Object -First 1))
        $pull = [array]::IndexOf($r.Calls, ($r.Calls | Where-Object { $_ -like 'docker pull *' } | Select-Object -First 1))
        $cosign | Should -BeGreaterOrEqual 0
        $cosign | Should -BeLessThan $pull
        $r.Calls[$cosign] | Should -BeExactly "cosign verify-attestation --type https://slsa.dev/provenance/v1 --certificate-identity https://github.com/IntelliTect-dev/Multiplex/.github/workflows/deploy-image.yml@refs/heads/main --certificate-oidc-issuer https://token.actions.githubusercontent.com $($script:Repo)@$($script:Digest)"
        $r.Calls | Should -Contain "docker pull -q $($script:Repo)@$($script:Digest)"
        $r.Calls | Should -Contain 'docker compose exec -T multiplex sh /check-chrome.sh'
        # serve.json changed, so the Tailscale device is recreated to read it.
        $r.Calls | Should -Contain 'docker compose up -d --force-recreate'
        # Older images of this job go; the running one stays.
        $r.Calls | Should -Contain "docker image rm $($script:Repo)@sha256:0ld"
        $r.Calls | Should -Not -Contain "docker image rm $($script:Repo)@$($script:Digest)"
    }

    It 'leaves the Tailscale device alone when serve.json did not change' {
        $script:FakeHost = New-FakeHost -Serve 'from image: serve.json'
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 0 -Because $r.Output
        $r.Calls | Should -Contain 'docker compose up -d'
    }

    It 'does nothing when main still has the image it already tried' {
        $script:FakeHost = New-FakeHost -Last $script:Digest
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 0
        $r.Calls | Should -HaveCount 1
        $r.Env | Should -Be "MULTIPLEX_IMAGE='multiplex-server:manual'"
    }

    It 'runs nothing from an image that fails the provenance check, and gives up on it after three tries' {
        $script:FakeHost = New-FakeHost -Flags 'unsigned'
        foreach ($try in 1..2) {
            $r = Invoke-AutoDeploy $script:FakeHost
            $r.ExitCode | Should -Be 1
            $r.Notified | Should -BeNullOrEmpty -Because 'a Sigstore or network hiccup is not a forgery'
            $r.Last | Should -BeNullOrEmpty
        }
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 1
        $r.Calls | Where-Object { $_ -match '^docker (pull|run|create|compose)' } | Should -BeNullOrEmpty
        $r.Env | Should -Be "MULTIPLEX_IMAGE='multiplex-server:manual'"
        $r.Notified | Should -HaveCount 1
        $r.Notified[0] | Should -Match 'did not pass the provenance check 3 times.*rm .*auto-deploy-last'
        $r.Last | Should -Be $script:Digest
        # The next run does not try it again.
        (Invoke-AutoDeploy $script:FakeHost).Notified | Should -HaveCount 1
    }

    It 'deploys an image whose provenance check failed once and then passed' {
        $script:FakeHost = New-FakeHost -Flags 'unsigned'
        (Invoke-AutoDeploy $script:FakeHost).ExitCode | Should -Be 1
        Remove-Item (Join-Path $script:FakeHost.Home 'fake' 'unsigned')
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 0 -Because $r.Output
        $r.Last | Should -Be $script:Digest
    }

    It 'refuses to deploy without cosign' {
        $script:FakeHost = New-FakeHost -NoCosign
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 1
        $r.Calls | Where-Object { $_ -match '^docker pull' } | Should -BeNullOrEmpty
        $r.Notified[0] | Should -Match 'cosign is not installed'
    }

    It 'leaves the running server as it was when the image refuses the installed providers' {
        $script:FakeHost = New-FakeHost -Flags 'providers-fail'
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 1
        $r.Output | Should -Match "provider 'polarsteps' does not fit"
        $r.Calls | Where-Object { $_ -match '^docker compose up' } | Should -BeNullOrEmpty
        $r.Env | Should -Be "MULTIPLEX_IMAGE='multiplex-server:manual'"
        & $r.File 'compose.yaml' | Should -Be 'old compose'
        $r.Notified[0] | Should -Match 'does not accept the installed providers'
    }

    It 'puts the previous image and compose files back when the new one is not healthy' {
        $script:FakeHost = New-FakeHost -Flags 'new-unhealthy'
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 1
        $r.Env | Should -Be "MULTIPLEX_IMAGE='multiplex-server:manual'"
        & $r.File 'compose.yaml' | Should -Be 'old compose'
        & $r.File 'serve.json' | Should -Be 'old serve'
        & $r.File 'auto-deploy.sh' | Should -Be 'old job'
        $r.Output | Should -Match 'boom'
        $r.Notified | Should -HaveCount 1
        $r.Notified[0] | Should -Match 'rolled back to the previous image, which is healthy'
        $r.Calls | Where-Object { $_ -match '^docker image rm' } | Should -BeNullOrEmpty
    }

    It 'tries again next time, without notifying anyone, when the registry cannot be reached' {
        $script:FakeHost = New-FakeHost -Flags 'registry-down'
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 1
        $r.Output | Should -Match 'i/o timeout'
        $r.Notified | Should -BeNullOrEmpty
        $r.Last | Should -BeNullOrEmpty
    }

    It 'says plainly how to fix a missing or expired registry login, tells a person at once, and changes nothing' {
        foreach ($flag in 'login-refused', 'cosign-login-refused', 'pull-login-refused') {
            $script:FakeHost = New-FakeHost -Flags $flag
            $r = Invoke-AutoDeploy $script:FakeHost
            $r.ExitCode | Should -Be 1 -Because $flag
            $r.Output | Should -Match 'ghcr\.io refused the login' -Because $flag
            $r.Output | Should -Match 'docker login ghcr\.io' -Because $flag
            $r.Output | Should -Match 'read:packages' -Because $flag
            $r.Notified | Should -HaveCount 1 -Because $flag
            $r.Notified[0] | Should -Match 'docker login ghcr\.io' -Because $flag
            $r.Env | Should -Be "MULTIPLEX_IMAGE='multiplex-server:manual'" -Because $flag
            $r.Calls | Where-Object { $_ -match '^docker compose up' } | Should -BeNullOrEmpty -Because $flag
            $r.Last | Should -BeNullOrEmpty -Because $flag
        }
    }

    It 'tells a person of a refused registry login only once a day' {
        $script:FakeHost = New-FakeHost -Flags 'login-refused'
        Invoke-AutoDeploy $script:FakeHost | Out-Null
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.Output | Should -Match 'ghcr\.io refused the login'
        $r.Notified | Should -HaveCount 1
    }

    It 'never takes a forged image whose certificate mentions denied or 401 for a login problem' {
        $script:FakeHost = New-FakeHost -Flags 'forged-denied'
        foreach ($run in 1..3) { $r = Invoke-AutoDeploy $script:FakeHost; $r.Output | Should -Not -Match 'refused the login' }
        $r.Notified[0] | Should -Match 'did not pass the provenance check 3 times'
        $r.Last | Should -Be $script:Digest
        $r.Calls | Where-Object { $_ -match '^docker (pull|run|compose up)' } | Should -BeNullOrEmpty
    }

    It 'treats a 403 from the blob mirror as an outage, not a login problem' {
        $script:FakeHost = New-FakeHost -Flags 'pull-blob-403'
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 1
        $r.Output | Should -Not -Match 'refused the login'
        $r.Output | Should -Match 'Not deployed this time'
        $r.Notified | Should -BeNullOrEmpty
    }

    It 'never counts a refused registry login against the image''s provenance' {
        $script:FakeHost = New-FakeHost -Flags 'cosign-login-refused'
        foreach ($run in 1..3) { Invoke-AutoDeploy $script:FakeHost | Out-Null }
        Remove-Item (Join-Path $script:FakeHost.Home 'fake' 'cosign-login-refused')
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 0 -Because $r.Output
        $r.Output | Should -Match 'Deployed '
        $r.Env | Should -Be "MULTIPLEX_IMAGE='$($script:Repo)@$($script:Digest)'"
    }

    It 'tries the image again next time when it verified but could not be pulled' {
        $script:FakeHost = New-FakeHost -Flags 'pull-fails'
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 1
        $r.Notified | Should -BeNullOrEmpty
        $r.Last | Should -BeNullOrEmpty
    }

    It 'says so when the previous image does not come back healthy either' {
        $script:FakeHost = New-FakeHost -Flags 'all-unhealthy'
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 1
        $r.Env | Should -Be "MULTIPLEX_IMAGE='multiplex-server:manual'"
        $r.Notified[0] | Should -Match 'did not come back healthy either'
    }

    It 'rolls back when the server does not run the image it was given' {
        $script:FakeHost = New-FakeHost -Flags 'wrong-image'
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 1
        $r.Output | Should -Match "runs 'multiplex-server:other'"
        $r.Env | Should -Be "MULTIPLEX_IMAGE='multiplex-server:manual'"
    }

    It 'leaves the running server alone when the image lacks a compose file' {
        $script:FakeHost = New-FakeHost -Flags 'missing-serve.json'
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 1
        $r.Calls | Where-Object { $_ -match '^docker compose up' } | Should -BeNullOrEmpty
        & $r.File 'compose.yaml' | Should -Be 'old compose'
        $r.Notified[0] | Should -Match 'has no /deploy/serve.json'
    }

    It 'never installs a next job that does not parse' {
        $script:FakeHost = New-FakeHost -Flags 'bad-job'
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 1
        & $r.File 'auto-deploy.sh' | Should -Be 'old job'
        $r.Env | Should -Be "MULTIPLEX_IMAGE='multiplex-server:manual'"
        $r.Notified[0] | Should -Match 'does not parse'
    }

    It 'keeps the image it replaced for rollback, reading .env with or without quotes' {
        $script:FakeHost = New-FakeHost -EnvLine "MULTIPLEX_IMAGE=$($script:Repo)@sha256:0ld"
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 0 -Because $r.Output
        $r.Calls | Should -Not -Contain "docker image rm $($script:Repo)@sha256:0ld"
        $r.Calls | Should -Contain "docker image rm $($script:Repo)@sha256:01d"
    }

    It 'puts the previous image back when an earlier run was cut off while switching' {
        $script:FakeHost = New-FakeHost -EnvLine "MULTIPLEX_IMAGE='$($script:Repo)@$($script:Digest)'"
        $mx = Join-Path $script:FakeHost.Home 'multiplex'
        Set-LfFile (Join-Path $mx '.auto-deploy-switching') $script:Digest
        Set-LfFile (Join-Path $mx '.auto-deploy-previous' '.env') "MULTIPLEX_IMAGE='multiplex-server:manual'`n"
        Set-LfFile (Join-Path $mx '.auto-deploy-previous' 'compose.yaml') "older compose`n"
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 1
        $r.Env | Should -Be "MULTIPLEX_IMAGE='multiplex-server:manual'"
        & $r.File 'compose.yaml' | Should -Be 'older compose'
        $r.Notified[0] | Should -Match 'cut off while switching'
        $r.Last | Should -Be $script:Digest
        Test-Path (Join-Path $mx '.auto-deploy-switching') | Should -BeFalse
    }

    It 'tells a person once the registry has been unreachable for an hour of runs' {
        $script:FakeHost = New-FakeHost -Flags 'registry-down'
        foreach ($run in 1..11) { (Invoke-AutoDeploy $script:FakeHost).Notified | Should -BeNullOrEmpty }
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.Notified | Should -HaveCount 1
        $r.Notified[0] | Should -Match 'has not deployed for 12 runs in a row'
    }

    It 'tells a person once an image that verifies keeps failing to pull' {
        $script:FakeHost = New-FakeHost -Flags 'pull-fails'
        foreach ($run in 1..11) { (Invoke-AutoDeploy $script:FakeHost).Notified | Should -BeNullOrEmpty }
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.Notified | Should -HaveCount 1
        $r.Notified[0] | Should -Match 'could not pull'
    }

    It 'skips the run while another one holds the lock' {
        $script:FakeHost = New-FakeHost -Flags 'locked'
        $r = Invoke-AutoDeploy $script:FakeHost
        $r.ExitCode | Should -Be 0
        $r.Calls | Should -BeNullOrEmpty
    }

    Context 'scheduled jobs (#396)' {
        BeforeAll {
            function Get-JobFile($FakeHost, [string] $Name) { Join-Path $FakeHost.Home 'multiplex' 'jobs' $Name }
            function Get-UnitFile($FakeHost, [string] $Name) { Join-Path $FakeHost.Home '.config' 'systemd' 'user' $Name }
            function Get-JobsFrom($FakeHost) {
                $path = Join-Path $FakeHost.Home 'multiplex' '.jobs-installed'
                if (Test-Path $path) { (Get-Content -Raw $path).Trim() }
            }
        }

        It 'installs the jobs from the image it deployed and starts their timers' {
            $script:FakeHost = New-FakeHost -Systemd
            $r = Invoke-AutoDeploy $script:FakeHost
            $r.ExitCode | Should -Be 0 -Because $r.Output
            (Get-Content -Raw (Get-JobFile $script:FakeHost 'Job.ps1')).Trim() | Should -Be 'job'
            (Get-Content -Raw (Get-UnitFile $script:FakeHost 'mx-job.service')).Trim() | Should -Be 'unit'
            (Get-Content -Raw (Get-UnitFile $script:FakeHost 'mx-job.timer')).Trim() | Should -Be 'timer'
            $reload = [array]::IndexOf($r.Calls, 'systemctl --user daemon-reload')
            $reload | Should -BeGreaterOrEqual 0
            $enable = [array]::IndexOf($r.Calls, 'systemctl --user enable mx-job.timer')
            $enable | Should -BeGreaterThan $reload
            # restart, not start: a timer already running takes a changed schedule.
            [array]::IndexOf($r.Calls, 'systemctl --user restart mx-job.timer') | Should -BeGreaterThan $enable
            Get-JobsFrom $script:FakeHost | Should -Be "$($script:Repo)@$($script:Digest)"
            $r.Notified | Should -BeNullOrEmpty
        }

        It 'keeps the scripts and their settings readable by the owner only' -Skip:$IsWindows {
            $script:FakeHost = New-FakeHost -Systemd
            Invoke-AutoDeploy $script:FakeHost | Out-Null
            (Get-Item (Split-Path (Get-JobFile $script:FakeHost 'Job.ps1'))).UnixFileMode | Should -Be ([IO.UnixFileMode]'UserRead, UserWrite, UserExecute')
            (Get-Item (Get-JobFile $script:FakeHost 'Job.ps1')).UnixFileMode | Should -Be ([IO.UnixFileMode]'UserRead, UserWrite')
        }

        It 'keeps the jobs'' own sign-in and state when it installs them again' {
            $script:FakeHost = New-FakeHost -Systemd
            Set-LfFile (Get-JobFile $script:FakeHost 'tripit-job.json') '{"refresh_token":"kept"}'
            Invoke-AutoDeploy $script:FakeHost | Out-Null
            (Get-Content -Raw (Get-JobFile $script:FakeHost 'tripit-job.json')).Trim() | Should -Be '{"refresh_token":"kept"}'
        }

        It 'installs the running image''s jobs on a run with nothing new to deploy, once' {
            $script:FakeHost = New-FakeHost -Systemd -Last $script:Digest -EnvLine "MULTIPLEX_IMAGE='$($script:Repo)@$($script:Digest)'"
            $r = Invoke-AutoDeploy $script:FakeHost
            $r.ExitCode | Should -Be 0 -Because $r.Output
            $r.Calls | Should -Contain "docker create $($script:Repo)@$($script:Digest)"
            $r.Calls | Should -Contain 'systemctl --user enable mx-job.timer'
            $r.Calls | Should -Not -Contain "docker pull -q $($script:Repo)@$($script:Digest)"
            Get-JobsFrom $script:FakeHost | Should -Be "$($script:Repo)@$($script:Digest)"

            Remove-Item (Join-Path $script:FakeHost.Home 'calls.log')
            $again = Invoke-AutoDeploy $script:FakeHost
            $again.ExitCode | Should -Be 0
            $again.Calls | Where-Object { $_ -like 'docker create*' -or $_ -like 'systemctl*' } | Should -BeNullOrEmpty
        }

        It 'reports timers that do not start, keeps the server it deployed, and tries again on the next run' {
            $script:FakeHost = New-FakeHost -Systemd -Flags 'timer-fails'
            $r = Invoke-AutoDeploy $script:FakeHost
            $r.ExitCode | Should -Be 0 -Because $r.Output
            $r.Last | Should -Be $script:Digest
            $r.Notified | Should -HaveCount 1
            $r.Notified[0] | Should -Match 'could not start the scheduled jobs'' timers: mx-job\.timer'
            Get-JobsFrom $script:FakeHost | Should -BeNullOrEmpty

            Remove-Item (Join-Path $script:FakeHost.Home 'fake' 'timer-fails')
            Invoke-AutoDeploy $script:FakeHost | Out-Null
            Get-JobsFrom $script:FakeHost | Should -Be "$($script:Repo)@$($script:Digest)"
        }

        It 'deploys an image that carries no jobs, and installs none' {
            $script:FakeHost = New-FakeHost -Systemd -Flags 'no-jobs'
            $r = Invoke-AutoDeploy $script:FakeHost
            $r.ExitCode | Should -Be 0 -Because $r.Output
            $r.Output | Should -Match 'no scheduled jobs'
            $r.Calls | Should -Not -Contain 'systemctl --user daemon-reload'
            # A copy that failed for another reason is tried again on the next run.
            Get-JobsFrom $script:FakeHost | Should -BeNullOrEmpty
        }

        It 'installs nothing on a quiet run while the server runs an image it did not verify' {
            $script:FakeHost = New-FakeHost -Systemd -Last $script:Digest
            $r = Invoke-AutoDeploy $script:FakeHost
            $r.ExitCode | Should -Be 0 -Because $r.Output
            $r.Calls | Where-Object { $_ -like 'docker create*' -or $_ -like 'systemctl*' } | Should -BeNullOrEmpty
        }

        It 'tells a person that the jobs need PowerShell, and installs them once it is there' {
            $script:FakeHost = New-FakeHost -Systemd -NoPwsh
            $r = Invoke-AutoDeploy $script:FakeHost
            $r.ExitCode | Should -Be 0 -Because $r.Output
            $r.Last | Should -Be $script:Digest
            $r.Notified | Should -HaveCount 1
            $r.Notified[0] | Should -Match 'need PowerShell \(pwsh\)'
            Get-JobsFrom $script:FakeHost | Should -BeNullOrEmpty
        }

        It 'deploys on a host without systemd user timers, saying the jobs were not installed' {
            $script:FakeHost = New-FakeHost
            $r = Invoke-AutoDeploy $script:FakeHost
            $r.ExitCode | Should -Be 0 -Because $r.Output
            $r.Last | Should -Be $script:Digest
            $r.Output | Should -Match 'need systemd user timers'
            Test-Path (Join-Path $script:FakeHost.Home 'multiplex' 'jobs') | Should -BeFalse
        }
    }
}
