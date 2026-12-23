#!/usr/bin/env python3
"""Fixture values and assertions for tools/tests/v2_image_upgrade.sh.

    prepare EXAMPLE_ENV WORK            write WORK/.env and WORK/fixture.json with new fake values
    login-body FIXTURE OUT [manage-playlists]  write the dashboard sign-in request body (optionally allowing
                                        Allstarr to keep a Subsonic password for the library index)
    login FIXTURE RESPONSE              check the sign-in answer
    status RESPONSE first|done          check the import status
    preview FIXTURE RESPONSE first|again OUT   check a preview; write the matching apply request
    apply FIXTURE RESPONSE first|again  check an apply answer
    wait-import WORK SECONDS            wait until version 3 has imported the old .env by itself (needs root)
    app FIXTURE                         sign in, browse, search, play and open a playlist like a music app
    database FIXTURE WORK APPLY|-       check the imported state in the SQLite database (needs root)
    snapshot WORK OUT                   write the imported state that must never change (needs root)
    same BEFORE AFTER                   fail when two snapshots differ

For a Subsonic installation (fake_subsonic.py):
    subsonic-prepare EXAMPLE_ENV WORK   write WORK/.env and WORK/fixture.json with new fake values
    subsonic-ping-query FIXTURE         print the query of a music app's signed ping
    subsonic-ping FIXTURE RESPONSE      check that the ping answer came from the fake server
    subsonic-wait-import WORK SECONDS   wait until version 3 has imported the old .env by itself (needs root)
    subsonic-status RESPONSE automatic|done  check the import status
    subsonic-onboarding RESPONSE OUT    check the setup status after sign-in; write the acknowledge request
    subsonic-acknowledged RESPONSE      check that the automatic import's result is marked as read
    subsonic-wait-index WORK SECONDS    wait until the library index holds the Subsonic library's songs (needs root)
    subsonic-preview FIXTURE RESPONSE administrator|again OUT   check a preview; write the matching apply request
    subsonic-apply FIXTURE RESPONSE administrator|again         check an apply answer
    subsonic-database FIXTURE WORK automatic|administrator      check the imported state in SQLite (needs root)

For a new installation (version 3's own compose file, an empty data folder):
    setup-body FIXTURE OUT              write the first-run request that connects the fake media server
    setup-status RESPONSE new|configured  check the first-run status; for new, print its form token
    guide RESPONSE                      check that a new installation's setup guide has no upgrade steps
    no-password FIXTURE FOLDER          fail when a file in FOLDER holds the administrator's password (needs root)
"""
import datetime
import hashlib
import json
import pathlib
import secrets
import sqlite3
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

from fake_jellyfin import same_id, song_bytes

ENV_URL = "http://host.docker.internal:18096"
SUBSONIC_PORT = 14533
SUBSONIC_URL = f"http://host.docker.internal:{SUBSONIC_PORT}"
FIRST_SYNC_DELAY = 15 * 60
FIRST_SYNC_SPACING = 2 * 60
UNIX_EPOCH_TICKS = 621355968000000000


def fail(message):
    raise SystemExit("FAILED: " + message)


def check(condition, message):
    if not condition:
        fail(message)


def load(path):
    with open(path, "rb") as source:
        return source.read()


def fixture_of(path):
    return json.loads(load(path))


def no_secrets(fixture, path):
    body = load(path)
    leaked = [value for value in fixture["secrets"] if value.encode("utf-8") in body]
    check(not leaked, f"{pathlib.Path(path).name} contains {len(leaked)} credential value(s) from the old .env")


