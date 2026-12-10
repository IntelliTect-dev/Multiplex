#!/usr/bin/env bash
# Multiplex auto-deploy (#328). Runs on the Linux host as the deploy user, from a systemd user timer
# (or cron) that scripts/Install-MultiplexAutoDeploy.ps1 installs. Each run:
#   1. reads the digest of ghcr.io/intellitect-dev/multiplex-server:main, which the deploy-image
#      workflow tags after every green ci run on main; a digest already settled ends the run quietly;
#   2. verifies the image's build provenance with cosign BEFORE running anything from it: it must be
#      signed by this repository's deploy-image.yml on refs/heads/main through GitHub Actions' issuer;
#   3. pulls it by digest, checks the installed providers with it (--check-providers), takes the
#      compose files out of the image, points .env at the digest and runs docker compose up -d;
#   4. checks that the server runs that image, answers /healthz and can start Chrome; on failure puts
#      the previous image and files back.
# Nothing reaches into the host: it only reads from GitHub's registry and Sigstore. Whoever can push to
# main (or change deploy-image.yml there) decides what runs here: main's branch protection is the gate.
# A manual Deploy-MultiplexLinux.ps1 run stays in place until the next image from main.
# identity.env is never written or read. ~/multiplex/notify-failure, when it exists and is executable,
# is called with a one-line message on a failure that needs a person (the same message at most daily).
set -uo pipefail

readonly IMAGE_REPO='ghcr.io/intellitect-dev/multiplex-server'
readonly SIGNER='https://github.com/IntelliTect-dev/Multiplex/.github/workflows/deploy-image.yml@refs/heads/main'
readonly ISSUER='https://token.actions.githubusercontent.com'
readonly PREDICATE='https://slsa.dev/provenance/v1'
readonly ROOT="$HOME/multiplex"
# The last digest this job settled (deployed, or gave up on), so a bad image is tried once, not every run.
readonly STATE="$ROOT/.auto-deploy-last"
# Written while the running server is being switched; found at the start of a run, it means a run was
# cut off half-way (reboot, kill), and the previous image is put back.
readonly SWITCHING="$ROOT/.auto-deploy-switching"
# Failures the next run may get past (network, registry, Sigstore): "<count>" and "<digest> <count>".
readonly TRANSIENT="$ROOT/.auto-deploy-transient"
readonly VERIFY_FAILS="$ROOT/.auto-deploy-verify-fails"
readonly NOTIFIED="$ROOT/.auto-deploy-notified"
readonly BACKUP="$ROOT/.auto-deploy-previous"
readonly FILES='compose.yaml serve.json chrome-seccomp.json'
# The scheduled jobs (#396): their scripts, the image they were last installed from, and where their timers go.
readonly JOBS="$ROOT/jobs"
readonly JOBS_FROM="$ROOT/.jobs-installed"
readonly UNITS="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"
readonly HEALTH_TRIES=40 HEALTH_INTERVAL=3
# Transient failures in a row before a person hears of them (12 runs = about an hour).
readonly TRANSIENT_NOTIFY_AFTER=12
# Failed provenance checks of one digest before it is given up on (a Sigstore outage is not a forgery).
readonly VERIFY_TRIES=3

log() { printf '%s\n' "$*"; }
notify() {
    [ -x "$ROOT/notify-failure" ] || return 0
    # The same message at most once a day.
    if [ "$(cat "$NOTIFIED" 2>/dev/null)" = "$1" ] && [ -n "$(find "$NOTIFIED" -mmin -1440 2>/dev/null)" ]; then return 0; fi
    printf '%s' "$1" > "$NOTIFIED" 2>/dev/null
    "$ROOT/notify-failure" "$1" >/dev/null 2>&1 || log 'The failure hook (notify-failure) did not run cleanly.'
}
# A failure that needs a person: logged, sent to the hook, and the run ends non-zero.
fail() { log "FAILED: $1"; notify "Multiplex auto-deploy failed: $1"; exit 1; }
# As fail, and this digest is not tried again until main moves on (or $STATE is removed).
give_up() { echo "$digest" > "$STATE"; rm -f "$VERIFY_FAILS"; fail "$1 To try it again: rm $STATE"; }
# A failure the next run may get past by itself: logged; a person hears of it once it keeps happening.
transient() {
    local n
    n=$(( $(cat "$TRANSIENT" 2>/dev/null || echo 0) + 1 ))
    echo "$n" > "$TRANSIENT"
    log "Not deployed this time ($n in a row): $1"
    [ "$n" -eq "$TRANSIENT_NOTIFY_AFTER" ] && notify "Multiplex auto-deploy has not deployed for $n runs in a row: $1"
    exit 1
}

