#Requires -Version 7.2
# Deploying Multiplex to a Linux server over SSH (issue #97): the server runs it as two Docker
# containers from deploy/linux -- the server, and a Tailscale device named "multiplex" that serves it
# to the tailnet and, through Funnel, the internet (#108). Deploy-MultiplexLinux.ps1 wires these
# helpers to ssh and scp; Deploy-MultiplexLinux.Tests.ps1 tests them against a fake server.
Set-StrictMode -Version Latest

# Everything on the server lives in ~/multiplex: compose.yaml, serve.json, .env (which image runs) and
# multiplex.env (the server's address). identity.env, the Microsoft sign-in the owner keeps there
# (#80), is never written, read or uploaded by the deploy. Uploads are unpacked in ~/multiplex/incoming.
$script:RemoteRoot = 'multiplex'

function ConvertTo-MultiplexEnvFile {
    <#
    KEY='value' lines with Linux line endings, as Docker Compose reads them. Single quotes make Compose
    take a value literally, so a $ in a value is never expanded as a variable. A value
    that cannot be single-quoted (a quote or a line break in it) is refused, not written wrongly.
    #>
    [CmdletBinding()] [OutputType([string])]
    param([Parameter(Mandatory)] [System.Collections.IDictionary] $Values)
    $lines = foreach ($key in $Values.Keys) {
        $value = [string]$Values[$key]
        if ($value -match "['\r\n]") { throw "The value of $key holds a quote or a line break, which an environment file cannot carry." }
        "$key='$value'"
    }
    return ($lines -join "`n") + "`n"
}

function Get-MultiplexLinuxServerEnvironment {
    <#
    The settings that differ per server: its public address. The rest (listening address, data
    folder, browser, display) is fixed in deploy/linux/Dockerfile, and the Microsoft sign-in is in
    the identity.env the owner keeps on the server.
    #>
    [CmdletBinding()] [OutputType([System.Collections.Specialized.OrderedDictionary])]
    param([Parameter(Mandatory)] [string] $PublicBaseUrl)
    return [ordered]@{
        Multiplex__PublicBaseUrl = $PublicBaseUrl.TrimEnd('/')
    }
}

function ConvertFrom-MultiplexTailscaleStatus {
    <#
    The parts of `tailscale status --json` the deploy needs: the state (Running, NeedsLogin, ...), the
    link that adds the device to the tailnet, the device's DNS name, whether the tailnet issues HTTPS
    certificates, and whether it lets the device use Funnel on 443 (node attributes in the device's
    CapMap, read as Tailscale's own `tailscale funnel` reads them). Output that is not a status (the
    container not up yet) is state Unknown.
    #>
    [CmdletBinding()]
    param([AllowEmptyString()] [string] $Json)
    try { $status = $Json | ConvertFrom-Json -AsHashtable -ErrorAction Stop }
    catch { $status = $null }
    if ($status -isnot [System.Collections.IDictionary] -or -not $status['BackendState']) {
        return [pscustomobject]@{ State = 'Unknown'; LoginUrl = $null; DnsName = $null; HttpsEnabled = $false; FunnelAllowed = $false; Detail = "$Json".Trim() }
    }
    $self = $status['Self']
    if ($self -isnot [System.Collections.IDictionary]) { $self = @{} }
    $dnsName = if ($self['DNSName']) { ([string]$self['DNSName']).TrimEnd('.') }
    # As Tailscale's own check (ipn.CheckFunnelAccess): the funnel attribute, and a funnel-ports
    # attribute whose list of ports and first-last ranges holds 443. HTTPS is HttpsEnabled.
    $caps = if ($self['CapMap'] -is [System.Collections.IDictionary]) { $self['CapMap'] } else { @{} }
    $ports = foreach ($key in $caps.Keys) {
        if ($key -match '^https://tailscale\.com/cap/funnel-ports\?ports=(.*)$') { $Matches[1] -split ',' }
    }
    $has443 = @($ports | Where-Object { $_ -match '^(\d+)(?:-(\d+))?$' -and [int]$Matches[1] -le 443 -and 443 -le [int]($Matches[2] ?? $Matches[1]) }).Count -gt 0
    return [pscustomobject]@{
        State         = [string]$status['BackendState']
        LoginUrl      = ($status['AuthURL'] ? [string]$status['AuthURL'] : $null)
        DnsName       = ($dnsName ? $dnsName : $null)
        HttpsEnabled  = [bool]@($status['CertDomains'] | Where-Object { $_ }).Count
        FunnelAllowed = $caps.Contains('funnel') -and $has443
        Detail        = $null
    }
}

