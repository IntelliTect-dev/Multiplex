#!/usr/bin/env bash
# Multiplex auto-deploy (#328). Runs on the Linux host as the deploy user, from a systemd user timer
# (or cron) that scripts/Install-MultiplexAutoDeploy.ps1 installs. Each run:
#   1. reads the digest of ghcr.io/intellitect-dev/multiplex-server:main, which the deploy-image
#      workflow pushes after every green ci run on main; a digest already tried ends the run quietly;
#   2. verifies the image's build provenance with cosign BEFORE running anything from it: it must be
#      signed by this repository's deploy-image.yml on refs/heads/main through GitHub Actions' issuer;
#   3. pulls it by digest, checks the installed providers with it (--check-providers), takes the
#      compose files out of the image, points .env at the digest and runs docker compose up -d;
#   4. checks /healthz and that Chrome starts; on failure puts the previous image and files back.
# Nothing reaches into the host: it only reads from GitHub's registry and Sigstore.
# A manual Deploy-MultiplexLinux.ps1 run stays in place until the next push to main.
# identity.env is never written or read. ~/multiplex/notify-failure, when it exists and is executable,
# is called with a one-line message on every failure that needs a person.
set -uo pipefail

readonly IMAGE_REPO='ghcr.io/intellitect-dev/multiplex-server'
readonly SIGNER='https://github.com/IntelliTect-dev/Multiplex/.github/workflows/deploy-image.yml@refs/heads/main'
readonly ISSUER='https://token.actions.githubusercontent.com'
readonly PREDICATE='https://slsa.dev/provenance/v1'
readonly ROOT="$HOME/multiplex"
# The last digest this job tried, whatever came of it, so a bad image is tried once, not every 5 minutes.
readonly STATE="$ROOT/.auto-deploy-last"
readonly BACKUP="$ROOT/.auto-deploy-previous"
readonly FILES='compose.yaml serve.json chrome-seccomp.json'
readonly HEALTH_TRIES=40 HEALTH_INTERVAL=3

log() { printf '%s\n' "$*"; }
notify() {
    if [ -x "$ROOT/notify-failure" ]; then
        "$ROOT/notify-failure" "$1" >/dev/null 2>&1 || log 'The failure hook (notify-failure) did not run cleanly.'
    fi
}
# A failure that needs a person: logged, sent to the hook, and the run ends non-zero.
fail() { log "FAILED: $1"; notify "Multiplex auto-deploy failed: $1"; exit 1; }
# A failure the next run may get past by itself (network, registry): logged only.
transient() { log "Not deployed this time: $1"; exit 1; }

cd "$ROOT" 2>/dev/null || fail "$ROOT does not exist; deploy once with Deploy-MultiplexLinux.ps1 first."
{ [ -f .env ] && [ -f multiplex.env ]; } || fail "$ROOT has no .env or multiplex.env; deploy once with Deploy-MultiplexLinux.ps1 first."

exec 9>"$ROOT/.auto-deploy.lock"
flock -n 9 || { log 'Another auto-deploy run is in progress; skipping this one.'; exit 0; }

staging=''
trap '[ -n "$staging" ] && rm -rf "$staging"' EXIT

digest=$(docker buildx imagetools inspect "$IMAGE_REPO:main" --format '{{.Manifest.Digest}}' 2>&1) \
    || transient "could not read $IMAGE_REPO:main: $digest"
[[ "$digest" =~ ^sha256:[0-9a-f]{64}$ ]] || transient "the registry answered '$digest' for $IMAGE_REPO:main, not a digest."
[ "$(cat "$STATE" 2>/dev/null)" = "$digest" ] && exit 0

new="$IMAGE_REPO@$digest"
short="${digest:7:12}"
log "New image on main: $new"

if ! command -v cosign >/dev/null 2>&1; then
    fail 'cosign is not installed, so no image can be verified; run scripts/Install-MultiplexAutoDeploy.ps1 again.'
