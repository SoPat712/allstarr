# Test and maintenance tools

Run commands from the repository root. Live checks need a test deployment you've
picked on purpose and temporary credentials; offline checks use fixtures or local
fake servers. A blocked live check is not a pass, so please don't count it as one.

## Tool inventory

| Tool | Purpose and caller |
| --- | --- |
| `live_jellyfin_smoke.sh` | Direct-server versus proxy comparison; manual live qualification. |
| `live_jellyfin_client_replay.py` | Replays what Feishin, Finamp, Jellyfin Web, Streamyfin, Fintunes and Symfonium ask, once straight to Jellyfin and once through Allstarr, and lists every difference in status, headers and body. It writes only playlists it creates and the favourites and play state of the account you give it, so use a test account. Addresses and sign-in come from the environment; the notes at the top of the file list them. |
| `live_jellyfin_audio.py` | Full audio verification, called by the Jellyfin harness only when `TEST_FULL_AUDIO=1`. |
| `live_jellyfin_websocket_smoke.py` | Manual direct/proxy WebSocket checks; requires Python `websockets`. |
| `live_subsonic_smoke.py` | Manual Subsonic/OpenSubsonic comparison, with optional playlist writes. |
| `listener_capacity.py` | Bounded concurrent downloads and seeks; requires `--run` to contact a server. |
| `live_brainzmash_qualification.py` | Manual read-only catalog qualification with an approved request identity. |
| `SearchContract/` | Response comparer called by `live_jellyfin_smoke.sh`. |
| `ScrobbleCrashProbe/` | Process-crash helper referenced by the backend test project. |
| `backend_test_shards.py`, `backend_test_seconds.json` | CI's seven regular backend filters, dealt out by measured seconds, and offline `--self-test`. Refresh the seconds with `--update` and the logs of a run. |
| `browser_test_shards.py` | Splits the browser specs into CI's eight shards by their measured seconds in `browser_test_seconds.json`, since Playwright's own `--shard` splits by test count. `--plan` shows the split; refresh the seconds after large spec changes with `--update` and the `allstarr-playwright-*.json` of every shard from a passing CI run. |
| `timing_report.py` | CI wrapper for elapsed time, deadlines and test-count checks. For the .NET tests it also prints the seconds of each test class (`GROUP`), which is what `backend_test_shards.py` is balanced with. |
| `v2_image_upgrade.sh` | CI upgrade qualification: the public version 2 image, then this build on the same folders with the unchanged legacy compose file. The old `.env` is imported by itself on the first start, a music app signs in, browses, searches, plays and opens a playlist before the dashboard is used, then a repeat import from the dashboard, a return to version 2 and back, then an installation laid out like the first version 2 compose files, a Subsonic installation from version 2.0.5, a new installation, and an installation of the newest public version 3 release that is updated to this build. Runs only when `CI=true`. Its folders must be on disk, since version 3 refuses tmpfs: they go under `ALLSTARR_QUALIFICATION_DIR`, else `RUNNER_TEMP`, else `TMPDIR`, else the checkout, never `/tmp` by default. |
| `fake_jellyfin.py` | Fake Jellyfin used by `v2_image_upgrade.sh`; answers only the sign-in, import, library, one song's stream and playlist calls, lists every other call as a gap and records writes. |
| `fake_subsonic.py` | Fake Subsonic server used by `v2_image_upgrade.sh`; answers only the start, ping, sign-in, import and library-access calls and lists every other call as a gap. |
| `v2_upgrade_checks.py` | Fake `.env` values, the import, music-app and database assertions used by `v2_image_upgrade.sh`. |
| `fixtures/jellyfin-smoke.json` | Recorded input for `test_live_jellyfin_smoke.py`. |

Offline Python checks beside the tools are `test_live_jellyfin_smoke.py`,
`test_live_jellyfin_audio.py`, `test_live_jellyfin_client_replay.py`,
`test_live_subsonic_smoke.py`,
`test_listener_capacity.py`, `test_release_channels.py` and
`test_release_manifest.py`. Run a relevant file directly, for example:

```bash
nice -n 19 python3 tools/tests/test_live_jellyfin_audio.py
nice -n 19 python3 tools/tests/test_release_manifest.py
```

The other helpers under `tools/` (source development, the release manifest, CI
media tools, Apple wrapper preparation and provider cover rendering) are
described in [tools/README.md](../README.md).

The session-verifier browser fixture is
`sidecars/session-verifier/tools/smoke_browser.py`. CI bind-mounts it into the
verifier image and runs it with offline fixtures. It is separate from these live
music checks.

## Listener capacity

`listener_capacity.py` checks concurrent original downloads and far seeks using
authorized direct Deezer or Monochrome items. It makes no network requests unless
`--run` is supplied. Defaults are five parallel clients and a thirty-second window;
the upper bounds are twenty clients, 120 seconds and 32 MiB of application-read
audio across the run. Each client aborts an initial 4 KiB read, requests independent
8 KiB ranges near 80% and 90% one at a time, then reads one stream at 48 KiB/s
for the remaining window. An early EOF is reported; the tool does not restart
that stream.

Supply a private JSON document through stdin, with `base_url`, `credentials` and
`items`. For Jellyfin, each credential entry has a `token`; for Subsonic it has a
`username` and `password`. Items must already be authorized for those listeners.
Keep this document outside the repository and don't include it in a report.

```bash
python3 tools/tests/listener_capacity.py --run --protocol jellyfin \
  --listeners 5 --duration-seconds 30 --input-stdin < /private/path/capacity-input.json
```

Alternatively, supply `ALLSTARR_LOAD_BASE_URL`,
`ALLSTARR_LOAD_CREDENTIALS_JSON` and `ALLSTARR_LOAD_ITEM_IDS_JSON` through the
environment and omit `--input-stdin`. One credential set means parallel clients
of one listener; supply separate credentials to exercise distinct listeners.
When reusing credentials, keep their combined client count within that listener's
configured provider-stream limit. Parallel clients remain concurrent while each
client closes its current response before seeking again.
The JSON report contains aggregate timings, bytes, status counts, local retries
and early EOF counts. It omits server addresses, item identifiers and credentials.
Jellyfin requests use only the query API key and Range, matching direct Download
clients. HTTP 429 is never retried; a marked local 503 can receive one bounded
retry when its Retry-After fits the remaining window.

Run `python3 tools/tests/test_listener_capacity.py` for offline fake-server checks.
Collect application and host CPU, memory and free disk separately during a live
run, and record whether other work was using the server.

## BrainzMash catalog qualification

`live_brainzmash_qualification.py` exercises only Allstarr's selected read-only
MusicBrainz-compatible contract. It checks representative base/edition,
featured-credit, and versioned-title searches; follows one result through its
recording, artist, release, release-group, medium, and track hierarchy; verifies
404 behavior; enforces HTTPS, the approved host/path, a one-megabyte response
limit, no redirects, bounded timeouts, and a conservative request interval.
Output contains case names, status, latency, byte counts, and entity counts—not
query text or payloads.

Supply only an identity explicitly authorized by the BrainzMash operator:

```bash
BRAINZMASH_USER_AGENT="$APPROVED_REQUEST_IDENTITY" \
  python3 tools/tests/live_brainzmash_qualification.py
```

Use only the identity approved for this installation. The normal application
identity includes its own version and repository URL; please don't borrow
another application's identity.

## Jellyfin compatibility qualification

The reusable Jellyfin kit has deterministic and live layers:

- `ProtocolSupportMatrixTests` evaluates all 364 operations in the pinned
  Jellyfin 12.0.0 OpenAPI and all 388 operations in the pinned Jellyfin
  10.11.11 OpenAPI against the executable deny-by-default music policy.
- `jellyfin-openapi-qualification.json` records the 12.0 allow-list, typed
  synthesized-resource modes, playlist modes, DTO requirements, intentional
  differences, and unavailable-live-runtime blockers.