function Get-MultiplexLinuxServerProblem {
    <#
    Why the server cannot run Multiplex, or nothing when it can. -Facts is the check step's output:
    arch=<uname -m>, then docker=<version> or dockererr=<message>, then compose=<version> or composeerr=<message>.
    #>
    [CmdletBinding()] [OutputType([string])]
    param([Parameter(Mandatory)] [AllowEmptyString()] [string] $Facts)
    $f = @{}
    foreach ($line in $Facts -split "`r?`n") { if ($line -match '^(\w+)=(.*)$') { $f[$Matches[1]] = $Matches[2].Trim() } }

    if ($f['arch'] -ne 'x86_64') {
        return "The server's processor is $($f['arch'] ?? 'unknown'), but Multiplex needs an x64 (x86_64) server: Google Chrome, which the TripIt sign-in needs, is built for x64 only on Linux."
    }
    if ($f.ContainsKey('dockererr')) {
        if ($f['dockererr'] -match 'permission denied') {
            return "Docker is installed, but this SSH user may not use it. On the server, run: sudo usermod -aG docker `$USER -- then sign out and back in, and run this again. ($($f['dockererr']))"
        }
        if ($f['dockererr'] -match 'not found') {
            return 'Docker is not installed on the server. Install Docker Engine and its Compose plugin (https://docs.docker.com/engine/install/), then run this again.'
        }
        return "Docker on the server did not answer: $($f['dockererr'])"
    }
    if (-not $f.ContainsKey('docker')) { return "The server's check did not report Docker: $Facts" }
    if ($f.ContainsKey('composeerr') -or -not ($f['compose'] -match '^v?(\d+)\.(\d+)') -or [int]$Matches[1] -lt 2) {
        return "The server's Docker has no Compose v2 plugin. Install the docker-compose-plugin package, then run this again. ($($f['composeerr'] ?? $f['compose']))"
    }
    # compose.yaml lists identity.env as optional (required: false), which Compose reads from 2.24 on;
    # an older one refuses the whole file at the first compose command.
    if ([int]$Matches[1] -eq 2 -and [int]$Matches[2] -lt 24) {
        return "The server's Docker Compose is $($f['compose']); Multiplex needs 2.24 or newer. Update the docker-compose-plugin package, then run this again."
    }
    return $null
}

function Test-MultiplexSshTarget {
    <#
    Whether -Target is a plain SSH destination: user@host or an SSH config alias. Anything ssh could
    read as an option (a leading -), or that holds spaces or shell characters, is refused.
    #>
    [CmdletBinding()] [OutputType([bool])]
    param([Parameter(Mandatory)] [AllowEmptyString()] [string] $Target)
    # \A and \z, not ^ and $: $ would also match before a trailing line break. No colon: scp reads
    # host:22 as a host and a path, and ssh takes no bracketed IPv6 address (use an SSH config alias).
    return $Target -match '\A(?:[A-Za-z0-9_][A-Za-z0-9._-]*@)?[A-Za-z0-9_][A-Za-z0-9._-]*\z'
}

function Get-MultiplexRemoteInvocation {
    <#
    How to run -Script on the server: a fixed Command for ssh, and the script as base64 to send on its
    standard input. The script never appears on a command line (where ps and logs would show it), no
    quoting on this PC or the server can change it, and Windows line endings are dropped. base64 -i
    skips the line breaks a pipe adds; bash runs the script only once all of it has arrived, so a
    command in it that reads standard input finds it empty instead of eating the rest of the script.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)] [string] $Script)
    $bytes = [Text.Encoding]::UTF8.GetBytes(($Script -replace "`r`n", "`n"))
    return [pscustomobject]@{ Command = 'bash -c "$(base64 -di)"'; Input = [Convert]::ToBase64String($bytes) }
}

function Get-MultiplexTool {
    <#
    The program to run for tar, ssh or scp. On Windows, Windows' own: Git for Windows' GNU tar, if it
    comes first on PATH, reads "C:\..." as a remote host "C", and its scp mishandles drive letters.
    #>
    [CmdletBinding()] [OutputType([string])]
    param([Parameter(Mandatory)] [ValidateSet('tar', 'ssh', 'scp')] [string] $Name)
    if ($IsWindows) {
        $path = if ($Name -eq 'tar') { Join-Path $env:SystemRoot 'System32' 'tar.exe' } else { Join-Path $env:SystemRoot 'System32' 'OpenSSH' "$Name.exe" }
        if (Test-Path -LiteralPath $path) { return $path }
    }
    return $Name
}