def prepare(example_env, work):
    work = pathlib.Path(work)

    def fake(name):
        return f"fixture-{name}-{secrets.token_hex(12)}"

    user_id = uuid.uuid4().hex
    playlists = [
        {"name": "Fixture Mix One", "spotify_id": "fixtureplaylist0000001", "id": uuid.uuid4().hex, "cron": "0 8 * * *"},
        {"name": "Fixture Mix Two", "spotify_id": "fixtureplaylist0000002", "id": uuid.uuid4().hex, "cron": "30 9 * * 1"},
        {"name": "Fixture Mix Three", "spotify_id": "fixtureplaylist0000003", "id": uuid.uuid4().hex, "cron": "15 6 * * *"},
    ]
    credentials = {
        "JELLYFIN_API_KEY": fake("jellyfin-api-key"),
        "DEEZER_ARL": fake("deezer-arl"),
        "SPOTIFY_API_SESSION_COOKIE": fake("spotify-sp-dc"),
        "SCROBBLING_LASTFM_API_KEY": fake("lastfm-api-key"),
        "SCROBBLING_LASTFM_SHARED_SECRET": fake("lastfm-shared-secret"),
        "SCROBBLING_LASTFM_USERNAME": fake("lastfm-user"),
        "SCROBBLING_LASTFM_PASSWORD": fake("lastfm-password"),
        "SCROBBLING_LASTFM_SESSION_KEY": fake("lastfm-session-key"),
        "SCROBBLING_LISTENBRAINZ_USER_TOKEN": fake("listenbrainz-token"),
    }
    values = {
        "BACKEND_TYPE": "Jellyfin",
        "JELLYFIN_URL": ENV_URL,
        "JELLYFIN_USER_ID": user_id,
        # The admin port must answer the harness through Docker's port mapping, as in the original check.
        "ADMIN_BIND_ANY_IP": "true",
        "ADMIN_TRUSTED_SUBNETS": "127.0.0.1/32,172.16.0.0/12,192.168.0.0/16",
        "SPOTIFY_API_ENABLED": "true",
        "SPOTIFY_API_SESSION_COOKIE_SET_DATE": "2026-01-15T00:00:00Z",
        "SPOTIFY_IMPORT_ENABLED": "true",
        "SPOTIFY_IMPORT_PLAYLISTS": json.dumps(
            [[item["name"], item["spotify_id"], item["id"], "first", item["cron"]] for item in playlists],
            separators=(",", ":")),
        "SCROBBLING_ENABLED": "true",
        "SCROBBLING_LASTFM_ENABLED": "true",
        "SCROBBLING_LISTENBRAINZ_ENABLED": "true",
        **credentials,
    }
    lines, replaced = [], set()
    for line in pathlib.Path(example_env).read_text(encoding="utf-8").splitlines():
        key = line.split("=", 1)[0].strip()
        if "=" in line and not line.lstrip().startswith("#") and key in values:
            lines.append(f"{key}={values[key]}")
            replaced.add(key)
        else:
            lines.append(line)
    lines += [f"{key}={value}" for key, value in values.items() if key not in replaced]
    (work / ".env").write_text("\n".join(lines) + "\n", encoding="utf-8")
    password = fake("admin-password")
    (work / "fake").mkdir(exist_ok=True)
    config = {
        "port": 18096,
        "log": str(work / "fake" / "requests.jsonl"),
        "server": {"id": uuid.uuid4().hex, "name": "native-fixture", "version": "10.11.0"},
        "user": {"id": user_id, "name": "fixture-admin", "password": password},
        "api_key": credentials["JELLYFIN_API_KEY"],
        "library": {"id": uuid.uuid4().hex, "name": "Music"},
        "song": {"id": uuid.uuid4().hex, "name": "Fixture Song", "album": "Fixture Album", "artist": "Fixture Artist",
                 "artist_id": uuid.uuid4().hex},
        "playlists": playlists,
        "secrets": sorted(set(credentials.values()) | {password}),
    }
    (work / "fixture.json").write_text(json.dumps(config, indent=2), encoding="utf-8")


def login_body(fixture, out, manage_playlists=False):
    pathlib.Path(out).write_text(json.dumps(
        {"Username": fixture["user"]["name"], "Password": fixture["user"]["password"], "RememberMe": False,
         "ManagePlaylists": manage_playlists}))


def field(answer, name):
    """Reads a field whichever way the endpoint names it (the admin API mixes PascalCase and camelCase)."""
    if not isinstance(answer, dict):
        return None
    for key in (name, name[:1].lower() + name[1:], name[:1].upper() + name[1:]):
        if key in answer:
            return answer[key]
    return None


def login(fixture, response):
    answer = json.loads(load(response))
    check(answer.get("authenticated") is True, "the dashboard sign-in did not create a session")
    user = answer.get("user") or {}
    check(user.get("id") == fixture["user"]["id"], "the session belongs to another media-server user")
    check(user.get("isAdministrator") is True, "the media-server administrator was not signed in as an administrator")


def status(response, expected):
    answer = json.loads(load(response))
    print("Import status:", json.dumps(answer, sort_keys=True))
    check(answer.get("Available") is True, "the import is not available")
    check(answer.get("SourcePresent") is True, "the mounted .env was not found")
    check(answer.get("ServiceAccessAvailable") is True, "the old media-server key was not offered")
    if expected == "first":
        check(answer.get("Completed") is False and answer.get("FirstRun") is True,
              "the import reports an earlier run before anything was imported")
    else:
        check(answer.get("Completed") is True and answer.get("FirstRun") is False and answer.get("LastAppliedAt"),
              "the finished import is not remembered, so the dashboard would ask to import again")