# The package is private: the job reads it with the login `docker login ghcr.io` stored for this user,
# which docker, buildx and cosign all use. Whether registry output $1 is ghcr.io refusing that login
# (none stored, expired, revoked, or a token without read:packages) rather than an outage. Only ghcr.io's
# own answers count, and each holds a space, which no certificate subject in a cosign error can: a
# forged image never passes for a login problem, and a 403 from a blob mirror stays an outage.
login_refused() {
    printf '%s' "$1" | grep -qiE 'https://ghcr\.io/(token|v2/)[^ ]*: (401 unauthorized|403 forbidden|unauthorized: authentication required|denied: )|error from registry: (unauthorized|denied)'
}
# Ends the run when ghcr.io refused the login: nothing ran, and the image is not held against.
registry_login() {
    log "$1"
    fail "ghcr.io refused the login, so this job cannot read the private image $IMAGE_REPO. The stored login is missing or expired, or its token may not read packages. To fix it, sign in to this server as $(id -un) and run: docker login ghcr.io -u <your GitHub user name>. As the password, paste a classic personal access token with only the read:packages scope. Nothing was deployed, and the running server was left as it was."
}

cd "$ROOT" 2>/dev/null || fail "$ROOT does not exist; deploy once with Deploy-MultiplexLinux.ps1 first."
{ [ -f .env ] && [ -f multiplex.env ]; } || fail "$ROOT has no .env or multiplex.env; deploy once with Deploy-MultiplexLinux.ps1 first."

exec 9>"$ROOT/.auto-deploy.lock"
flock -n 9 || { log 'Another auto-deploy run is in progress; skipping this one.'; exit 0; }

staging=''
trap '[ -n "$staging" ] && rm -rf "$staging"' EXIT

# The image .env names, quoted or not.
image_in() { sed -n "s/^MULTIPLEX_IMAGE=['\"]\{0,1\}\([^'\"]*\)['\"]\{0,1\}\$/\1/p" "$1" 2>/dev/null; }

# Whether the server runs image $1, answers /healthz and can start Chrome.
healthy() {
    local i running cid
    for ((i = 0; i < HEALTH_TRIES; i++)); do
        docker compose exec -T tailscale wget -qO- -T 5 http://127.0.0.1:5190/healthz >/dev/null 2>&1 && break
        sleep "$HEALTH_INTERVAL"
    done
    if [ "$i" -ge "$HEALTH_TRIES" ]; then
        log 'The server did not answer /healthz. Its log:'
        docker compose logs --no-color --tail 40 multiplex 2>&1
        return 1
    fi
    cid=$(docker compose ps -q multiplex 2>/dev/null)
    running=$(docker inspect --format '{{.Config.Image}}' "$cid" 2>/dev/null)
    # An .env this job cannot read names no image to compare with.
    if [ -n "$1" ] && [ "$running" != "$1" ]; then
        log "The server runs '$running', not $1."
        return 1
    fi
    if ! out=$(docker compose exec -T multiplex sh /check-chrome.sh 2>&1); then
        log "$out"
        log 'Chrome does not start in the server container.'
        return 1
    fi
}