function New-MultiplexRemoteFileScript {
    <#
    Bash lines that write -Content to ~/-Path, readable by the SSH user only. The file is written beside
    its destination and moved over it, so a reader never sees half a file.
    #>
    [CmdletBinding()] [OutputType([string])]
    param([Parameter(Mandatory)] [string] $Path, [Parameter(Mandatory)] [string] $Content)
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($Content))
    return @"
# file: $Path
umask 077
printf '%s' '$b64' | base64 -d > "`$HOME/$Path.tmp"
mv -f "`$HOME/$Path.tmp" "`$HOME/$Path"
"@
}

function Invoke-MultiplexLinuxStep {
    # Runs one remote step; returns its output, or throws with -Failure and the output's last lines.
    param([scriptblock] $Remote, [string] $Step, [string] $Body, [string] $Failure, [switch] $AllowFailure)
    $result = & $Remote "# step: $Step`nset -e`ncd `"`$HOME`"`n$Body"
    if ($result.ExitCode -ne 0 -and -not $AllowFailure) {
        $tail = (@("$($result.Output)" -split "`r?`n") | Select-Object -Last 20) -join "`n"
        throw "$Failure`n$tail"
    }
    return $result
}

function Invoke-MultiplexLinuxDeploy {
    <#
    Deploys Multiplex to a Linux server. Re-running it is safe, and a failure before the last step
    leaves the running server as it was:
      1. checks the server can run it (x64, Docker, Compose 2.24+) -- nothing changes before this passes;
      2. -Publish builds the server on this PC; the build and deploy/linux are uploaded with -Upload;
      3. the server builds the image under -Tag -- a failed build stops here, and the upload is removed;
         the new image then checks every provider installed in ~/multiplex/providers (--check-providers),
         and one it refuses stops the deploy here too;
      4. on a first deploy, the Tailscale device starts (a redeploy leaves the running one alone); a new
         device shows the link that adds it to the tailnet, and the deploy waits (up to -LoginTimeout);
         it stops here unless the tailnet gives the device HTTPS certificates and lets it use Funnel;
      5. the server's settings are written, and the device and the server are recreated together;
      6. waits (up to -HealthTimeout) for the server to answer /healthz, else reports its log;
      7. removes the upload, all but the last three images, and week-old build cache;
      8. checks that Chrome starts, sandboxed, in the server's container.
    -Name (#363) lets another app built on Multiplex.Server deploy the same way: everything goes in
    ~/<Name>, the image is <Name>-server, the compose service <Name>, its settings file <Name>.env and
    the image variable <NAME>_IMAGE, and the Tailscale device is named <Name> in messages. The default,
    multiplex, is Multiplex itself. -NoProviders skips step 3's provider check, for an app that hosts
    its tools itself and mounts no providers folder.
    A named app passes -DeployFolder with its own compose.yaml (service <Name>, image variable
    <NAME>_IMAGE, settings file <Name>.env). Every compose command runs as project <Name>, so a compose
    file that kept another project's name cannot reach that project's containers.
    -Remote runs a bash script on the server and returns @{ ExitCode; Output }. -Upload copies a local
    file to a path under the SSH user's home. Returns the server's public address.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] [scriptblock] $Remote,
        [Parameter(Mandatory)] [scriptblock] $Upload,
        [Parameter(Mandatory)] [scriptblock] $Publish,
        [Parameter(Mandatory)] [ValidatePattern('^[A-Za-z0-9_.-]+$')] [string] $Tag,
        [string] $DeployFolder = (Join-Path $PSScriptRoot '..' 'deploy' 'linux'),
        [TimeSpan] $LoginTimeout = [TimeSpan]::FromMinutes(15),
        [TimeSpan] $HealthTimeout = [TimeSpan]::FromMinutes(2),
        [TimeSpan] $PollInterval = [TimeSpan]::FromSeconds(3),
        # A lower-case word (Docker refuses an image name with capitals), and not the Tailscale service's name.
        [ValidateScript({ $_ -cmatch '\A[a-z][a-z0-9-]*\z' -and $_ -ne 'tailscale' })] [string] $Name = $script:RemoteRoot,
        [switch] $NoProviders)
    $root = $Name
    $repository = "$Name-server"
    $image = "${repository}:$Tag"
    $envFile = "$Name.env"
    $imageVariable = "$($Name.ToUpperInvariant() -replace '-', '_')_IMAGE"

    Write-Host 'Checking the server...'
    $check = Invoke-MultiplexLinuxStep $Remote 'check' -AllowFailure -Body @'