def preview(fixture, response, round_name, out):
    no_secrets(fixture, response)
    answer = json.loads(load(response))
    accounts = {item["ProviderId"]: item for item in answer.get("ProviderAccounts", [])}
    personal = {item["Key"]: item for item in answer.get("Items", []) if item.get("ProviderId") in ("lastfm", "listenbrainz")}
    handoffs = answer.get("PlaylistHandoffs", [])
    print("Preview:", json.dumps({
        "CanApply": answer.get("CanApply"),
        "Conflicts": answer.get("Conflicts"),
        "Warnings": answer.get("Warnings"),
        "ProviderAccounts": {key: value["Action"] for key, value in accounts.items()},
        "PersonalAccounts": {key: value["Action"] for key, value in personal.items()},
        "Playlists": [[item["Name"], item["Action"]] for item in handoffs],
        "PlaylistLinkCount": answer.get("PlaylistLinkCount"),
        "ScheduleCount": answer.get("ScheduleCount"),
        "Backend": answer.get("Backend"),
        "Media": answer.get("Media"),
    }, sort_keys=True))
    check(answer.get("CanApply") is True, "the preview cannot be applied")
    check(answer.get("PreviewToken") and len(answer.get("Revision") or "") == 64, "the preview has no token or revision")
    expected = {item["spotify_id"]: item for item in fixture["playlists"]}
    check(sorted(item["SourcePlaylistId"] for item in handoffs) == sorted(expected),
          "the preview does not list the three playlists from SPOTIFY_IMPORT_PLAYLISTS")
    for item in handoffs:
        source = expected[item["SourcePlaylistId"]]
        check(item["JellyfinTargetPlaylistId"] == source["id"] and item["SyncSchedule"] == source["cron"],
              f"playlist {item['Name']} lost its media-server target or schedule")
    if round_name == "first":
        check(answer.get("Conflicts") == [], "the first preview has conflicts")
        check({key: value["Action"] for key, value in accounts.items()} ==
              {"deezer": "create_disabled_if_missing", "spotify": "create_disabled_if_missing"},
              "the preview does not plan the Deezer and Spotify accounts")
        check({item["Action"] for item in personal.values()} == {"import_for_current_user"} and
              {item["ProviderId"] for item in personal.values()} == {"lastfm", "listenbrainz"},
              "the preview does not plan the Last.fm and ListenBrainz accounts for the administrator")
        check(answer.get("ProviderAccountCount") == 4, "the preview does not count four accounts")
        check([item["Action"] for item in handoffs] == ["import_playlist_link"] * 3 and
              answer.get("PlaylistLinkCount") == 3 and answer.get("ScheduleCount") == 3,
              "the preview does not plan three playlist links with schedules")
        backend = answer.get("Backend") or {}
        check(backend.get("SavesConnection") is True and backend.get("ServiceAccessAction") == "verify_then_encrypt",
              "the preview does not plan to save the media-server connection and verify its key")
    else:
        # Accounts already saved are kept as they are; playlists already linked stay conflict_existing.
        check(all(value["Action"] == "kept_existing" for value in accounts.values()) and len(accounts) == 2,
              "a repeated preview plans new shared accounts")
        check(all(item["Action"] == "kept_existing" for item in personal.values()),
              "a repeated preview plans new personal accounts")
        check([item["Action"] for item in handoffs] == ["conflict_existing"] * 3 and answer.get("PlaylistLinkCount") == 0,
              "a repeated preview plans new playlist links")
    pathlib.Path(out).write_text(json.dumps(
        {"PreviewToken": answer["PreviewToken"], "Revision": answer["Revision"], "Confirmed": True}))


def apply(fixture, response, round_name):
    no_secrets(fixture, response)
    answer = json.loads(load(response))
    summary = {key: answer.get(key) for key in (
        "Success", "AlreadyApplied", "RequiresRestart", "SettingsImported", "ProviderAccountsCreated", "CreatedProviders",
        "PlaylistLinksCreated", "SchedulesCreated", "AccountChecks", "BackendConnectionSaved", "BackendServiceAccess",
        "MediaFilesQueued")}
    print("Apply:", json.dumps(summary, sort_keys=True))
    check(answer.get("Success") is True, "the import did not succeed")
    if round_name == "first":
        check(answer.get("AlreadyApplied") is False, "the first import reports that it was already applied")
        check(answer.get("RequiresRestart") is True, "the import did not ask for the restart that loads the saved connection")
        check(sorted(answer.get("CreatedProviders") or []) == ["deezer", "lastfm", "listenbrainz", "spotify"],
              "the import did not create the four accounts")
        checks = answer.get("AccountChecks") or []
        check(sorted(item["ProviderId"] for item in checks) == ["deezer", "lastfm", "listenbrainz", "spotify"],
              "the import did not report a check for every account")
        check(all(item["Enabled"] is False and item.get("Reason") for item in checks),
              "an account whose check could not succeed was enabled or has no reason")
        check(answer.get("PlaylistLinksCreated") == 3 and answer.get("SchedulesCreated") == 3,
              "the import did not create three playlist links with schedules")
        results = answer.get("PlaylistResults") or []
        print("Playlist results:", json.dumps([[item.get("Name"), item.get("Outcome"), item.get("Enabled")] for item in results]))
        check(answer.get("PlaylistLinksPaused") == 3 and len(results) == 3
              and all(item.get("Enabled") is False and item.get("Reason") for item in results),
              "a playlist whose Spotify account failed its check was not imported paused with a reason")
        check(answer.get("BackendConnectionSaved") is True and answer.get("BackendServiceAccess") == "verified",
              "the import did not save the connection with a verified media-server key")
    else:
        check(answer.get("AlreadyApplied") is True and answer.get("RequiresRestart") is False,
              "a repeated import of the same file did not say it was already applied")


def wait_import(work, seconds):
    work = pathlib.Path(work)
    deadline = time.time() + float(seconds)
    counts = None
    while time.time() < deadline:
        # An installation without a cache mount keeps its data in a hidden folder of the download mount.
        path = next((item for item in (work / "cache/allstarr-v3/allstarr.db", work / "downloads/.allstarr-v3/allstarr.db")
                     if item.is_file()), None)
        if path:
            try:
                db = sqlite3.connect(path, timeout=5)
                try:
                    counts = (db.execute("select count(*) from legacy_env_imports").fetchone()[0],
                              db.execute("select count(*) from onboarding_states").fetchone()[0])
                finally:
                    db.close()
                if counts == (1, 1):
                    print("Version 3 imported the old .env by itself and marked the setup step done.")
                    return
            except sqlite3.Error:
                pass
        time.sleep(2)
    fail(f"version 3 did not import the old .env by itself within {seconds} s (imports, setup records: {counts})")


APP = "http://127.0.0.1:5274"
APP_AUTH = 'MediaBrowser Client="Fixture Player", Device="CI", DeviceId="fixture-player-device", Version="1.0.0"'