- `jellyfin-openapi-10.11-qualification.json` records the complete delta from
  12.0, including legacy audio HLS and query-form artist instant-mix routes.
- `live_jellyfin_smoke.sh` compares a real Jellyfin instance directly with
  Allstarr. It covers bootstrap and authentication, exact native profile,
  public server identity apart from the required proxy `LocalAddress`,
  browse, detail, search, filter, playlist, artwork, and lyrics parity; stable
  remote-session parity; non-empty virtual playlist projections with client-indexable
  track/artist/album fields, exact full-object parity between every matched
  injected entry and its original Jellyfin item (apart from playlist context
  and source labels), metadata-only visibility for unmatched source rows,
  rejection of their file/stream/universal/playback-info routes,
  virtual/external DTOs and artwork, lyrics,
  playlists, security denials, exact bounded stream bytes (including Finer's
  query-only `Items/{id}/File?ApiKey=...` request), and latency.
- Native counts compare Jellyfin's album, song, and artist totals exactly;
  non-music totals remain the documented music-only projection. Musiver's
  original-playlist-ID shape and Feishin-class header/WebSocket sessions are
  covered alongside Finer's query-key file request.
- `live_jellyfin_websocket_smoke.py` verifies header-authenticated direct and
  proxied WebSocket handshakes plus bidirectional session frames. It requires
  Python's `websockets` package and never prints the supplied token. Set
  `JELLYFIN_USER_ID` to pin the session actor; otherwise the harness selects a
  visible user through the direct server before opening either socket.

The source URLs, versions, commits, paths, and SHA-256 hashes for both OpenAPI
files are locked in `allstarr.Tests/Fixtures/Protocols/protocol-source-lock.json`.

Run the deterministic contract:

```bash
dotnet test allstarr.Tests/allstarr.Tests.csproj \
  --filter FullyQualifiedName~ProtocolSupportMatrixTests
```

Run the safe live suite without putting a token in the command history:

```bash
read -rs JELLYFIN_TOKEN
export JELLYFIN_TOKEN
export DIRECT_BASE=https://jellyfin.example.com
export ALLSTARR_BASE=https://allstarr.example.com
SAMPLES=5 bash tools/tests/live_jellyfin_smoke.sh | tee /tmp/allstarr-jellyfin-live.log
unset JELLYFIN_TOKEN
```