set +e
echo "arch=$(uname -m)"
if v=$(docker version --format '{{.Server.Version}}' 2>&1); then echo "docker=$v"; else echo "dockererr=$(printf '%s' "$v" | tr '\n' ' ')"; fi
if v=$(docker compose version --short 2>&1); then echo "compose=$v"; else echo "composeerr=$(printf '%s' "$v" | tr '\n' ' ')"; fi
'@
    if ($problem = Get-MultiplexLinuxServerProblem -Facts "$($check.Output)") { throw $problem }

    Write-Host 'Building the server on this PC...'
    $staging = Join-Path ([IO.Path]::GetTempPath()) "multiplex-linux-$([guid]::NewGuid().ToString('N'))"
    try {
        # Whatever the build prints (a compiler warning shows even at -v quiet) is for the person to
        # read, not part of what this function returns: left in the output, it reaches the caller
        # as extra results beside the address and image (#129).
        & $Publish (Join-Path $staging 'app') | Out-Host
        Copy-Item -Path (Join-Path $DeployFolder '*') -Destination $staging -Recurse
        $bundle = "$staging.tgz"
        & (Get-MultiplexTool tar) -czf $bundle -C $staging .
        if ($LASTEXITCODE) { throw "tar could not pack $staging (exit $LASTEXITCODE)." }

        Write-Host 'Uploading...'
        Invoke-MultiplexLinuxStep $Remote 'prepare' "mkdir -p '$root'" "Could not create ~/$root on the server." | Out-Null
        # The same goes for whatever the upload prints.
        & $Upload $bundle "$root/incoming.tgz" | Out-Host
    }
    finally {
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath "$staging.tgz" -Force -ErrorAction SilentlyContinue
    }

    $cleanup = @"
rm -rf '$root/incoming' '$root/incoming.tgz'
docker image ls --format '{{.Tag}}' $repository | sort -r | tail -n +4 | sed 's/^/${repository}:/' | xargs -r docker image rm >/dev/null 2>&1 || true
docker builder prune -f --filter until=168h >/dev/null 2>&1 || true
"@
    Write-Host "Building image $image on the server (the first build downloads .NET and Chrome)..."
    $build = & $Remote "# step: build`ncd `"`$HOME`"`nrm -rf '$root/incoming' && mkdir -p '$root/incoming' && tar -xzf '$root/incoming.tgz' -C '$root/incoming' && docker build --pull --build-arg REFRESH=$((Get-Date).ToString('yyyy-MM-dd')) -t '$image' '$root/incoming' 2>&1"
    if ($build.ExitCode -ne 0) {
        Invoke-MultiplexLinuxStep $Remote 'cleanup' $cleanup 'Could not remove the upload.' -AllowFailure | Out-Null
        $tail = (@("$($build.Output)" -split "`r?`n") | Select-Object -Last 20) -join "`n"
        throw "The image did not build, so the running server was left as it was.`n$tail"
    }

    # The new image must accept every installed provider (#186) before it replaces the running server. A first
    # deploy has none: the folder is created empty, as compose.yaml mounts it.
    if (-not $NoProviders) {
        Write-Host 'Checking the installed providers with the new image...'
        $providers = Invoke-MultiplexLinuxStep $Remote 'check-providers' -AllowFailure -Body @"
[ ! -d '$root/providers' ] && [ -d '$root/providers.old' ] && mv '$root/providers.old' '$root/providers'
mkdir -p '$root/providers' && chmod 755 '$root/providers'
docker run --rm --entrypoint dotnet -e Multiplex__DataPath=/tmp/multiplex-check -e Multiplex__Providers__Path=/providers -v "`$HOME/$root/providers:/providers:ro" '$image' /app/Multiplex.Web.dll --check-providers 2>&1
"@
        if ($providers.ExitCode -ne 0) {
            Invoke-MultiplexLinuxStep $Remote 'cleanup' $cleanup 'Could not remove the upload.' -AllowFailure | Out-Null
            throw "$($providers.Output)`nThe new image does not accept the providers installed on the server, so the running server was left as it was. Update the provider (Add-MultiplexProvider.ps1 -Target ...) or remove it (Remove-MultiplexProvider.ps1 -Target ... -Name <name>), then deploy again."
        }
        Write-Host "$($providers.Output)"
    }

    # Compose reads both files to load the project, even to start only the Tailscale device. A first
    # deploy has neither yet: give it placeholders, which the start step below replaces. A redeploy
    # keeps the running ones, so the running server is untouched until then.
    $placeholder = Get-MultiplexLinuxServerEnvironment -PublicBaseUrl 'http://localhost:5190'
    Invoke-MultiplexLinuxStep $Remote 'install-files' -Failure "Could not put the compose files in ~/$root." -Body @"