fi
if ! out=$(cosign verify-attestation --type "$PREDICATE" --certificate-identity "$SIGNER" \
        --certificate-oidc-issuer "$ISSUER" "$new" 2>&1 >/dev/null); then
    log "$out"
    echo "$digest" > "$STATE"
    fail "image $short did not pass the provenance check, so nothing from it was run. To try it again: rm $STATE"
fi
log 'Provenance verified: built by deploy-image.yml on main.'

docker pull -q "$new" >/dev/null 2>&1 || transient "could not pull $new."
echo "$digest" > "$STATE"

mkdir -p providers
if ! out=$(docker run --rm --entrypoint dotnet -e Multiplex__DataPath=/tmp/multiplex-check \
        -e Multiplex__Providers__Path=/providers -v "$ROOT/providers:/providers:ro" \
        "$new" /app/Multiplex.Web.dll --check-providers 2>&1); then
    log "$out"
    fail "image $short does not accept the installed providers; the running server was left as it was."
fi
log "$out"

# The compose files come from the verified image, never from an upload.
staging=$(mktemp -d "$ROOT/.incoming.XXXXXX")
cid=$(docker create "$new") || fail "could not open image $short to take its compose files."
for f in $FILES auto-deploy.sh; do
    if ! docker cp "$cid:/deploy/$f" "$staging/$f" >/dev/null 2>&1; then
        docker rm -f "$cid" >/dev/null 2>&1
        fail "image $short has no /deploy/$f; the running server was left as it was."
    fi
done
docker rm -f "$cid" >/dev/null 2>&1

rm -rf "$BACKUP" && mkdir -p "$BACKUP"
cp -p .env $FILES "$BACKUP/" 2>/dev/null
previous=$(sed -n "s/^MULTIPLEX_IMAGE='\(.*\)'\$/\1/p" .env)

healthy() {
    local i
    for ((i = 0; i < HEALTH_TRIES; i++)); do
        docker compose exec -T tailscale wget -qO- -T 5 http://127.0.0.1:5190/healthz >/dev/null 2>&1 && break
        sleep "$HEALTH_INTERVAL"
    done
    if [ "$i" -ge "$HEALTH_TRIES" ]; then
        log 'The server did not answer /healthz. Its log:'
        docker compose logs --no-color --tail 40 multiplex 2>&1
        return 1
    fi
    if ! out=$(docker compose exec -T multiplex sh /check-chrome.sh 2>&1); then
        log "$out"
        log 'Chrome does not start in the server container.'
        return 1
    fi
}

rollback() {
    log "Putting back ${previous:-the previous image}."
    cp -p "$BACKUP/.env" .env
    for f in $FILES; do [ -f "$BACKUP/$f" ] && cp -p "$BACKUP/$f" "$f"; done
    if docker compose up -d --force-recreate 2>&1 && healthy; then
        fail "image $short failed ($1); rolled back to the previous image, which is healthy."
    fi
    fail "image $short failed ($1), and the previous image did not come back healthy either: the server is down."
}

recreate=''
# The Tailscale device reads serve.json only when it is recreated.
cmp -s serve.json "$staging/serve.json" || recreate='--force-recreate'
for f in $FILES; do cp -f "$staging/$f" "$f"; done
(umask 077 && printf "MULTIPLEX_IMAGE='%s'\n" "$new" > .env.tmp && mv -f .env.tmp .env)
log "Starting $new."
docker compose up -d $recreate 2>&1 || rollback 'docker compose up failed'
healthy || rollback 'its health check failed'

# The next run uses the job from this verified image.
install -m 700 "$staging/auto-deploy.sh" "$ROOT/auto-deploy.sh.new" && mv -f "$ROOT/auto-deploy.sh.new" "$ROOT/auto-deploy.sh"

# Keep the running image and the one before it; this job's other images go.
docker image ls --digests --format '{{.Repository}}@{{.Digest}}' "$IMAGE_REPO" 2>/dev/null | while read -r ref; do
    [ "$ref" = "$new" ] || [ "$ref" = "$previous" ] || [[ "$ref" == *'<none>' ]] || docker image rm "$ref" >/dev/null 2>&1 || true
done
log "Deployed $new: /healthz answers and Chrome starts."
