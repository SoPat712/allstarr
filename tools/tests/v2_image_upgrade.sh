#!/usr/bin/env bash
set -euo pipefail
# Isolated image qualification. Never use this harness in an installation directory.
[[ "${CI:-}" == true ]] || { echo 'Run only on a disposable CI runner.' >&2; exit 2; }
ROOT="$(cd "${BASH_SOURCE[0]%/*}/../.." && pwd)"
FIXTURE="$ROOT/allstarr.Tests/Fixtures/LegacyV2"
FAKE="$ROOT/tools/tests/fake_jellyfin.py"
CHECKS="$ROOT/tools/tests/v2_upgrade_checks.py"
# The compose file names this image; each phase points the tag at the release under test.
COMPOSE_IMAGE=ghcr.io/sopat712/allstarr:latest
V2_IMAGE=ghcr.io/sopat712/allstarr:2.0.4
V3_IMAGE=allstarr-v2-qualification:current
WORK="$(mktemp -d)"
PROJECT="v2-qualification-${GITHUB_RUN_ID:-$$}"
MOCK_PID=""
[[ -z "$(docker ps -aq --filter name='^allstarr$')" ]] || { echo 'An allstarr container already exists; refusing.' >&2; exit 2; }
compose() { docker compose --project-name "$PROJECT" --project-directory "$WORK" -f "$FIXTURE/docker-compose.yml" -f "$WORK/harness.yml" "$@"; }
cleanup() {
  local result=$?
  trap - EXIT
  if [[ "$result" != 0 ]]; then
    [[ ! -f "$WORK/harness.yml" ]] || compose logs --no-color --tail=150 allstarr || true
    [[ ! -f "$WORK/fixture.json" ]] || python3 "$FAKE" report "$WORK/fixture.json" || true
  fi
  [[ ! -f "$WORK/harness.yml" ]] || compose down --remove-orphans >/dev/null 2>&1 || true
  docker compose --project-name "$PROJECT" --project-directory "$WORK" -f "$FIXTURE/docker-compose.yml" down --remove-orphans >/dev/null 2>&1 || true
  [[ -z "$MOCK_PID" ]] || kill "$MOCK_PID" 2>/dev/null || true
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
started_at() { docker inspect -f '{{.State.StartedAt}}' allstarr; }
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

# Upgrade by swapping only the image.
docker tag "$V3_IMAGE" "$COMPOSE_IMAGE"
phase v3-start
compose up -d --no-deps allstarr
for attempt in $(seq 1 90); do
  if curl --fail --silent http://127.0.0.1:5274/health > "$WORK/health.json"; then break; fi
  sleep 2
done
curl --fail --silent http://127.0.0.1:5274/health > "$WORK/health.json"
check_relay
curl --fail --silent http://127.0.0.1:5275/ > "$WORK/admin.html"
test -s "$WORK/admin.html"
sudo test -s "$WORK/cache/allstarr-v3/allstarr.db"
sudo test -s "$WORK/cache/allstarr-v3/keyring.json"
sudo python3 - "$WORK" <<'PY'
import pathlib, sqlite3, sys
root = pathlib.Path(sys.argv[1])
db = sqlite3.connect(root / 'cache/allstarr-v3/allstarr.db')
assert db.execute('select count(*) from onboarding_states').fetchone()[0] == 0
assert db.execute('select count(*) from legacy_env_imports').fetchone()[0] == 0
PY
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
echo 'Unchanged v2 layout: health, native relay, pending setup, persistent database/key ring and restart passed.'

# Import the mounted .env through the dashboard API as a media-server administrator.
phase v3-import
sign_in "$WORK/import.jar"
admin "$WORK/import.jar" GET /api/admin/config/migration/status "" "$WORK/status-before.json"
python3 "$CHECKS" status "$WORK/status-before.json" first
admin "$WORK/import.jar" POST /api/admin/config/migration/preview-mounted "" "$WORK/preview.json"
python3 "$CHECKS" preview "$WORK/fixture.json" "$WORK/preview.json" first "$WORK/apply-request.json"
before_apply="$(started_at)"
admin "$WORK/import.jar" POST /api/admin/config/migration/apply "$WORK/apply-request.json" "$WORK/apply.json"
python3 "$CHECKS" apply "$WORK/fixture.json" "$WORK/apply.json" first
# The import ends the process on purpose; restart: unless-stopped brings it back without help.
restarted=""
for _ in $(seq 1 90); do
  current="$(started_at 2>/dev/null || true)"
  if [[ -n "$current" && "$current" != "$before_apply" ]]; then restarted=yes; break; fi
  sleep 2
done
[[ -n "$restarted" ]] || { echo 'The container did not restart after the import.' >&2; exit 1; }
wait_health
check_relay

phase v3-after-import
sudo python3 "$CHECKS" database "$WORK/fixture.json" "$WORK" "$WORK/apply.json"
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
echo 'Import passed: preview, apply, restart, imported state, repeat and unchanged version 2 files.'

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
python3 "$FAKE" report "$WORK/fixture.json"
echo 'Upgrade from version 2 passed: import, repeat, rollback to version 2 and return to version 3.'