cp -f '$root/incoming/compose.yaml' '$root/incoming/serve.json' '$root/incoming/chrome-seccomp.json' '$root/'
if [ ! -f '$root/.env' ]; then
$(New-MultiplexRemoteFileScript -Path "$root/.env" -Content (ConvertTo-MultiplexEnvFile ([ordered]@{ $imageVariable = $image })))
fi
if [ ! -f '$root/$envFile' ]; then
$(New-MultiplexRemoteFileScript -Path "$root/$envFile" -Content (ConvertTo-MultiplexEnvFile $placeholder))
fi
"@ | Out-Null

    # Only a first deploy starts the device here. On a redeploy it already runs, and the server lives in
    # its network: recreating it now would cut the running server off until the start step, or for good
    # if a later step stopped the deploy. The start step updates both at once.
    $running = Invoke-MultiplexLinuxStep $Remote 'tailscale-running' "cd '$root' && docker compose -p $Name ps --status running --quiet tailscale" 'Could not ask Docker what is running.'
    if (-not "$($running.Output)".Trim()) {
        Write-Host 'Starting the Tailscale device...'
        Invoke-MultiplexLinuxStep $Remote 'start-tailscale' "cd '$root' && docker compose -p $Name pull --quiet tailscale && docker compose -p $Name up -d tailscale 2>&1" 'The Tailscale device did not start.' | Out-Null
    }

    $deadline = [DateTime]::UtcNow + $LoginTimeout
    $shownLink = $null
    while ($true) {
        $raw = Invoke-MultiplexLinuxStep $Remote 'tailscale-status' "cd '$root' && docker compose -p $Name exec -T tailscale tailscale status --json 2>&1" -AllowFailure
        $status = ConvertFrom-MultiplexTailscaleStatus "$($raw.Output)"
        if ($status.State -eq 'Running' -and $status.DnsName) { break }
        if ($status.LoginUrl -and $status.LoginUrl -ne $shownLink) {
            Write-Host "Add the '$Name' device to your tailnet: open $($status.LoginUrl) and sign in to Tailscale."
            $shownLink = $status.LoginUrl
        }
        if ([DateTime]::UtcNow -ge $deadline) {
            $why = if ($shownLink) { "Nobody added the device to the tailnet in time. Open $shownLink, then run this again." }
                   elseif ($status.State -eq 'NeedsMachineAuth') { 'The device waits for approval: approve it in the Tailscale admin console (Machines), then run this again.' }
                   else { "The Tailscale device did not come up (state $($status.State)). $($status.Detail)" }
            throw "$why The server was not started."
        }
        if ($PollInterval -gt [TimeSpan]::Zero) { Start-Sleep -Milliseconds ([int]$PollInterval.TotalMilliseconds) }
    }
    if (-not $status.HttpsEnabled) {
        throw "Your tailnet does not issue HTTPS certificates, which the server's address needs. Turn on 'HTTPS Certificates' in the Tailscale admin console (DNS page), then run this again. The server was not started."
    }
    # serve.json opens the address to the internet with Funnel. Without the funnel node attribute the
    # device takes that setting without complaint and serves the tailnet only, so say so here instead.
    if (-not $status.FunnelAllowed) {
        throw "Your tailnet does not let the '$Name' device use Funnel on port 443, which opens its address to the internet for Claude's and ChatGPT's connectors. In the Tailscale admin console, Access controls, give the device the 'funnel' node attribute (https://tailscale.com/kb/1223/funnel), then run this again. The server was not started."
    }
    $baseUrl = "https://$($status.DnsName)"

    Write-Host "Starting the server at $baseUrl..."
    $settings = Get-MultiplexLinuxServerEnvironment -PublicBaseUrl $baseUrl
    # The pull comes first and may fail (no registry): the device then keeps the image it has, and the
    # settings are rewritten only when the server is about to start with them. Both containers are
    # recreated: serve.json reaches the device through a one-file bind mount, whose changes the device's
    # watch on its /config folder does not see, and the server is new each deploy anyway.
    Invoke-MultiplexLinuxStep $Remote 'start' -Failure 'The server did not start.' -Body @"