def app_request(path, token=None, body=None):
    headers = {"Accept": "application/json",
               "Authorization": APP_AUTH + (f', Token="{token}"' if token else "")}
    if token:
        headers["X-Emby-Token"] = token
    data = None
    if body is not None:
        data = json.dumps(body).encode("utf-8")
        headers["Content-Type"] = "application/json"
    request = urllib.request.Request(APP + path, data=data, headers=headers, method="POST" if body is not None else "GET")
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            return response.status, response.read()
    except urllib.error.HTTPError as error:
        return error.code, error.read()


def app(fixture):
    """What a music app does right after the image swap, before anyone opens the dashboard."""
    user, song = fixture["user"], fixture["song"]
    status, body = app_request("/Users/AuthenticateByName", body={"Username": user["name"], "Pw": user["password"]})
    check(status == 200, f"a music app could not sign in through Allstarr (HTTP {status})")
    signed_in = json.loads(body)
    token = signed_in.get("AccessToken")
    check(token, "the sign-in answer carries no access token")
    check(same_id((signed_in.get("User") or {}).get("Id") or "", user["id"]), "the sign-in answer names another user")

    def songs(query):
        status, body = app_request(f"/Users/{user['id']}/Items?" + urllib.parse.urlencode(query), token)
        check(status == 200, f"the library read {query} answered HTTP {status}")
        return [item.get("Id") or "" for item in json.loads(body).get("Items", [])]

    check(any(same_id(item, song["id"]) for item in songs({"Recursive": "true", "IncludeItemTypes": "Audio"})),
          "the library's song is missing when a music app browses its songs")
    check(any(same_id(item, song["id"]) for item in
              songs({"Recursive": "true", "IncludeItemTypes": "Audio", "searchTerm": song["name"]})),
          "a music app's search does not find the library's song")
    status, body = app_request(f"/Audio/{song['id']}/stream?static=true", token)
    check(status == 200 and body == song_bytes(song),
          f"a music app did not receive the library song's audio (HTTP {status}, {len(body)} bytes)")
    playlist = fixture["playlists"][0]
    status, body = app_request(f"/Playlists/{playlist['id']}/Items?" + urllib.parse.urlencode({"UserId": user["id"]}), token)
    check(status == 200, f"a music app could not open the playlist {playlist['name']} (HTTP {status})")
    check(any(same_id(item.get("Id") or "", song["id"]) for item in json.loads(body).get("Items", [])),
          f"the playlist {playlist['name']} lost its library song")
    print("A music app signed in, browsed, searched, played the library song and opened a playlist before the dashboard was opened.")


def connect(work):
    path = pathlib.Path(work) / "cache/allstarr-v3/allstarr.db"
    check(path.is_file(), "the database is missing")
    return sqlite3.connect(path)


def unix(ticks):
    return (ticks - UNIX_EPOCH_TICKS) / 10_000_000


def database(fixture, work, apply_response):
    db = connect(work)
    imports = db.execute("select AppliedAt from legacy_env_imports").fetchall()
    check(len(imports) == 1, f"expected one import record, found {len(imports)}")
    applied = unix(imports[0][0])
    users = db.execute("select Id, IsAdmin from users where BackendType = 'jellyfin' and BackendPrincipalId = ?",
                       (fixture["user"]["id"],)).fetchall()
    check(len(users) == 1 and users[0][1] == 1, "the importing administrator is not a single administrator user")
    owner = users[0][0]
    accounts = db.execute("select Id, ProviderId, OwnerUserId, Enabled from provider_accounts").fetchall()
    print("Accounts:", json.dumps([[provider, "personal" if account_owner else "shared", bool(enabled)]
                                   for _, provider, account_owner, enabled in sorted(accounts, key=lambda row: row[1])]))
    by_provider = {provider: (account_id, account_owner, enabled) for account_id, provider, account_owner, enabled in accounts}
    check(sorted(by_provider) == ["deezer", "lastfm", "listenbrainz", "spotify"] and len(accounts) == 4,
          "the database does not hold exactly the four imported accounts")
    check(by_provider["deezer"][1] is None and by_provider["spotify"][1] is None,
          "the Deezer and Spotify accounts are not shared accounts")
    check(by_provider["lastfm"][1] == owner and by_provider["listenbrainz"][1] == owner,
          "the Last.fm and ListenBrainz accounts do not belong to the importing administrator")
    check(all(enabled == 0 for _, _, enabled in by_provider.values()), "an account that failed its check is enabled")
    links = db.execute(
        "select l.SourcePlaylistId, l.TargetPlaylistId, l.TargetProtocol, l.TargetBackendInstanceId, l.OwnerUserId, "
        "l.ProviderAccountId, l.Enabled, s.JobType, s.CronExpression, s.Enabled, s.NextRunAt "
        "from playlist_links l join job_schedules s on s.Id = l.ScheduleId").fetchall()
    total_links = db.execute("select count(*) from playlist_links").fetchone()[0]
    check(total_links == 3 and len(links) == 3, f"expected three playlist links with schedules, found {total_links}")
    rows = {row[0]: row for row in links}
    now = time.time()
    for index, playlist in enumerate(fixture["playlists"]):
        check(playlist["spotify_id"] in rows, f"playlist {playlist['name']} was not linked")
        (_, target, protocol, instance, link_owner, account, link_enabled,
         job_type, cron, schedule_enabled, next_run) = rows[playlist["spotify_id"]]
        first_run = ("none" if next_run is None
                     else datetime.datetime.fromtimestamp(unix(next_run), datetime.timezone.utc).isoformat())
        print(f"Playlist link {playlist['name']}: link enabled={bool(link_enabled)}, schedule enabled={bool(schedule_enabled)}, "
              f"first run {first_run}")
        check(target == playlist["id"] and protocol == "jellyfin" and instance == "primary",
              f"playlist {playlist['name']} does not target its media-server playlist")
        check(link_owner == owner and account == by_provider["spotify"][0],
              f"playlist {playlist['name']} is not owned by the administrator with the imported Spotify account")
        check(job_type == "playlist.materialize" and cron == playlist["cron"],
              f"playlist {playlist['name']} has no playlist schedule with its old timing")
        # The Spotify account cannot pass its check here (its sign-in is not real and the container cannot resolve
        # names), so every playlist is imported paused: nothing is scheduled until the person resumes it. A link that
        # is on must have its first sync shortly after the import, one playlist after another.
        if link_enabled:
            expected = FIRST_SYNC_DELAY + FIRST_SYNC_SPACING * index
            check(schedule_enabled and next_run is not None
                  and abs(unix(next_run) - applied - expected) <= 60 and unix(next_run) > now,
                  f"playlist {playlist['name']} does not first run {expected // 60} minutes after the import")
        else:
            check(not schedule_enabled and next_run is None,
                  f"playlist {playlist['name']} is paused but still has a sync scheduled")
        check(not link_enabled, f"playlist {playlist['name']} is switched on although its Spotify account failed its check")
    settings = {row[0] for row in db.execute(
        "select Key from runtime_settings where OwnerUserId is null and Source = 'legacy-env-import'")}
    check({"Backend:Type", "Backend:Url", "Backend:ServiceCredentialReference"} <= settings,
          "the media-server connection and key were not saved")
    reported = "-" if apply_response == "-" else json.loads(load(apply_response)).get("SettingsImported")
    print(f"Imported settings: {reported} reported, {len(settings)} stored")