# Installs the scheduled jobs (#396) that image $1 carries in /deploy/jobs, once per image: the scripts to
# ~/multiplex/jobs (owner only) and the systemd user units, then enables and (re)starts every timer, so a changed
# schedule applies. A job a later image drops is not removed. The jobs' own
# settings and state in ~/multiplex/jobs are kept. A failure is reported but never touches the running server.
install_jobs() {
    local image="$1" cid dir f dest mode timers=''
    [ -n "$image" ] || return 0
    [ "$(cat "$JOBS_FROM" 2>/dev/null)" = "$image" ] && return 0
    if ! systemctl --user show-environment >/dev/null 2>&1; then
        log 'Scheduled jobs need systemd user timers, which this host does not offer; they were not installed.'
        echo "$image" > "$JOBS_FROM"
        return 0
    fi
    if ! pwsh -NoProfile -NonInteractive -Command "exit 0" >/dev/null 2>&1; then
        notify 'Multiplex auto-deploy did not install the scheduled jobs: they need PowerShell (pwsh) on this server, at a path such as /usr/bin. Install it; the next run installs them.'
        log 'Scheduled jobs need pwsh, which is not installed; they were not installed.'
        return 0
    fi
    dir=$(mktemp -d "$ROOT/.jobs.XXXXXX") || { notify "Multiplex auto-deploy could not install the scheduled jobs: no folder in $ROOT."; return 0; }
    if ! cid=$(docker create "$image" 2>&1); then
        rm -rf "$dir"
        log "Could not open $image to take its scheduled jobs: $cid"
        return 0
    fi
    if ! docker cp "$cid:/deploy/jobs/." "$dir/" >/dev/null 2>&1; then
        docker rm -f "$cid" >/dev/null 2>&1
        rm -rf "$dir"
        log 'Took no scheduled jobs from this image (it may carry none); the next run looks again.'
        return 0
    fi
    docker rm -f "$cid" >/dev/null 2>&1
    if ! { mkdir -p "$JOBS" "$UNITS" && chmod 700 "$JOBS"; }; then
        rm -rf "$dir"
        notify "Multiplex auto-deploy could not install the scheduled jobs: could not make $JOBS or $UNITS."
        return 0
    fi
    for f in "$dir"/*; do
        [ -f "$f" ] || continue
        case "$f" in
            *.service | *.timer) dest="$UNITS" mode=644 ;;
            *) dest="$JOBS" mode=600 ;;
        esac
        install -m "$mode" "$f" "$dest/" \
            || { rm -rf "$dir"; notify "Multiplex auto-deploy could not install the scheduled job file $(basename "$f")."; return 0; }
        case "$f" in *.timer) timers="$timers $(basename "$f")" ;; esac
    done
    rm -rf "$dir"
    if [ -n "$timers" ] && ! out=$(systemctl --user daemon-reload 2>&1 && systemctl --user enable $timers 2>&1 && systemctl --user restart $timers 2>&1); then
        log "$out"
        notify "Multiplex auto-deploy could not start the scheduled jobs' timers:$timers."
        return 0
    fi
    echo "$image" > "$JOBS_FROM"
    log "Installed the scheduled jobs; timers:${timers:- none}."
}

# Puts back the image and files from $BACKUP, then reports with $1 as the cause.
rollback() {
    local previous
    previous=$(image_in "$BACKUP/.env")
    log "Putting back ${previous:-the previous image}."
    cp -p "$BACKUP/.env" .env || fail "$1, and the previous .env could not be put back: the server may be down."
    for f in $FILES; do [ -f "$BACKUP/$f" ] && cp -p "$BACKUP/$f" "$f"; done
    rm -f "$SWITCHING"
    if docker compose up -d --force-recreate 2>&1 && healthy "$previous"; then
        give_up "$1; rolled back to the previous image, which is healthy."
    fi
    give_up "$1, and the previous image did not come back healthy either: the server is down."
}

if [ -f "$SWITCHING" ]; then
    digest=$(cat "$SWITCHING")
    log "A run was cut off while switching to $digest."
    rollback "an earlier run was cut off while switching to $IMAGE_REPO@$digest"
fi

if ! digest=$(docker buildx imagetools inspect "$IMAGE_REPO:main" --format '{{.Manifest.Digest}}' 2>&1); then
    login_refused "$digest" && registry_login "$digest"
    transient "could not read $IMAGE_REPO:main: $digest"
fi
[[ "$digest" =~ ^sha256:[0-9a-f]{64}$ ]] || transient "the registry answered '$digest' for $IMAGE_REPO:main, not a digest."
# Nothing new to deploy: when the server runs this verified digest, its scheduled jobs are installed if they are not
# yet (the first run of a job that came from an image without them, or a failed install). A digest given up on, or a
# manual deploy, installs nothing here.
if [ "$(cat "$STATE" 2>/dev/null)" = "$digest" ]; then
    rm -f "$TRANSIENT"
    [ "$(image_in .env)" = "$IMAGE_REPO@$digest" ] && install_jobs "$IMAGE_REPO@$digest"
    exit 0
fi

new="$IMAGE_REPO@$digest"
short="${digest:7:12}"
log "New image on main: $new"

command -v cosign >/dev/null 2>&1 \
    || fail 'cosign is not installed, so no image can be verified; run scripts/Install-MultiplexAutoDeploy.ps1 again.'
if ! out=$(cosign verify-attestation --type "$PREDICATE" --certificate-identity "$SIGNER" \
        --certificate-oidc-issuer "$ISSUER" "$new" 2>&1 >/dev/null); then
    login_refused "$out" && registry_login "$out"
    log "$out"
    seen='' tries=''
    [ -f "$VERIFY_FAILS" ] && read -r seen tries < "$VERIFY_FAILS"
    [ "${seen:-}" = "$digest" ] || tries=0
    tries=$(( ${tries:-0} + 1 ))
    echo "$digest $tries" > "$VERIFY_FAILS"
    [ "$tries" -ge "$VERIFY_TRIES" ] \
        || transient "image $short did not pass the provenance check (try $tries of $VERIFY_TRIES); nothing from it was run."
    give_up "image $short did not pass the provenance check $tries times, so nothing from it was run."
fi
rm -f "$VERIFY_FAILS"
log 'Provenance verified: built by deploy-image.yml on main.'

if ! out=$(docker pull -q "$new" 2>&1); then
    login_refused "$out" && registry_login "$out"
    log "$out"
    transient "could not pull $new."
fi

mkdir -p providers
if ! out=$(docker run --rm --entrypoint dotnet -e Multiplex__DataPath=/tmp/multiplex-check \
        -e Multiplex__Providers__Path=/providers -v "$ROOT/providers:/providers:ro" \
        "$new" /app/Multiplex.Web.dll --check-providers 2>&1); then
    log "$out"
    give_up "image $short does not accept the installed providers; the running server was left as it was. Update or remove the provider first."
fi
log "$out"

# The compose files and the next job come from the verified image, never from an upload.
staging=$(mktemp -d "$ROOT/.incoming.XXXXXX") || fail "could not make a folder in $ROOT."
cid=$(docker create "$new") || transient "could not open image $short to take its compose files."
for f in $FILES auto-deploy.sh; do
    if ! docker cp "$cid:/deploy/$f" "$staging/$f" >/dev/null 2>&1; then
        docker rm -f "$cid" >/dev/null 2>&1
        give_up "image $short has no /deploy/$f; the running server was left as it was."
    fi
done
docker rm -f "$cid" >/dev/null 2>&1
rm -f "$TRANSIENT"
bash -n "$staging/auto-deploy.sh" 2>&1 || give_up "image $short carries an auto-deploy.sh that does not parse; the running server was left as it was."

rm -rf "$BACKUP" && mkdir -p "$BACKUP" && cp -p .env "$BACKUP/" \
    || fail "could not keep a copy of .env in $BACKUP; the running server was left as it was."
for f in $FILES; do
    [ ! -f "$f" ] || cp -p "$f" "$BACKUP/" || fail "could not keep a copy of $f in $BACKUP; the running server was left as it was."
done
previous=$(image_in .env)

echo "$digest" > "$SWITCHING" || fail "could not write $SWITCHING; the running server was left as it was."
recreate=''
# The Tailscale device reads serve.json only when it is recreated.
cmp -s serve.json "$staging/serve.json" || recreate='--force-recreate'
for f in $FILES; do cp -f "$staging/$f" "$f" || rollback "could not put $f in place"; done
(umask 077 && printf "MULTIPLEX_IMAGE='%s'\n" "$new" > .env.tmp && mv -f .env.tmp .env) || rollback 'could not write .env'
log "Starting $new."
docker compose up -d $recreate 2>&1 || rollback "image $short did not start (docker compose up failed)"
healthy "$new" || rollback "image $short failed its health check"
# Both hold the digest: one rename settles it, so no crash leaves a healthy deploy looking cut off.
mv -f "$SWITCHING" "$STATE"

# The next run uses the job from this verified image.
install -m 700 "$staging/auto-deploy.sh" "$ROOT/auto-deploy.sh.new" && mv -f "$ROOT/auto-deploy.sh.new" "$ROOT/auto-deploy.sh" \
    || fail "deployed $new, but could not update $ROOT/auto-deploy.sh."

# Keep the running image and the one before it; this job's other images go.
docker image ls --digests --format '{{.Repository}}@{{.Digest}}' "$IMAGE_REPO" 2>/dev/null | while read -r ref; do
    [ "$ref" = "$new" ] || [ "$ref" = "$previous" ] || [[ "$ref" == *'<none>' ]] || docker image rm "$ref" >/dev/null 2>&1 || true
done
log "Deployed $new: it runs, /healthz answers and Chrome starts."
install_jobs "$new"