(cd '$root' && docker compose -p $Name pull --quiet tailscale 2>&1) || echo 'Could not pull the Tailscale image; keeping the one this server has.'
$(New-MultiplexRemoteFileScript -Path "$root/$envFile" -Content (ConvertTo-MultiplexEnvFile $settings))
$(New-MultiplexRemoteFileScript -Path "$root/.env" -Content (ConvertTo-MultiplexEnvFile ([ordered]@{ $imageVariable = $image })))
cd '$root' && docker compose -p $Name up -d --force-recreate 2>&1
"@ | Out-Null

    $deadline = [DateTime]::UtcNow + $HealthTimeout
    while ($true) {
        # The Tailscale container shares the server's network, so its wget reaches the server on loopback.
        $health = Invoke-MultiplexLinuxStep $Remote 'health' "cd '$root' && docker compose -p $Name exec -T tailscale wget -qO- -T 5 http://127.0.0.1:5190/healthz 2>&1" -AllowFailure
        if ($health.ExitCode -eq 0) { break }
        if ([DateTime]::UtcNow -ge $deadline) {
            $logs = Invoke-MultiplexLinuxStep $Remote 'logs' "cd '$root' && docker compose -p $Name logs --no-color --tail 40 $Name 2>&1" -AllowFailure
            throw "The server did not answer /healthz within $([int]$HealthTimeout.TotalSeconds) s. Its log:`n$($logs.Output)"
        }
        if ($PollInterval -gt [TimeSpan]::Zero) { Start-Sleep -Milliseconds ([int]$PollInterval.TotalMilliseconds) }
    }

    Invoke-MultiplexLinuxStep $Remote 'cleanup' $cleanup 'Could not remove the upload.' -AllowFailure | Out-Null

    # The sign-in browsers run Chrome with its sandbox on, as the server's own user, and TripIt's with a
    # window on the virtual display. Docker's default seccomp profile can refuse the namespaces the
    # sandbox needs, and a missing display stops a windowed Chrome; either way every site sign-in would
    # fail, so try it now, the way TripIt's starts (deploy/linux/check-chrome.sh, at most 60 s).
    Write-Host 'Checking that Chrome starts in the server''s container...'
    $browser = Invoke-MultiplexLinuxStep $Remote 'browser-check' "cd '$root' && docker compose -p $Name exec -T $Name sh /check-chrome.sh 2>&1" -AllowFailure
    if ($browser.ExitCode -ne 0) {
        $tail = (@("$($browser.Output)" -split "`r?`n") | Select-Object -Last 20) -join "`n"
        throw @"
The server runs at $baseUrl, but Chrome cannot start in its container, so every site sign-in would fail. The check said:
$tail
To go back to an earlier image: on the server, set $imageVariable in ~/$root/.env to one listed by 'docker image ls $repository', then run 'docker compose -p $Name up -d' in ~/$root.
"@
    }
    return [pscustomobject]@{ BaseUrl = $baseUrl; Image = $image }
}