def snapshot(work, out):
    db = connect(work)

    def rows(sql):
        return [list(row) for row in db.execute(sql)]

    state = {
        "imports": rows("select Id, SourceSha256, AppliedAt from legacy_env_imports order by Id"),
        "applyAudits": rows("select count(*) from audit_events where Action = 'legacy-env.apply'"),
        "users": rows("select Id, BackendType, BackendInstanceId, BackendPrincipalId, IsAdmin from users "
                      "where IsSynthetic = 0 order by Id"),
        "accounts": rows("select Id, ProviderId, OwnerUserId, SecretReferenceId from provider_accounts order by Id"),
        "links": rows("select Id, OwnerUserId, ProviderAccountId, ScheduleId, SourceProviderId, SourcePlaylistId, "
                      "TargetProtocol, TargetBackendInstanceId, TargetPlaylistId from playlist_links order by Id"),
        "schedules": rows("select s.Id, s.JobType, s.CronExpression, s.NextRunAt from job_schedules s "
                          "join playlist_links l on l.ScheduleId = s.Id order by s.Id"),
        "importedSettings": rows("select Key, Revision from runtime_settings "
                                 "where OwnerUserId is null and Source = 'legacy-env-import' order by Key"),
    }
    pathlib.Path(out).write_text(json.dumps(state, indent=1, sort_keys=True))


def same(before, after):
    first, second = json.loads(load(before)), json.loads(load(after))
    changed = sorted(key for key in set(first) | set(second) if first.get(key) != second.get(key))
    check(not changed, "the imported state changed: " + ", ".join(changed))


def subsonic_prepare(example_env, work):
    work = pathlib.Path(work)

    def fake(name):
        return f"fixture-{name}-{secrets.token_hex(12)}"

    credentials = {
        "DEEZER_ARL": fake("deezer-arl"),
        "SPOTIFY_API_SESSION_COOKIE": fake("spotify-sp-dc"),
        "SCROBBLING_LASTFM_API_KEY": fake("lastfm-api-key"),
        "SCROBBLING_LASTFM_SHARED_SECRET": fake("lastfm-shared-secret"),
        "SCROBBLING_LASTFM_USERNAME": fake("lastfm-user"),
        "SCROBBLING_LASTFM_PASSWORD": fake("lastfm-password"),
        "SCROBBLING_LASTFM_SESSION_KEY": fake("lastfm-session-key"),
        "SCROBBLING_LISTENBRAINZ_USER_TOKEN": fake("listenbrainz-token"),
    }
    # Playlist injection was Jellyfin-only in version 2, so the example's empty playlist list stays.
    values = {
        "BACKEND_TYPE": "Subsonic",
        "SUBSONIC_URL": SUBSONIC_URL,
        "ADMIN_BIND_ANY_IP": "true",
        "ADMIN_TRUSTED_SUBNETS": "127.0.0.1/32,172.16.0.0/12,192.168.0.0/16",
        "SPOTIFY_API_ENABLED": "true",
        "SPOTIFY_API_SESSION_COOKIE_SET_DATE": "2026-01-15T00:00:00Z",
        "SCROBBLING_ENABLED": "true",
        "SCROBBLING_LASTFM_ENABLED": "true",
        "SCROBBLING_LISTENBRAINZ_ENABLED": "true",
        **credentials,
    }
    lines, replaced = [], set()
    for line in pathlib.Path(example_env).read_text(encoding="utf-8").splitlines():
        key = line.split("=", 1)[0].strip()
        if "=" in line and not line.lstrip().startswith("#") and key in values:
            lines.append(f"{key}={values[key]}")
            replaced.add(key)
        else:
            lines.append(line)
    lines += [f"{key}={value}" for key, value in values.items() if key not in replaced]
    (work / ".env").write_text("\n".join(lines) + "\n", encoding="utf-8")
    password = fake("admin-password")
    (work / "fake").mkdir(exist_ok=True)
    name = "fixture-admin"
    config = {
        "port": SUBSONIC_PORT,
        "url": SUBSONIC_URL,
        "log": str(work / "fake" / "requests.jsonl"),
        "server": {"type": "fixture-subsonic", "version": "0.1.0 (fixture)"},
        # A Subsonic account is known by its name; the dashboard session reports the name as the user id.
        "user": {"id": name, "name": name, "password": password},
        "folder": {"id": 1, "name": "Music"},
        "secrets": sorted(set(credentials.values()) | {password}),
    }
    (work / "fixture.json").write_text(json.dumps(config, indent=2), encoding="utf-8")


