#!/usr/bin/env bash
set -euo pipefail
# Isolated image qualification. Never use this harness in an installation directory.
[[ "${CI:-}" == true ]] || { echo 'Run only on a disposable CI runner.' >&2; exit 2; }
ROOT="$(cd "${BASH_SOURCE[0]%/*}/../.." && pwd)"
FIXTURE="$ROOT/allstarr.Tests/Fixtures/LegacyV2"
FAKE="$ROOT/tools/tests/fake_jellyfin.py"
CHECKS="$ROOT/tools/tests/v2_upgrade_checks.py"
FAKE_SUBSONIC="$ROOT/tools/tests/fake_subsonic.py"
# The compose file names this image; each phase points the tag at the release under test.
COMPOSE_IMAGE=ghcr.io/sopat712/allstarr:latest
V2_IMAGE=ghcr.io/sopat712/allstarr:2.0.4
# 2.0.4 stopped at start in Subsonic mode; 2.0.5 runs there, so the Subsonic installation is made by version 2 itself.
V2_SUBSONIC_IMAGE=ghcr.io/sopat712/allstarr:2.0.5
V3_IMAGE=allstarr-v2-qualification:current
# The newest public version 3 release, which an installation is updated from. Raise it with each release.
PREVIOUS_IMAGE=ghcr.io/sopat712/allstarr:3.0.0-beta.16
# Version 3 refuses a data or cache folder on tmpfs, as /tmp is on some hosts, so the folders never default to /tmp:
# they go under ALLSTARR_QUALIFICATION_DIR, else the CI runner's temp folder, else TMPDIR, else this checkout.
WORK_ROOT="${ALLSTARR_QUALIFICATION_DIR:-${RUNNER_TEMP:-${TMPDIR:-$ROOT}}}"
WORK="$(mktemp -d "$WORK_ROOT/v2-qualification.XXXXXX")"
# The Subsonic installation's folders; the same compose project, so every cleanup below also removes its container.
SWORK="$WORK/subsonic"
# An installation from the first version 2 compose files, moved by an image updater.
EWORK="$WORK/early"
# A new installation: version 3's own compose file and an empty data folder, in a compose project of its own. The
# update from the previous release uses the same project with another folder and image.
FWORK="$WORK/fresh"
FIMAGE="$V3_IMAGE"
PROJECT="v2-qualification-${GITHUB_RUN_ID:-$$}"
FPROJECT="$PROJECT-fresh"
MOCK_PID=""
SUBSONIC_PID=""
[[ -z "$(docker ps -aq --filter name='^allstarr$')" ]] || { echo 'An allstarr container already exists; refusing.' >&2; exit 2; }
compose() { docker compose --project-name "$PROJECT" --project-directory "$WORK" -f "$FIXTURE/docker-compose.yml" -f "$WORK/harness.yml" "$@"; }
compose_subsonic() { docker compose --project-name "$PROJECT" --project-directory "$SWORK" -f "$FIXTURE/docker-compose.yml" -f "$WORK/harness.yml" "$@"; }
compose_early() { docker compose --project-name "$PROJECT" --project-directory "$EWORK" -f "$FIXTURE/docker-compose.yml" -f "$WORK/harness.yml" -f "$EWORK/early.yml" "$@"; }
compose_fresh() {
  ALLSTARR_IMAGE="$FIMAGE" ALLSTARR_DATA_PATH="$FWORK/data" docker compose --project-name "$FPROJECT" \
    --project-directory "$FWORK" -f "$ROOT/docker-compose.yml" -f "$FWORK/harness.yml" "$@"
}
cleanup() {
  local result=$?
  trap - EXIT
  if [[ "$result" != 0 ]]; then
    [[ ! -f "$WORK/harness.yml" ]] || compose logs --no-color --tail=150 allstarr || true
    [[ ! -d "$FWORK/data" ]] || compose_fresh logs --no-color --tail=150 allstarr || true
    [[ ! -f "$WORK/fixture.json" ]] || python3 "$FAKE" report "$WORK/fixture.json" || true
    [[ ! -f "$SWORK/fixture.json" ]] || python3 "$FAKE_SUBSONIC" report "$SWORK/fixture.json" || true
  fi
  [[ ! -f "$WORK/harness.yml" ]] || compose down --remove-orphans >/dev/null 2>&1 || true
  [[ ! -d "$FWORK/data" ]] || compose_fresh down --remove-orphans >/dev/null 2>&1 || true
  docker compose --project-name "$PROJECT" --project-directory "$WORK" -f "$FIXTURE/docker-compose.yml" down --remove-orphans >/dev/null 2>&1 || true
  [[ -z "$MOCK_PID" ]] || kill "$MOCK_PID" 2>/dev/null || true
  [[ -z "$SUBSONIC_PID" ]] || kill "$SUBSONIC_PID" 2>/dev/null || true
  # The containers write their folders as root.
  sudo rm -rf -- "$WORK" 2>/dev/null || rm -rf -- "$WORK" 2>/dev/null || true
  exit "$result"
}
trap cleanup EXIT
phase() { curl --fail --silent --show-error --max-time 5 -X POST "http://127.0.0.1:18096/__harness/phase?name=$1"; echo "== $1"; }
wait_health() {
  for _ in $(seq 1 90); do
    if curl --fail --silent --max-time 5 http://127.0.0.1:5274/health >/dev/null; then return 0; fi
    sleep 2
  done
  curl --fail --silent --show-error --max-time 5 http://127.0.0.1:5274/health >/dev/null
}
check_relay() {
  curl --fail --silent --show-error http://127.0.0.1:5274/System/Info/Public |
    python3 -c 'import json,sys; assert json.load(sys.stdin)["ServerName"] == "native-fixture"'
}
# Allstarr restarts itself inside the running container, so a start is the container's own or one its log announces.
started_at() {
  local start
  start="$(docker inspect -f '{{.State.StartedAt}}' "${1:-allstarr}")" || return 1
  echo "$start $(docker logs "${1:-allstarr}" 2>&1 | grep -c 'starts again inside the same container' || true)"
}
# Owned by version 2: the .env file and everything in its cache, download and kept folders except version 3's data folder.
v2_owned_checksums() {
  (cd "$WORK" && sudo find .env cache downloads kept -type f ! -path 'cache/allstarr-v3/*' -print0 | sort -z | xargs -0 -r sudo sha256sum)
}
# Calls the dashboard API the way the dashboard does: one cookie session per sign-in, JSON bodies, PascalCase answers.
admin() {
  local jar=$1 method=$2 path=$3 body=$4 out=$5 code
  local args=(--silent --show-error --max-time 300 -o "$out" -w '%{http_code}' -b "$jar" -c "$jar"
    -X "$method" -H 'Accept: application/json')
  if [[ -n "$body" ]]; then
    args+=(-H 'Content-Type: application/json' --data-binary "@$body")
  elif [[ "$method" == POST ]]; then
    args+=(-H 'Content-Type: application/json' --data-binary '')
  fi
  code="$(curl "${args[@]}" "http://127.0.0.1:5275$path")"
  if [[ "$code" != 2* ]]; then
    echo "$method $path answered HTTP $code:" >&2
    cat "$out" >&2 || true
    echo >&2
    return 1
  fi
}
sign_in() {
  python3 "$CHECKS" login-body "$WORK/fixture.json" "$WORK/login-request.json"
  admin "$1" POST /api/admin/auth/login "$WORK/login-request.json" "$WORK/login.json"
  python3 "$CHECKS" login "$WORK/fixture.json" "$WORK/login.json"
}
subsonic_phase() { curl --fail --silent --show-error --max-time 5 -X POST "http://127.0.0.1:14533/__harness/phase?name=$1"; echo "== $1"; }
# A music app's ping with token credentials, relayed through the music port to the Subsonic server.
check_subsonic_relay() {
  curl --fail --silent --show-error --max-time 10 \
    "http://127.0.0.1:5274/rest/ping.view?$(python3 "$CHECKS" subsonic-ping-query "$SWORK/fixture.json")" > "$SWORK/ping.json"
  python3 "$CHECKS" subsonic-ping "$SWORK/fixture.json" "$SWORK/ping.json"
}
sign_in_subsonic() {
  # manage-playlists: the administrator also allows Allstarr to keep their Subsonic password (the sign-in checkbox).
  python3 "$CHECKS" "login-body${2:+-manage}" "$SWORK/fixture.json" "$SWORK/login-request.json"
  admin "$1" POST /api/admin/auth/login "$SWORK/login-request.json" "$SWORK/login.json"
  python3 "$CHECKS" login "$SWORK/fixture.json" "$SWORK/login.json"
}
subsonic_owned_checksums() {
  (cd "$SWORK" && sudo find .env cache downloads kept -type f ! -path 'cache/allstarr-v3/*' -print0 | sort -z | xargs -0 -r sudo sha256sum)
}
# The import ends the process on purpose and starts it again.
wait_restart() {
  for _ in $(seq 1 90); do
    current="$(started_at "${2:-allstarr}" 2>/dev/null || true)"
    if [[ -n "$current" && "$current" != "$1" ]]; then return 0; fi
    sleep 2
  done
  echo 'The container did not restart after the import.' >&2
  return 1
}
sha256sum "$FIXTURE/docker-compose.yml" "$FIXTURE/example.env" > "$WORK/fixture-sha256"
mkdir -p "$WORK/cache" "$WORK/downloads" "$WORK/kept"
# A version 2 .env from the public example with new fake credentials and three playlists in the long form.
python3 "$CHECKS" prepare "$FIXTURE/example.env" "$WORK"
printf 'legacy kept bytes\n' > "$WORK/kept/unidentified.flac"
printf 'legacy download bytes\n' > "$WORK/downloads/unidentified.flac"
printf 'legacy cache bytes\n' > "$WORK/cache/legacy-entry"
python3 -u "$FAKE" serve "$WORK/fixture.json" > "$WORK/fake/server.log" 2>&1 &
MOCK_PID=$!
for _ in $(seq 1 50); do
  if curl --fail --silent --max-time 2 -X POST 'http://127.0.0.1:18096/__harness/phase?name=setup' 2>/dev/null; then break; fi
  sleep 0.2
done
phase setup
# The old image reference and Compose input stay unchanged: this local build is never pushed.
docker build -t "$V3_IMAGE" "$ROOT"
if timeout 20s docker run --rm "$V3_IMAGE" > "$WORK/unmounted.log" 2>&1; then
  echo 'An unmounted container unexpectedly started.' >&2
  exit 1
fi
grep -q 'persistent local data folder' "$WORK/unmounted.log"
# Supply a host alias only for the fake backend; no storage, listener or application overrides. Outside names do not
# resolve, so neither release can send the fake credentials to a streaming or scrobbling service.
cat > "$WORK/harness.yml" <<'YAML'
services:
  allstarr:
    extra_hosts:
      - host.docker.internal:host-gateway
    dns:
      - 127.0.0.1
YAML

# Version 2 runs first, so the folders hold what it really leaves behind.
docker pull --quiet "$V2_IMAGE"
docker tag "$V2_IMAGE" "$COMPOSE_IMAGE"
phase v2-first
compose up -d --no-deps allstarr
wait_health
check_relay
compose down --remove-orphans
v2_owned_checksums > "$WORK/v2-owned.sha256"
test -s "$WORK/v2-owned.sha256"
cp "$WORK/.env" "$WORK/input.env"

# Upgrade by swapping only the image, as an automatic image update does: nobody opens the dashboard.
docker tag "$V3_IMAGE" "$COMPOSE_IMAGE"
phase v3-start
compose up -d --no-deps allstarr
first_start="$(started_at)"
# Version 3 imports version 2's settings by itself, then restarts once to load the saved media-server connection.
sudo python3 "$CHECKS" wait-import "$WORK" 180
wait_restart "$first_start"
wait_health
check_relay
docker logs allstarr > "$WORK/first-start.log" 2>&1 || true
grep -q 'settings on the first start of version 3' "$WORK/first-start.log" ||
  { echo 'The automatic import did not say what it imported.' >&2; exit 1; }
curl --fail --silent http://127.0.0.1:5275/ > "$WORK/admin.html"
test -s "$WORK/admin.html"
sudo test -s "$WORK/cache/allstarr-v3/allstarr.db"
sudo test -s "$WORK/cache/allstarr-v3/keyring.json"

# A music app keeps working before anyone opens the dashboard.
phase v3-app
python3 "$CHECKS" app "$WORK/fixture.json"
compose exec -T allstarr sha256sum /app/cache/allstarr-v3/keyring.json > "$WORK/previous-keyring.sha256"
compose restart allstarr
for attempt in $(seq 1 90); do
  if curl --fail --silent http://127.0.0.1:5274/health >/dev/null; then break; fi
  sleep 2
done
check_relay
cmp "$WORK/.env" "$WORK/input.env"
compose exec -T allstarr sha256sum /app/cache/allstarr-v3/keyring.json > "$WORK/current-keyring.sha256"
cmp "$WORK/current-keyring.sha256" "$WORK/previous-keyring.sha256"
test "$(cat "$WORK/kept/unidentified.flac")" = 'legacy kept bytes'
test "$(cat "$WORK/downloads/unidentified.flac")" = 'legacy download bytes'
test "$(cat "$WORK/cache/legacy-entry")" = 'legacy cache bytes'
sha256sum --check "$WORK/fixture-sha256"
echo 'Unchanged v2 layout: automatic import, one restart, a music app before the dashboard, persistent database/key ring and restart passed.'

# The dashboard shows the import as done, and importing the same file again changes nothing.
phase v3-import
sudo python3 "$CHECKS" database "$WORK/fixture.json" "$WORK" -
sudo python3 "$CHECKS" snapshot "$WORK" "$WORK/state-after-import.json"
sign_in "$WORK/again.jar"
admin "$WORK/again.jar" GET /api/admin/config/migration/status "" "$WORK/status-after.json"
python3 "$CHECKS" status "$WORK/status-after.json" done
admin "$WORK/again.jar" POST /api/admin/config/migration/preview-mounted "" "$WORK/preview-again.json"
python3 "$CHECKS" preview "$WORK/fixture.json" "$WORK/preview-again.json" again "$WORK/apply-again-request.json"
before_again="$(started_at)"
admin "$WORK/again.jar" POST /api/admin/config/migration/apply "$WORK/apply-again-request.json" "$WORK/apply-again.json"
python3 "$CHECKS" apply "$WORK/fixture.json" "$WORK/apply-again.json" again
sleep 5
[[ "$(started_at)" == "$before_again" ]] || { echo 'A repeated import restarted the container.' >&2; exit 1; }
wait_health
sudo python3 "$CHECKS" snapshot "$WORK" "$WORK/state-after-repeat.json"
python3 "$CHECKS" same "$WORK/state-after-import.json" "$WORK/state-after-repeat.json"

# Nothing version 2 owns changed.
(cd "$WORK" && sudo sha256sum --quiet --check v2-owned.sha256)
cmp "$WORK/.env" "$WORK/input.env"
sha256sum --check "$WORK/fixture-sha256"
echo 'Import passed: imported state, dashboard status, repeat and unchanged version 2 files.'

# Going back to version 2 on the same folders, then forward again.
compose down --remove-orphans
docker tag "$V2_IMAGE" "$COMPOSE_IMAGE"
phase v2-rollback
compose up -d --no-deps allstarr
wait_health
check_relay
compose down --remove-orphans
docker tag "$V3_IMAGE" "$COMPOSE_IMAGE"
phase v3-return
compose up -d --no-deps allstarr
wait_health
check_relay
sign_in "$WORK/return.jar"
admin "$WORK/return.jar" GET /api/admin/config/migration/status "" "$WORK/status-return.json"
python3 "$CHECKS" status "$WORK/status-return.json" done
sudo python3 "$CHECKS" snapshot "$WORK" "$WORK/state-after-return.json"
python3 "$CHECKS" same "$WORK/state-after-import.json" "$WORK/state-after-return.json"

# A /app/data mount added after the upgrade must stop the start instead of opening a new, empty installation beside
# the upgraded one in cache/allstarr-v3.
compose down --remove-orphans
mkdir -p "$WORK/data"
cat > "$WORK/data-mount.yml" <<'YAML'
services:
  allstarr:
    volumes:
      - ./data:/app/data
YAML
phase v3-data-mount
compose -f "$WORK/data-mount.yml" up -d --no-deps allstarr
refused=""
for _ in $(seq 1 60); do
  # Read the log into a file: grep -q ending a pipe early would fail the pipe under pipefail.
  docker logs allstarr > "$WORK/data-mount.log" 2>&1 || true
  if grep -q 'has no Allstarr database' "$WORK/data-mount.log"; then refused=yes; break; fi
  sleep 2
done
[[ -n "$refused" ]] || { echo 'A data mount added after the upgrade did not stop the start.' >&2; exit 1; }
grep -q 'Remove the /app/data mount' "$WORK/data-mount.log"
for _ in 1 2 3; do
  if curl --silent --max-time 5 http://127.0.0.1:5274/health >/dev/null; then
    echo 'Allstarr answered with a data mount that holds no database.' >&2
    exit 1
  fi
  sleep 2
done
[[ -z "$(sudo find "$WORK/data" -mindepth 1 -print -quit)" ]] || { echo 'The refused start wrote to the new data folder.' >&2; exit 1; }
compose -f "$WORK/data-mount.yml" down --remove-orphans
rm -f "$WORK/data-mount.yml"
phase v3-after-data-mount
compose up -d --no-deps allstarr
wait_health
check_relay
sign_in "$WORK/after-mount.jar"
admin "$WORK/after-mount.jar" GET /api/admin/config/migration/status "" "$WORK/status-after-mount.json"
python3 "$CHECKS" status "$WORK/status-after-mount.json" done
sudo python3 "$CHECKS" snapshot "$WORK" "$WORK/state-after-mount.json"
python3 "$CHECKS" same "$WORK/state-after-import.json" "$WORK/state-after-mount.json"
echo 'Data mount added later: start refused with its message, data folder untouched, installation unchanged without it.'

# With ADMIN_BIND_ANY_IP=false, version 2's default, no other computer is let into the dashboard. A browser is told
# which lines to set instead of finding a dead port, and the container itself still gets an answer.
compose down --remove-orphans
phase v3-dashboard-closed
ADMIN_BIND_ANY_IP=false compose up -d --no-deps allstarr
wait_health
check_relay
code="$(curl --silent --max-time 10 --output "$WORK/refused.html" --write-out '%{http_code}' -H 'Accept: text/html' http://127.0.0.1:5275/)"
[[ "$code" == 403 ]] || { echo "With ADMIN_BIND_ANY_IP=false the dashboard answered $code to another computer." >&2; exit 1; }
grep -q 'ADMIN_BIND_ANY_IP=true' "$WORK/refused.html"
grep -q 'ADMIN_TRUSTED_SUBNETS=' "$WORK/refused.html"
code="$(curl --silent --max-time 10 --output /dev/null --write-out '%{http_code}' -X POST -H 'Content-Type: application/json' \
  --data '{}' http://127.0.0.1:5275/api/admin/auth/login)"
[[ "$code" == 403 ]] || { echo "With ADMIN_BIND_ANY_IP=false the sign-in route answered $code to another computer." >&2; exit 1; }
docker exec allstarr curl --fail --silent --max-time 10 --output /dev/null http://127.0.0.1:5275/
echo 'Dashboard with version 2 defaults: refused with instructions from outside, answered inside the container.'

# The way in without editing .env: the page writes a code to the log, and whoever reads the log enters it once.
access_form() { curl --silent --max-time 10 --output /dev/null --write-out '%{http_code}' "$@" http://127.0.0.1:5275/dashboard-access; }
dashboard_status() { curl --silent --max-time 10 --output /dev/null --write-out '%{http_code}' -H 'Accept: text/html' "$@" http://127.0.0.1:5275/; }
grep -q 'Write an access code to the log' "$WORK/refused.html"
code="$(access_form --data 'step=write')"
[[ "$code" == 303 ]] || { echo "Asking for an access code answered $code." >&2; exit 1; }
access_code="$(docker logs allstarr 2>&1 | grep -o '"AccessCode":"[^"]*"' | tail -n 1 | cut -d '"' -f 4)"
[[ "$access_code" =~ ^[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}$ ]] || { echo 'No access code was written to the log.' >&2; exit 1; }
code="$(access_form --data 'code=0000-0000-0000')"
[[ "$code" == 403 ]] || { echo "A wrong access code answered $code." >&2; exit 1; }
code="$(access_form --cookie-jar "$WORK/pass.jar" --data-urlencode "code=$access_code")"
[[ "$code" == 303 ]] || { echo "The access code from the log answered $code." >&2; exit 1; }
code="$(access_form --data-urlencode "code=$access_code")"
[[ "$code" == 403 ]] || { echo "The access code worked a second time ($code)." >&2; exit 1; }
code="$(dashboard_status --cookie "$WORK/pass.jar")"
[[ "$code" == 200 ]] || { echo "The browser that entered the access code got $code." >&2; exit 1; }
code="$(dashboard_status)"
[[ "$code" == 403 ]] || { echo "A browser without the access code got $code." >&2; exit 1; }
# Allstarr restarts by itself after the import, so the browser must still be let in afterwards.
docker restart allstarr >/dev/null
wait_health
code="$(dashboard_status --cookie "$WORK/pass.jar")"
[[ "$code" == 200 ]] || { echo "After a restart the browser that entered the access code got $code." >&2; exit 1; }
code="$(dashboard_status)"
[[ "$code" == 403 ]] || { echo "After a restart a browser without the access code got $code." >&2; exit 1; }
echo 'Dashboard access code: written to the log on request, let one browser in once, and survived a restart.'
echo 'Upgrade from version 2 passed: import, repeat, rollback to version 2 and return to version 3.'

# The first version 2 compose files mounted only the download folder. This one also has no restart policy, variables
# older than what version 2's dashboard later saved in .env (an image updater copies them), and values the import
# cannot use. Nobody is there to fix any of it, and the music app must still work.
compose down --remove-orphans
mkdir -p "$EWORK/downloads"
grep -v '^SUBSONIC_URL=' "$WORK/.env" > "$EWORK/.env"
printf 'SUBSONIC_URL=\nQOBUZ_USER_ID=12345\n' >> "$EWORK/.env"
cat > "$EWORK/early.yml" <<'YAML'
services:
  allstarr:
    restart: "no"
    environment:
      Backend__Type: Subsonic
      Jellyfin__Url: http://localhost:8096
    volumes: !override
      - ./downloads:/app/downloads
      - ./.env:/app/.env
YAML
phase v3-early-start
compose_early up -d --no-deps allstarr
first_start="$(started_at)"
sudo python3 "$CHECKS" wait-import "$EWORK" 180
wait_restart "$first_start"
wait_health
check_relay
phase v3-early-app
python3 "$CHECKS" app "$WORK/fixture.json"
sudo test -s "$EWORK/downloads/.allstarr-v3/allstarr.db"
[[ "$(docker inspect -f '{{.RestartCount}}' allstarr)" == 0 ]] || { echo 'Docker restarted a container without a restart policy.' >&2; exit 1; }
compose_early down --remove-orphans
echo 'Early version 2 layout: only the download folder, no restart policy, old variables and unusable values passed.'

# A Subsonic installation. Version 2.0.5 runs first in Subsonic mode on its folders, as for Jellyfin above.
compose down --remove-orphans
mkdir -p "$SWORK/cache" "$SWORK/downloads" "$SWORK/kept"
python3 "$CHECKS" subsonic-prepare "$FIXTURE/example.env" "$SWORK"
printf 'legacy kept bytes\n' > "$SWORK/kept/unidentified.flac"
printf 'legacy download bytes\n' > "$SWORK/downloads/unidentified.flac"
printf 'legacy cache bytes\n' > "$SWORK/cache/legacy-entry"
python3 -u "$FAKE_SUBSONIC" serve "$SWORK/fixture.json" > "$SWORK/fake/server.log" 2>&1 &
SUBSONIC_PID=$!
for _ in $(seq 1 50); do
  if curl --fail --silent --max-time 2 -X POST 'http://127.0.0.1:14533/__harness/phase?name=setup' 2>/dev/null; then break; fi
  sleep 0.2
done
docker pull --quiet "$V2_SUBSONIC_IMAGE"
docker tag "$V2_SUBSONIC_IMAGE" "$COMPOSE_IMAGE"
subsonic_phase subsonic-v2-first
compose_subsonic up -d --no-deps allstarr
wait_health
check_subsonic_relay
compose_subsonic down --remove-orphans
subsonic_owned_checksums > "$SWORK/v2-owned.sha256"
test -s "$SWORK/v2-owned.sha256"
cp "$SWORK/.env" "$SWORK/input.env"

# Upgrade by swapping only the image: nobody opens the dashboard. A Subsonic server cannot name its administrator, so
# version 3 imports what belongs to the whole household by itself and restarts once to load the saved connection;
# one listener's accounts wait for an administrator.
docker tag "$V3_IMAGE" "$COMPOSE_IMAGE"
subsonic_phase subsonic-start
compose_subsonic up -d --no-deps allstarr
first_start="$(started_at)"
sudo python3 "$CHECKS" subsonic-wait-import "$SWORK" 180
wait_restart "$first_start"
wait_health
check_subsonic_relay
docker logs allstarr > "$SWORK/first-start.log" 2>&1 || true
grep -q 'settings on the first start of version 3' "$SWORK/first-start.log" ||
  { echo 'The automatic Subsonic import did not say what it imported.' >&2; exit 1; }
grep -q 'wait for an administrator' "$SWORK/first-start.log" ||
  { echo 'The automatic Subsonic import did not say what waits for an administrator.' >&2; exit 1; }
curl --fail --silent http://127.0.0.1:5275/ > "$SWORK/admin.html"
test -s "$SWORK/admin.html"
sudo python3 "$CHECKS" subsonic-database "$SWORK/fixture.json" "$SWORK" automatic
echo 'Subsonic upgrade before the dashboard: version 2.0.5 first, automatic household import, one restart, relayed ping passed.'

# The first administrator signs in and allows Allstarr to keep their Subsonic password, which the library index needs
# (a Subsonic server answers only to a listener's own password, and version 2 kept none). The index then runs at once.
subsonic_phase subsonic-import
sign_in_subsonic "$SWORK/import.jar" manage-playlists
admin "$SWORK/import.jar" GET /api/admin/config/migration/status "" "$SWORK/status-before.json"
python3 "$CHECKS" subsonic-status "$SWORK/status-before.json" automatic
admin "$SWORK/import.jar" GET /api/admin/onboarding/status "" "$SWORK/onboarding-before.json"
python3 "$CHECKS" subsonic-onboarding "$SWORK/onboarding-before.json" "$SWORK/acknowledge-request.json"
admin "$SWORK/import.jar" POST /api/admin/onboarding/legacy-import/acknowledge "$SWORK/acknowledge-request.json" "$SWORK/acknowledged.json"
python3 "$CHECKS" subsonic-acknowledged "$SWORK/acknowledged.json"
sudo python3 "$CHECKS" subsonic-wait-index "$SWORK" 180
# The administrator's own import brings over what waited for them; the household part is already there.
admin "$SWORK/import.jar" POST /api/admin/config/migration/preview-mounted "" "$SWORK/preview.json"
python3 "$CHECKS" subsonic-preview "$SWORK/fixture.json" "$SWORK/preview.json" administrator "$SWORK/apply-request.json"
before_apply="$(started_at)"
admin "$SWORK/import.jar" POST /api/admin/config/migration/apply "$SWORK/apply-request.json" "$SWORK/apply.json"
python3 "$CHECKS" subsonic-apply "$SWORK/fixture.json" "$SWORK/apply.json" administrator
sleep 5
[[ "$(started_at)" == "$before_apply" ]] || { echo "The administrator's import restarted the container." >&2; exit 1; }
wait_health
check_subsonic_relay

subsonic_phase subsonic-after-import
sudo python3 "$CHECKS" subsonic-database "$SWORK/fixture.json" "$SWORK" administrator
sudo python3 "$CHECKS" snapshot "$SWORK" "$SWORK/state-after-import.json"
sign_in_subsonic "$SWORK/again.jar"
admin "$SWORK/again.jar" GET /api/admin/config/migration/status "" "$SWORK/status-after.json"
python3 "$CHECKS" subsonic-status "$SWORK/status-after.json" done
admin "$SWORK/again.jar" POST /api/admin/config/migration/preview-mounted "" "$SWORK/preview-again.json"
python3 "$CHECKS" subsonic-preview "$SWORK/fixture.json" "$SWORK/preview-again.json" again "$SWORK/apply-again-request.json"
before_again="$(started_at)"
admin "$SWORK/again.jar" POST /api/admin/config/migration/apply "$SWORK/apply-again-request.json" "$SWORK/apply-again.json"
python3 "$CHECKS" subsonic-apply "$SWORK/fixture.json" "$SWORK/apply-again.json" again
sleep 5
[[ "$(started_at)" == "$before_again" ]] || { echo 'A repeated import restarted the container.' >&2; exit 1; }
wait_health
sudo python3 "$CHECKS" snapshot "$SWORK" "$SWORK/state-after-repeat.json"
python3 "$CHECKS" same "$SWORK/state-after-import.json" "$SWORK/state-after-repeat.json"
(cd "$SWORK" && sudo sha256sum --quiet --check v2-owned.sha256)
cmp "$SWORK/.env" "$SWORK/input.env"
sha256sum --check "$WORK/fixture-sha256"
compose_subsonic down --remove-orphans
python3 "$FAKE_SUBSONIC" report "$SWORK/fixture.json"
echo 'Upgrade of a Subsonic installation passed: version 2 first, automatic import, library index after access, administrator import, repeat and unchanged version 2 files.'

# A new installation as the README starts it: version 3's own compose file, no .env and an empty data folder. The
# first visit to the dashboard connects the media server as its administrator; Allstarr keeps the address, forgets
# the password and restarts by itself.
install_fresh() {
  local container csrf before code
  mkdir -p "$FWORK/data"
  # Version 3's compose file already maps host.docker.internal; only outside names are cut off, as above.
  cat > "$FWORK/harness.yml" <<'YAML'
services:
  allstarr:
    dns:
      - 127.0.0.1
YAML
  phase "$1-start"
  compose_fresh up -d --no-deps allstarr
  wait_health
  container="$(compose_fresh ps -q allstarr)"
  [[ -n "$container" ]] || { echo 'The new installation has no container.' >&2; exit 1; }
  rm -f "$WORK/fresh.jar"
  curl --fail --silent --show-error --max-time 10 -c "$WORK/fresh.jar" -b "$WORK/fresh.jar" \
    http://127.0.0.1:5275/api/admin/auth/setup > "$WORK/setup-new.json"
  csrf="$(python3 "$CHECKS" setup-status "$WORK/setup-new.json" new)"
  python3 "$CHECKS" setup-body "$WORK/fixture.json" "$WORK/setup-request.json"
  phase "$1-setup"
  before="$(started_at "$container")"
  code="$(curl --silent --show-error --max-time 60 -o "$WORK/setup-saved.json" -w '%{http_code}' \
    -c "$WORK/fresh.jar" -b "$WORK/fresh.jar" -H 'Content-Type: application/json' -H "X-Allstarr-CSRF: $csrf" \
    --data-binary "@$WORK/setup-request.json" http://127.0.0.1:5275/api/admin/auth/setup)"
  rm -f "$WORK/setup-request.json"
  [[ "$code" == 200 ]] || { echo "Connecting the media server answered HTTP $code:" >&2; cat "$WORK/setup-saved.json" >&2; exit 1; }
  wait_restart "$before" "$container"
  wait_health
  check_configured
}
check_configured() {
  check_relay
  curl --fail --silent --show-error --max-time 10 http://127.0.0.1:5275/api/admin/auth/setup > "$WORK/setup-after.json"
  python3 "$CHECKS" setup-status "$WORK/setup-after.json" configured
}
install_fresh v3-fresh

# A music app signs in with the media-server account, and the administrator finds the setup guide for a new server.
phase v3-fresh-app
python3 "$CHECKS" app "$WORK/fixture.json"
phase v3-fresh-dashboard
sign_in "$WORK/fresh-admin.jar"
admin "$WORK/fresh-admin.jar" GET /api/admin/onboarding/status "" "$WORK/guide.json"
python3 "$CHECKS" guide "$WORK/guide.json"
sudo test -s "$FWORK/data/allstarr.db"
sudo test -s "$FWORK/data/keyring.json"
sudo python3 "$CHECKS" no-password "$WORK/fixture.json" "$FWORK/data"

# The saved connection outlives a restart.
phase v3-fresh-restart
compose_fresh restart allstarr
wait_health
check_configured
compose_fresh down --remove-orphans
echo 'New installation passed: media server connected from the dashboard, one restart, a music app, the setup guide and no stored password.'

# An installation of the previous release, updated. Its database also holds a setting this build doesn't know, as one
# that saved a setting before it was removed does; that must not keep Allstarr from starting.
FWORK="$WORK/previous"
FIMAGE="$PREVIOUS_IMAGE"
docker pull --quiet "$PREVIOUS_IMAGE"
install_fresh v3-previous
python3 "$CHECKS" app "$WORK/fixture.json"
sign_in "$WORK/previous-admin.jar"
compose_fresh stop allstarr
sudo python3 "$CHECKS" save-unknown-setting "$FWORK/data"
FIMAGE="$V3_IMAGE"
phase v3-updated-start
compose_fresh up -d --no-deps allstarr
wait_health
check_configured
phase v3-updated-app
python3 "$CHECKS" app "$WORK/fixture.json"
# The browser that was signed in before the update still is.
admin "$WORK/previous-admin.jar" GET /api/admin/auth/me "" "$WORK/me.json"
sign_in "$WORK/updated-admin.jar"
compose_fresh down --remove-orphans
echo 'Update from the previous release passed: same data folder, a saved setting this build does not know, a music app and the dashboard session.'
python3 "$FAKE" report "$WORK/fixture.json"