function Get-MultiplexAutoDeployProblem {
    <#
    Everything that stops the auto-deploy (#328) from running on the server, all at once, or nothing
    when it can. -Facts is the auto-deploy check step's output: the deploy check's lines (arch, docker,
    compose) plus buildx=<version>|buildxerr=..., cosign=<version>|cosign= (as the job's own PATH finds
    it), installed=yes|no, scheduler=systemd|cron|none and registry=ok|absent|denied|error: <message>.
    #>
    [CmdletBinding()] [OutputType([string[]])]
    param([Parameter(Mandatory)] [AllowEmptyString()] [string] $Facts)
    $f = @{}
    foreach ($line in $Facts -split "`r?`n") { if ($line -match '^(\w+)=(.*)$') { $f[$Matches[1]] = $Matches[2].Trim() } }
    $problems = [System.Collections.Generic.List[string]]::new()
    if ($server = Get-MultiplexLinuxServerProblem -Facts $Facts) { $problems.Add($server) }
    elseif (-not $f['buildx']) {
        $problems.Add("The server's Docker has no buildx plugin, which reads the image's digest from the registry. Install the docker-buildx-plugin package. ($($f['buildxerr']))")
    }
    $getCosign = 'Install it for the SSH user, without sudo: download cosign-linux-amd64 from https://github.com/sigstore/cosign/releases, check it against that release''s cosign_checksums.txt, and save it as ~/.local/bin/cosign (mode 755).'
    if (-not $f['cosign']) {
        $problems.Add("cosign is not installed where the job looks (~/.local/bin, /usr/local/bin, /usr/bin, /bin), so the server cannot verify where an image was built. $getCosign")
    }
    elseif (-not ($f['cosign'] -match '^v?(\d+)\.') -or [int]$Matches[1] -lt 3) {
        # GitHub's attestations are Sigstore bundles in the registry, which cosign reads by default from 3.0 on.
        $problems.Add("The server's cosign is $($f['cosign']); the job needs 3.0 or newer to read GitHub's attestations. $getCosign")
    }
    # registry=denied does not hold the install back: each run of the job says how to sign in until it can read the image.
    if ($f['registry'] -like 'error*') {
        $problems.Add("The server could not reach ghcr.io/intellitect-dev/multiplex-server: $($f['registry'] -replace '^error:\s*', '')")
    }
    if ($f['installed'] -ne 'yes') {
        $problems.Add('Multiplex has not been deployed to this server yet (~/multiplex/.env and multiplex.env are missing). Deploy it once with Deploy-MultiplexLinux.ps1 -Target ..., which also adds the Tailscale device; then run this again.')
    }
    if ($f['scheduler'] -notin 'systemd', 'cron') {
        $problems.Add('The server has neither a systemd user session nor crontab, so nothing can run the auto-deploy on a schedule.')
    }
    return [string[]]$problems
}

function Invoke-MultiplexAutoDeployInstall {
    <#
    Installs the auto-deploy (#328) on a server Multiplex already runs on. Re-running it is safe and
    updates the job:
      1. checks everything the job needs, and lists every missing piece at once -- nothing changes before this passes;
      2. writes ~/multiplex/auto-deploy.sh from -DeployFolder;
      3. installs a systemd user timer that runs it every 5 minutes (with lingering, so it runs while
         nobody is signed in) and starts a first run; where lingering cannot be turned on, a crontab
         line does the same and logs to the journal through logger.
    -Remote runs a bash script on the server and returns @{ ExitCode; Output }. Returns how it is
    scheduled (systemd or cron).
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] [scriptblock] $Remote,
        [string] $DeployFolder = (Join-Path $PSScriptRoot '..' 'deploy' 'linux'))
    $root = $script:RemoteRoot

    Write-Host 'Checking the server...'
    $check = Invoke-MultiplexLinuxStep $Remote 'auto-check' -AllowFailure -Body @"
set +e
export PATH="`$HOME/.local/bin:`$PATH"
echo "arch=`$(uname -m)"
if v=`$(docker version --format '{{.Server.Version}}' 2>&1); then echo "docker=`$v"; else echo "dockererr=`$(printf '%s' "`$v" | tr '\n' ' ')"; fi
if v=`$(docker compose version --short 2>&1); then echo "compose=`$v"; else echo "composeerr=`$(printf '%s' "`$v" | tr '\n' ' ')"; fi
if v=`$(docker buildx version 2>&1); then echo "buildx=`$v"; else echo "buildxerr=`$(printf '%s' "`$v" | tr '\n' ' ')"; fi
v=`$(PATH="`$HOME/.local/bin:/usr/local/bin:/usr/bin:/bin" cosign version 2>/dev/null | sed -n 's/^GitVersion:[[:space:]]*//p'); echo "cosign=`$v"
if v=`$(docker buildx imagetools inspect ghcr.io/intellitect-dev/multiplex-server:main --format '{{.Manifest.Digest}}' 2>&1); then echo registry=ok
elif printf '%s' "`$v" | grep -qiE 'denied|unauthorized|forbidden'; then echo registry=denied
elif printf '%s' "`$v" | grep -qiE 'not found|manifest unknown'; then echo registry=absent
else echo "registry=error: `$(printf '%s' "`$v" | tr '\n' ' ')"; fi
if [ -f '$root/.env' ] && [ -f '$root/multiplex.env' ]; then echo installed=yes; else echo installed=no; fi
export XDG_RUNTIME_DIR="`${XDG_RUNTIME_DIR:-/run/user/`$(id -u)}"
if systemctl --user show-environment >/dev/null 2>&1; then echo scheduler=systemd; elif command -v crontab >/dev/null 2>&1; then echo scheduler=cron; else echo scheduler=none; fi
"@
    $problems = Get-MultiplexAutoDeployProblem -Facts "$($check.Output)"
    if ($problems) { throw "The server is not ready for the auto-deploy:`n- $($problems -join "`n- ")" }
    if ("$($check.Output)" -match '(?m)^registry=denied\s*$') {
        Write-Warning ('ghcr.io refused this server''s login, so the job cannot read the private image yet. Each run says so until it can. ' +
            'To fix it, sign in to the server as the SSH user and run: docker login ghcr.io -u <your GitHub user name>. As the password, paste a classic personal access token with only the read:packages scope.')
    }

    $job = (Get-Content -Raw -LiteralPath (Join-Path $DeployFolder 'auto-deploy.sh')) -replace "`r`n", "`n"
    $service = @'
[Unit]
Description=Multiplex auto-deploy: runs the newest attested image from main (#328)

[Service]
Type=oneshot
Environment=PATH=%h/.local/bin:/usr/local/bin:/usr/bin:/bin
ExecStart=%h/multiplex/auto-deploy.sh
TimeoutStartSec=20min
'@ -replace "`r`n", "`n"
    $timer = @'
[Unit]
Description=Runs the Multiplex auto-deploy every 5 minutes (#328)

[Timer]
OnStartupSec=2min
OnUnitActiveSec=5min
RandomizedDelaySec=30s

[Install]
WantedBy=timers.target
'@ -replace "`r`n", "`n"

    Write-Host 'Installing the auto-deploy job...'
    $units = '.config/systemd/user'
    $install = Invoke-MultiplexLinuxStep $Remote 'auto-install' -Failure 'Could not install the auto-deploy.' -Body @"
$(New-MultiplexRemoteFileScript -Path "$root/auto-deploy.sh" -Content $job)
chmod 700 "`$HOME/$root/auto-deploy.sh"
export XDG_RUNTIME_DIR="`${XDG_RUNTIME_DIR:-/run/user/`$(id -u)}"
if loginctl enable-linger "`$(id -un)" >/dev/null 2>&1 && systemctl --user show-environment >/dev/null 2>&1; then
mkdir -p "`$HOME/$units"
$(New-MultiplexRemoteFileScript -Path "$units/multiplex-auto-deploy.service" -Content $service)
$(New-MultiplexRemoteFileScript -Path "$units/multiplex-auto-deploy.timer" -Content $timer)
crontab -l 2>/dev/null | grep -v 'multiplex/auto-deploy.sh' | crontab - 2>/dev/null || true
systemctl --user daemon-reload
systemctl --user enable multiplex-auto-deploy.timer 2>&1
systemctl --user restart multiplex-auto-deploy.timer
systemctl --user start --no-block multiplex-auto-deploy.service
echo mode=systemd
else
command -v crontab >/dev/null 2>&1 || { echo "Lingering could not be turned on for `$(id -un) (as root: loginctl enable-linger `$(id -un)), and there is no crontab to fall back on."; exit 1; }
(crontab -l 2>/dev/null | grep -v 'multiplex/auto-deploy.sh'; echo "*/5 * * * * PATH=`$HOME/.local/bin:/usr/local/bin:/usr/bin:/bin `$HOME/$root/auto-deploy.sh 2>&1 | logger -t multiplex-auto-deploy") | crontab -
echo mode=cron
fi
"@
    $mode = if ("$($install.Output)" -match '(?m)^mode=(\w+)') { $Matches[1] } else { 'unknown' }
    return [pscustomobject]@{ Mode = $mode }
}

Export-ModuleMember -Function ConvertTo-MultiplexEnvFile, Get-MultiplexLinuxServerEnvironment, ConvertFrom-MultiplexTailscaleStatus,
    Get-MultiplexLinuxServerProblem, Test-MultiplexSshTarget, Get-MultiplexRemoteInvocation, Get-MultiplexTool, New-MultiplexRemoteFileScript, Invoke-MultiplexLinuxDeploy,
    Get-MultiplexAutoDeployProblem, Invoke-MultiplexAutoDeployInstall