def subsonic_ping_query(fixture):
    salt = secrets.token_hex(8)
    token = hashlib.md5((fixture["user"]["password"] + salt).encode("utf-8")).hexdigest()
    print(f"u={fixture['user']['name']}&t={token}&s={salt}&v=1.16.1&c=v2-qualification&f=json")


def subsonic_ping(fixture, response):
    envelope = json.loads(load(response)).get("subsonic-response") or {}
    check(envelope.get("status") == "ok", "the relayed ping did not succeed")
    check(envelope.get("type") == fixture["server"]["type"] and
          envelope.get("serverVersion") == fixture["server"]["version"],
          "the ping answer did not come from the Subsonic server")


def subsonic_status(response, expected):
    answer = json.loads(load(response))
    print("Import status:", json.dumps(answer, sort_keys=True))
    check(answer.get("Available") is True, "the import is not available")
    check(answer.get("SourcePresent") is True, "the mounted .env was not found")
    check(answer.get("Completed") is True and answer.get("FirstRun") is False and answer.get("LastAppliedAt"),
          "the finished import is not remembered, so the dashboard would ask to import again")
    if expected == "automatic":
        last = field(answer, "LastResult") or {}
        check(field(last, "Automatic") is True, "the import's result does not say it ran by itself")
        check(field(answer, "NeedsReview") is True, "the automatic import's result is not offered for review")
        check(field(last, "SettingsImported") and field(last, "BackendConnectionSaved") is True,
              "the automatic import did not report its settings and the saved connection")
        waiting = {field(part, "Part"): part for part in field(answer, "WaitingForAdministrator") or []}
        personal = waiting.get("personal_accounts") or {}
        check(field(personal, "Reason") == "administrator_unknown" and
              sorted(field(personal, "Items") or []) == ["lastfm", "listenbrainz"],
              "the personal accounts do not wait for an administrator with their reason")
    else:
        check(not field(answer, "WaitingForAdministrator"), "something still waits for an administrator")


def subsonic_onboarding(response, out):
    answer = json.loads(load(response))
    migration = field(answer, "migration") or {}
    index = field(answer, "libraryIndex") or {}
    print("Setup status:", json.dumps({"migration": migration, "libraryIndex": index}, sort_keys=True))
    check(field(migration, "NeedsReview") is True, "the setup status does not point at the automatic import's result")
    last = field(migration, "LastResult") or {}
    check(field(last, "ImportId"), "the setup status does not name the import to acknowledge")
    check(field(index, "State") == "ready" and field(index, "SignedInListenerHasAccess") is True,
          "the library index still waits for Subsonic access after the administrator allowed it at sign-in")
    pathlib.Path(out).write_text(json.dumps({"ImportId": field(last, "ImportId")}))


def subsonic_acknowledged(response):
    answer = json.loads(load(response))
    migration = field(answer, "migration") or {}
    check(field(migration, "NeedsReview") is False, "the acknowledged import is still offered for review")
    check(field(field(migration, "LastResult") or {}, "AcknowledgedAt"), "the acknowledgment was not kept")


def subsonic_wait_import(work, seconds):
    path = pathlib.Path(work) / "cache/allstarr-v3/allstarr.db"
    deadline = time.time() + float(seconds)
    counts = None
    while time.time() < deadline:
        if path.is_file():
            try:
                db = sqlite3.connect(path, timeout=5)
                try:
                    counts = (db.execute("select count(*) from legacy_env_imports where ActorUserId is null").fetchone()[0],
                              db.execute("select count(*) from onboarding_states").fetchone()[0])
                finally:
                    db.close()
                if counts == (1, 0):
                    print("Version 3 imported the old .env by itself for the household, without an administrator.")
                    return
            except sqlite3.Error:
                pass
        time.sleep(2)
    fail(f"version 3 did not import the old .env by itself within {seconds} s (household imports, setup records: {counts})")


def subsonic_wait_index(work, seconds):
    path = pathlib.Path(work) / "cache/allstarr-v3/allstarr.db"
    deadline = time.time() + float(seconds)
    count = None
    while time.time() < deadline:
        try:
            db = sqlite3.connect(path, timeout=5)
            try:
                count = db.execute("select count(*) from library_tracks where Protocol = 'subsonic'").fetchone()[0]
            finally:
                db.close()
            if count:
                print(f"The library index holds {count} songs of the Subsonic library.")
                return
        except sqlite3.Error:
            pass
        time.sleep(2)
    fail(f"the library index held no Subsonic songs within {seconds} s of the administrator allowing access ({count})")