Alternatively, supply `JELLYFIN_USERNAME` and `JELLYFIN_PASSWORD` through the
environment without setting `JELLYFIN_TOKEN`. The suite authenticates through
Allstarr, measures login latency, limits discovery to that user, and logs out
the newly created session on exit. It never logs out a caller-supplied token.
Both endpoint URLs are required; no private deployment is built into the tool.
Set `ADMIN_BASE` to the dashboard origin when using test-account credentials to
also verify dashboard login, session cookies, private Home data, and now-playing
permissions (listeners must receive 403 for the operator's live-session list). Its
temporary dashboard session is logged out independently on exit.

Run `nice -n 19 python3 tools/tests/test_live_jellyfin_smoke.py` for offline harness checks.
Sanitized JSON fixtures cover optional list fields, lyric media streams, synced
playlist additions, public JPEG covers, and richer native lyrics.
Both these checks and the live external-search check require the .NET 10 SDK,
`bash`, `curl`, and `jq`. The package-free `SearchContract` helper builds into a
temporary directory with NuGet sources disabled and executes the production
relevance scorer directly; it does not need the main application's restore.
The first search page must have descending relevance, unique recording identities,
and native copies for identities observed in the selected listener's library.
The original exact second-page continuation check also runs.

The library comparison captures authenticated, visible native audio directly
from Jellyfin, including provider IDs and candidates outside the search text.
It pages through at most 100,000 items in batches of 500 and fails on incomplete,
invalid, or changing totals instead of silently reducing coverage. Local preference
is conditional on matching observed item or recording provider IDs, including
normalized ISRCs; missing identity tags cannot prove a local counterpart, and
similar titles are not treated as evidence. The report gives the number of local
identity checks performed. Captures and build output are deleted on exit.

External audio must use `[A]` or `[A]/[E]`, while artist and album labels remain
catalog-specific. Lists checked against the complete external-audio contract
explicitly request `MediaSources`, `ProviderIds`, and `CanDownload` through
`Fields`; ordinary list requests may omit them, as Jellyfin does. External detail
requires exactly one Audio stream with null `BitRate`; EmbeddedImage and Lyric
streams may accompany it. The opt-in stream checks require audio content and the
actual `X-Allstarr-Provider`, then verify private song-info provenance and that HEAD
does not overwrite it. They do not disable providers or change routing to force
a live failure; deterministic gateway tests cover forced failover and isolation.

Pin a configured native playlist alias when qualifying injected playlists.
This catches clients such as Musiver that open the original Jellyfin playlist
ID instead of an `allstarr-vpl-*` ID. The kit requires one browse row with the
expected count, replays the observed playlist-items query shape, validates
every item ID and playlist context, and runs the existing full native-object
parity checks against matched entries. Unresolved playlist rows must also use
the neutral injection label while remaining non-playable:

```bash
INJECTED_PLAYLIST_ID="$TEST_PLAYLIST_ID" \
INJECTED_PLAYLIST_EXPECTED_COUNT=50 \
JELLYFIN_USER_ID="$TEST_USER_ID" \
SAMPLES=5 bash tools/tests/live_jellyfin_smoke.sh
```

For a materialized provider playlist, pin the native Jellyfin target and its
expected source-synchronized name. The optional artwork requirement checks
that the item advertises a primary image and that direct and proxied image
bytes are identical:

```bash
NATIVE_PLAYLIST_ID="$TEST_PLAYLIST_ID" \
NATIVE_PLAYLIST_EXPECTED_NAME='Provider playlist name' \
NATIVE_PLAYLIST_REQUIRE_ARTWORK=1 \
SAMPLES=5 bash tools/tests/live_jellyfin_smoke.sh
```

Don't run the live layer while either endpoint is unhealthy. The default live
suite does not write playlists, favorites, played state, ratings, display
preferences, or lyrics. It also avoids provider-backed audio downloads. Every
ranged request retains at most 65,536 bytes; curl may report a final transport
buffer already received before the pipe closes. Provider streams exercise
prefix and suffix byte ranges when the provider supports them. An honest
non-seekable provider response is early-closed at the retained-body ceiling,
recorded as blocked instead of passed, and does not waste a second request on a
suffix it cannot serve. Invalid partial-content or range headers still fail.

Add `TEST_EXTERNAL_STREAM=1` only when a bounded cold/cache provider stream is
intended:

```bash
TEST_EXTERNAL_STREAM=1 SAMPLES=5 bash tools/tests/live_jellyfin_smoke.sh
```

`TEST_FULL_AUDIO=1` is a separate, opt-in qualification that downloads complete
songs (up to 160 MiB each). It compares a native Jellyfin song byte-for-byte
through Allstarr, decodes the full song, and checks exact prefix and suffix
ranges. With `TEST_EXTERNAL_STREAM=1` and an external song available, it also
consumes a full external stream, replays the completed cache, verifies its
actual `Content-Length`, decodes both copies, and checks exact cached ranges.
Run this only against a test account with access to the songs and a deployment
using managed cache mode. It requires `python3`, `ffmpeg`, and `ffprobe` on the
test host. The check verifies protocol behavior, not a particular client's UI:

```bash
TEST_EXTERNAL_STREAM=1 TEST_FULL_AUDIO=1 SAMPLES=5 \
  bash tools/tests/live_jellyfin_smoke.sh
```

Playlist editing is an explicit stateful mode. It creates one uniquely named
throwaway native playlist, verifies direct visibility, rename, add, reorder,
remove, ACL read/share/unshare, instant mix, and deletes that exact playlist.
The exit trap attempts direct cleanup only for the playlist created by the
current run.

```bash
TEST_PLAYLIST_WRITES=1 \
PLAYLIST_WRITE_CONFIRM=create-and-delete-throwaway-playlist \
SAMPLES=5 bash tools/tests/live_jellyfin_smoke.sh
```

Favorite, played/unplayed, rating, display-preference, lyric mutation, and
destructive mapping benchmarks remain blocked by the kit because they need
exact pre-state capture and restoration. The script prints a `BLOCKED` line for
each unperformed stateful class.

`stable-data-parity` compares identity and non-volatile values.
`structural-parity` compares recursive JSON field types. `declared-diff`
prints native-versus-synthesized differences that are expected and reviewed.
The `full objects` checks compare every native field and nested/unknown value after only the
documented identity normalization required by that route. Native collection checks request the
same complete field set from Jellyfin and fail when Allstarr drops a field, adds a field, changes
a value or type, or changes any nested value. Native playlist lists allow virtual
`allstarr-vpl` extras. Playlists carrying `AllstarrPlaylistKind` retain exact native
identity, name, type, and other fields, while allowing `AllstarrPlaylistKind`,
`AllstarrMixKind`, `AllstarrMixSection`, `AllstarrMixState`, `AllstarrMixSource`,
`Overview`, `ChildCount`, and `RunTimeTicks` to differ for streaming songs.
Playlists without that marker still require exact full-object parity.
Virtual cover warm-up is public: anonymous artwork must return 200 with an image
body, and the long JPEG route must return JPEG content and signature.
Native lyrics still require valid, present data. Allstarr serves the best lyrics it
has for library songs, so richer word cues and metadata pass when ordered line text
and start times match Jellyfin.
Missing lyrics, malformed cues, or changed lines and timing still fail.
`BLOCKED` lines name qualification that was not performed rather than silently
counting it as passed.

The injected-playlist live comparison requires a user-bound Jellyfin access
token. A server API key can qualify native relays but cannot safely establish
the Allstarr user whose virtual playlists should be exposed, so the kit reports
that case as a failed precondition instead of silently passing Jellyfin's
native fallback. It still records direct Jellyfin and actor-visible Allstarr
counts; for example, a five-track native source beneath a 50-track injected
projection is reported as `direct=5 allstarr=5 expected=50 actor_bound=0`.

Every run prints a UTC start time and unique request identity. Use those two values
to inspect only the matching bounded server-log window; never copy tokens,
authorization headers, signed media URLs, or raw private payloads into a
saved report. Unset and revoke temporary credentials after the run.

## OpenSubsonic/Navidrome qualification

`live_subsonic_smoke.py` is read-only by default. It checks password and
token+salt authentication, JSON/XML and GET/form POST variants, inventory,
independent `search3` windows, dynamically selected artist/album/song details,
cover art, lyrics, similar/top songs, and a 65,536-byte stream range. It never
prints or stores credentials or selected media IDs; its JSON report contains
only redacted status, shape, size, and timing facts.

Run its offline safety checks first:

```bash
python3 tools/tests/test_live_subsonic_smoke.py
```

Then supply the endpoint and credentials through inherited secret input. If
`SUBSONIC_PASSWORD` is absent, the script prompts without echoing it.

```bash
export SUBSONIC_BASE_URL=http://127.0.0.1:4533
export SUBSONIC_USERNAME=qualification-user
read -rs SUBSONIC_PASSWORD
export SUBSONIC_PASSWORD
python3 tools/tests/live_subsonic_smoke.py
unset SUBSONIC_PASSWORD
```

Set `ALLSTARR_SUBSONIC_BASE_URL` only for a dedicated Allstarr-backed instance;
the script then compares required response shapes without recording values.
Playlist writes require both an explicit option and confirmation. The script
creates one unique playlist, verifies its exact returned ID and name before
every cleanup attempt, and never deletes by name or search result.

```bash
SUBSONIC_STATEFUL_CONFIRM=create-and-delete-throwaway-playlist \
python3 tools/tests/live_subsonic_smoke.py --stateful
```