def subsonic_preview(fixture, response, round_name, out):
    no_secrets(fixture, response)
    answer = json.loads(load(response))
    print("Preview:", json.dumps({
        "CanApply": answer.get("CanApply"),
        "Conflicts": answer.get("Conflicts"),
        "Warnings": answer.get("Warnings"),
        "ProviderAccounts": {item["ProviderId"]: item["Action"] for item in answer.get("ProviderAccounts", [])},
        "Playlists": [[item["Name"], item["Action"]] for item in answer.get("PlaylistHandoffs", [])],
        "Backend": answer.get("Backend"),
        "Media": answer.get("Media"),
    }, sort_keys=True))
    check(answer.get("CanApply") is True, "the preview cannot be applied")
    check(answer.get("PreviewToken") and len(answer.get("Revision") or "") == 64, "the preview has no token or revision")
    backend = answer.get("Backend") or {}
    check(backend.get("Backend") == "Subsonic" and backend.get("Endpoint") == fixture["url"],
          "the preview does not show the Subsonic server as the media server")
    check(backend.get("ServiceAccessAction") == "not_provided",
          "the preview plans a media-server key, which a Subsonic installation does not have")
    check(backend.get("SavesConnection") is False, "the connection the automatic import saved is planned again")
    actions = {item["Key"]: item["Action"] for item in answer.get("Items", [])}
    check("requires_administrator" not in actions.values(), "an administrator's preview still leaves something for an administrator")
    if round_name == "administrator":
        personal = {key: action for key, action in actions.items() if key.startswith(("SCROBBLING_LASTFM_", "SCROBBLING_LISTENBRAINZ_"))
                    and key.endswith(("_API_KEY", "_SHARED_SECRET", "_USERNAME", "_PASSWORD", "_SESSION_KEY", "_USER_TOKEN"))}
        check(personal and set(personal.values()) == {"import_for_current_user"},
              f"the administrator's preview does not import the personal accounts that waited: {personal}")
    pathlib.Path(out).write_text(json.dumps(
        {"PreviewToken": answer["PreviewToken"], "Revision": answer["Revision"], "Confirmed": True}))


def subsonic_apply(fixture, response, round_name):
    no_secrets(fixture, response)
    answer = json.loads(load(response))
    summary = {key: answer.get(key) for key in (
        "Success", "AlreadyApplied", "RequiresRestart", "SettingsImported", "ProviderAccountsCreated", "CreatedProviders",
        "AccountChecks", "BackendConnectionSaved", "BackendServiceAccess", "MediaFilesQueued")}
    print("Apply:", json.dumps(summary, sort_keys=True))
    check(answer.get("Success") is True, "the import did not succeed")
    if round_name == "administrator":
        check(answer.get("AlreadyApplied") is False, "the administrator's import reports that it was already applied")
        check(answer.get("RequiresRestart") is False, "the administrator's import asked for a restart it does not need")
        check({"lastfm", "listenbrainz"} <= set(answer.get("CreatedProviders") or []),
              "the administrator's import did not bring over the personal accounts")
        check(not answer.get("WaitingForAdministrator"), "the administrator's import still leaves something waiting")
    else:
        check(answer.get("AlreadyApplied") is True and answer.get("RequiresRestart") is False,
              "a repeated import of the same file did not say it was already applied")


def subsonic_database(fixture, work, stage):
    db = connect(work)
    imports = db.execute("select ActorUserId from legacy_env_imports order by AppliedAt").fetchall()
    accounts = db.execute("select ProviderId, OwnerUserId, Enabled from provider_accounts order by ProviderId").fetchall()
    print("Accounts:", json.dumps([[provider, "personal" if owner else "shared", bool(enabled)]
                                   for provider, owner, enabled in accounts]))
    settings = {row[0] for row in db.execute(
        "select Key from runtime_settings where OwnerUserId is null and Source = 'legacy-env-import'")}
    print(f"Imported settings: {len(settings)} stored")
    check({"Backend:Type", "Backend:Url"} <= settings, "the Subsonic connection was not saved")
    check("Backend:ServiceCredentialReference" not in settings, "a media-server key was saved for a Subsonic server")
    shared = {provider for provider, owner, _ in accounts if owner is None}
    personal = {provider for provider, owner, _ in accounts if owner is not None}
    check({"deezer", "spotify"} <= shared, "the shared service accounts were not imported")
    songs = db.execute("select count(*) from library_tracks where Protocol = 'subsonic'").fetchone()[0]
    if stage == "automatic":
        check(len(imports) == 1 and imports[0][0] is None, f"expected one import made for the household, found {imports}")
        check(not personal, "an import without an administrator gave someone personal accounts")
        check(songs == 0, "the library was indexed before any listener allowed Allstarr to keep a Subsonic password")
        return
    check(len(imports) == 2 and imports[0][0] is None and imports[1][0], f"expected the household and the administrator's import, found {imports}")
    users = db.execute("select Id, IsAdmin from users where lower(BackendType) = 'subsonic' and BackendPrincipalId = ?",
                       (fixture["user"]["name"],)).fetchall()
    check(len(users) == 1 and users[0][1] == 1, "the importing administrator is not a single administrator user")
    check({"lastfm", "listenbrainz"} <= personal, "the personal accounts did not reach the administrator")
    check(songs > 0, "the library index holds no Subsonic songs")


def setup_body(fixture, out):
    # What the first-run page sends with its defaults: Jellyfin, the address, an administrator's sign-in and the
    # ticked "Let Allstarr tell Jellyfin when it adds songs" box, which keeps that sign-in's session for library scans.
    pathlib.Path(out).write_text(json.dumps({
        "backend": "Jellyfin", "url": ENV_URL, "username": fixture["user"]["name"],
        "password": fixture["user"]["password"], "useForLibraryScans": True}))


def setup_status(response, expected):
    answer = json.loads(load(response))
    check(answer.get("storageReady") is True, "the new installation's data folder is not ready")
    if expected == "new":
        check(answer.get("configured") is False, "a new installation already has a media server")
        check(answer.get("csrfToken"), "the first-run page got no form token")
        print(answer["csrfToken"])
    else:
        check(answer.get("configured") is True, "the media server was not saved")
        check(not answer.get("csrfToken"), "the first-run form is still offered after the media server was saved")


def guide(response):
    answer = json.loads(load(response))
    steps = [step.get("id") or step.get("Id") for step in answer.get("steps") or []]
    print("New installation's setup guide:", ", ".join(map(str, steps)))
    check(answer.get("completed") is False, "a new installation's setup guide is already complete")
    check("sources" in steps, "a new installation's setup guide has no step for choosing sources")
    check(not {"original-media", "deployment"} & set(steps), "a new installation's setup guide shows upgrade steps")


def no_password(fixture, folder):
    password = fixture["user"]["password"].encode("utf-8")
    files = [path for path in pathlib.Path(folder).rglob("*") if path.is_file()]
    check(files, f"{folder} is empty")
    leaked = [path.name for path in files if password in path.read_bytes()]
    check(not leaked, f"the administrator's password was stored in {', '.join(leaked)}")
    print(f"The administrator's password is in none of the {len(files)} files of the data folder.")


def save_unknown_setting(folder):
    # A copy of a saved setting under a name no version has.
    db = sqlite3.connect(pathlib.Path(folder) / "allstarr.db")
    columns = [row[1] for row in db.execute("pragma table_info(runtime_settings)")]
    row = db.execute("select * from runtime_settings where OwnerUserId is null limit 1").fetchone()
    check(row, "the installation has no saved setting to copy")
    copy = {**dict(zip(columns, row)), "Id": str(uuid.uuid4()).upper(), "Key": "Fixture:SettingOfAnotherVersion"}
    db.execute(f"insert into runtime_settings ({', '.join(columns)}) values ({', '.join('?' * len(columns))})",
               [copy[column] for column in columns])
    db.commit()
    db.close()


def main(arguments):
    command, rest = (arguments[0], arguments[1:]) if arguments else ("", [])
    commands = {
        "prepare": (2, lambda a: prepare(a[0], a[1])),
        "login-body": (2, lambda a: login_body(fixture_of(a[0]), a[1])),
        "login-body-manage": (2, lambda a: login_body(fixture_of(a[0]), a[1], True)),
        "login": (2, lambda a: login(fixture_of(a[0]), a[1])),
        "status": (2, lambda a: status(a[0], a[1])),
        "preview": (4, lambda a: preview(fixture_of(a[0]), a[1], a[2], a[3])),
        "apply": (3, lambda a: apply(fixture_of(a[0]), a[1], a[2])),
        "wait-import": (2, lambda a: wait_import(a[0], a[1])),
        "app": (1, lambda a: app(fixture_of(a[0]))),
        "database": (3, lambda a: database(fixture_of(a[0]), a[1], a[2])),
        "snapshot": (2, lambda a: snapshot(a[0], a[1])),
        "same": (2, lambda a: same(a[0], a[1])),
        "subsonic-prepare": (2, lambda a: subsonic_prepare(a[0], a[1])),
        "subsonic-ping-query": (1, lambda a: subsonic_ping_query(fixture_of(a[0]))),
        "subsonic-ping": (2, lambda a: subsonic_ping(fixture_of(a[0]), a[1])),
        "subsonic-wait-import": (2, lambda a: subsonic_wait_import(a[0], a[1])),
        "subsonic-status": (2, lambda a: subsonic_status(a[0], a[1])),
        "subsonic-onboarding": (2, lambda a: subsonic_onboarding(a[0], a[1])),
        "subsonic-acknowledged": (1, lambda a: subsonic_acknowledged(a[0])),
        "subsonic-wait-index": (2, lambda a: subsonic_wait_index(a[0], a[1])),
        "subsonic-preview": (4, lambda a: subsonic_preview(fixture_of(a[0]), a[1], a[2], a[3])),
        "subsonic-apply": (3, lambda a: subsonic_apply(fixture_of(a[0]), a[1], a[2])),
        "subsonic-database": (3, lambda a: subsonic_database(fixture_of(a[0]), a[1], a[2])),
        "setup-body": (2, lambda a: setup_body(fixture_of(a[0]), a[1])),
        "setup-status": (2, lambda a: setup_status(a[0], a[1])),
        "guide": (1, lambda a: guide(a[0])),
        "save-unknown-setting": (1, lambda a: save_unknown_setting(a[0])),
        "no-password": (2, lambda a: no_password(fixture_of(a[0]), a[1])),
    }
    if command not in commands or len(rest) != commands[command][0]:
        print(__doc__.strip(), file=sys.stderr)
        return 2
    commands[command][1](rest)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
