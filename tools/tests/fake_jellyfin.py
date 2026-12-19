#!/usr/bin/env python3
"""Small fake Jellyfin server for the version 2 upgrade qualification.

It answers only the calls Allstarr makes while starting, importing an old .env file by itself or for a
signed-in administrator, and checking library and playlist access, plus what a music app needs to sign in,
browse, search and play the library's one song. Every other route answers 404 and is listed by
`report`, so a call added later shows up as a gap instead of passing silently.

    python3 fake_jellyfin.py serve CONFIG.json    # run the server
    python3 fake_jellyfin.py report CONFIG.json   # summarise the request log; exit 1 on a failed check

The request log keeps the method, path, query parameter names, answer and which credential was used.
It never keeps credential values, query values or request bodies.
"""
import json
import re
import sys
import threading
import time
import uuid
from collections import Counter
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, unquote, urlsplit

ID = re.compile(r"^(?:[0-9a-f]{32}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$", re.IGNORECASE)
TOKEN = re.compile(r'Token="([^"]*)"', re.IGNORECASE)
# Writes Allstarr may send during sign-in and import: the sign-in itself, signing out of a check's own session, and
# the empty add Jellyfin playlist targets use to check write permission without changing membership.
ALLOWED_WRITES = {"POST /Users/AuthenticateByName", "POST /Sessions/Logout", "POST /Playlists/{playlistId}/Items (no Ids)"}


def same_id(left, right):
    return left.replace("-", "").lower() == right.replace("-", "").lower()


class Fixture:
    def __init__(self, config):
        self.server = config["server"]
        self.user = config["user"]
        self.api_key = config["api_key"]
        self.library = config["library"]
        self.song = config["song"]
        self.playlists = config["playlists"]
        self.tokens = set()
        self.phase = "setup"
        self.lock = threading.Lock()
        self.log = open(config["log"], "a", encoding="utf-8", buffering=1)

    def record(self, entry):
        with self.lock:
            entry["phase"] = self.phase
            self.log.write(json.dumps(entry, sort_keys=True) + "\n")

    def user_dto(self):
        return {
            "Name": self.user["name"],
            "ServerId": self.server["id"],
            "Id": self.user["id"],
            "HasPassword": True,
            "HasConfiguredPassword": True,
            "EnableAutoLogin": False,
            "Configuration": {"PlayDefaultAudioTrack": True, "HidePlayedInLatest": True},
            "Policy": {
                "IsAdministrator": True,
                "IsHidden": False,
                "IsDisabled": False,
                "EnableAllFolders": True,
                "EnableContentDeletion": False,
                "EnableRemoteAccess": True,
                "AuthenticationProviderId": "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider",
            },
        }

    def public_info(self):
        return {
            "LocalAddress": "http://host.docker.internal:18096",
            "ServerName": self.server["name"],
            "Version": self.server["version"],
            "ProductName": "Jellyfin Server",
            "OperatingSystem": "Linux",
            "Id": self.server["id"],
            "StartupWizardCompleted": True,
        }

    def library_dto(self):
        return {
            "Name": self.library["name"],
            "ServerId": self.server["id"],
            "Id": self.library["id"],
            "Type": "CollectionFolder",
            "CollectionType": "music",
            "IsFolder": True,
            "ImageTags": {},
        }

    def song_dto(self):
        song = self.song
        return {
            "Name": song["name"],
            "ServerId": self.server["id"],
            "Id": song["id"],
            "Type": "Audio",
            "MediaType": "Audio",
            "IsFolder": False,
            "ParentId": self.library["id"],
            "Album": song["album"],
            "AlbumArtist": song["artist"],
            "Artists": [song["artist"]],
            "ArtistItems": [{"Name": song["artist"], "Id": song["artist_id"]}],
            "AlbumArtists": [{"Name": song["artist"], "Id": song["artist_id"]}],
            "RunTimeTicks": 30 * 10_000_000,
            "IndexNumber": 1,
            "Container": "flac",
            "Path": "/music/Fixture Artist/Fixture Album/01 - Fixture Song.flac",
            "DateCreated": "2026-01-01T00:00:00.0000000Z",
            "ImageTags": {},
            "UserData": {"PlayCount": 0, "IsFavorite": False, "Played": False, "Key": song["id"]},
            "MediaSources": [{
                "Id": song["id"],
                "Protocol": "File",
                "Container": "flac",
                "Size": len(song_bytes(song)),
                "SupportsDirectPlay": True,
                "SupportsDirectStream": True,
                "SupportsTranscoding": True,
                "RunTimeTicks": 30 * 10_000_000,
                "MediaStreams": [{"Type": "Audio", "Codec": "flac", "Index": 0, "Channels": 2, "SampleRate": 44100}],
            }],
        }

    def playlist_dto(self, playlist):
        return {
            "Name": playlist["name"],
            "ServerId": self.server["id"],
            "Id": playlist["id"],
            "Type": "Playlist",
            "MediaType": "Audio",
            "IsFolder": True,
            "ChildCount": 0,
            "Overview": "",
            "DateCreated": "2026-01-01T00:00:00.0000000Z",
            "ImageTags": {},
        }

    def find_item(self, item_id):
        if same_id(item_id, self.library["id"]):
            return self.library_dto()
        if same_id(item_id, self.song["id"]):
            return self.song_dto()
        for playlist in self.playlists:
            if same_id(item_id, playlist["id"]):
                return self.playlist_dto(playlist)
        return None

    def find_playlist(self, item_id):
        return next((item for item in self.playlists if same_id(item_id, item["id"])), None)


def song_bytes(song):
    # Stands in for the audio file; a music app must receive exactly these bytes through Allstarr.
    return ("fLaC fixture audio " + song["id"]).encode("utf-8") * 64


def page(items, query):
    start = int(query.get("startindex", "0") or 0)
    limit = query.get("limit")
    selected = items[start:start + int(limit)] if limit else items[start:]
    return {"Items": selected, "TotalRecordCount": len(items), "StartIndex": start}


class Handler(BaseHTTPRequestHandler):
    fixture = None  # set by serve()
    server_version = "FakeJellyfin/1.0"

    def log_message(self, *args):
        pass

    def do_GET(self):
        self.dispatch("GET")

    def do_POST(self):
        self.dispatch("POST")

    def do_DELETE(self):
        self.dispatch("DELETE")

    def do_PUT(self):
        self.dispatch("PUT")

    def do_PATCH(self):
        self.dispatch("PATCH")

    def dispatch(self, method):
        parts = urlsplit(self.path)
        path = unquote(parts.path).rstrip("/") or "/"
        query = {key.lower(): values[-1] for key, values in parse_qs(parts.query, keep_blank_values=True).items()}
        length = int(self.headers.get("Content-Length") or 0)
        body = self.rfile.read(length) if length > 0 else b""
        if path.startswith("/__harness/"):
            self.control(method, path, query)
            return
        auth = self.authentication(query)
        try:
            route, status, payload = self.route(method, path, query, body, auth)
        except (ValueError, KeyError, TypeError) as error:
            route, status, payload = f"{method} {path} (fake failed: {type(error).__name__})", 500, None
        known = route is not None
        if not known:
            route = method + " " + "/".join("{id}" if ID.match(segment) else segment for segment in path.split("/"))
        if method != "GET" and route == "POST /Playlists/{playlistId}/Items":
            route += " (no Ids)" if "ids" not in query else " (with Ids)"
        self.fixture.record({
            "time": time.time(),
            "method": method,
            "route": route,
            "known": known,
            "query": sorted(query),
            "status": status,
            "auth": auth,
        })
        self.answer(status, payload)

    def control(self, method, path, query):
        # Only the harness on this host may switch phases; the container reaches this server from another address.
        if method == "POST" and path == "/__harness/phase" and self.client_address[0] == "127.0.0.1" and query.get("name"):
            with self.fixture.lock:
                self.fixture.phase = query["name"]
            self.answer(204, None)
        else:
            self.answer(404, None)

    def request_token(self, query):
        token = self.headers.get("X-Emby-Token") or self.headers.get("X-MediaBrowser-Token")
        if not token:
            for name in ("Authorization", "X-Emby-Authorization"):
                match = TOKEN.search(self.headers.get(name) or "")
                if match and match.group(1):
                    token = match.group(1)
                    break
        return token or query.get("api_key") or query.get("apikey") or query.get("access_token")

    def authentication(self, query):
        token = self.request_token(query)
        if not token:
            return "none"
        if token == self.fixture.api_key:
            return "service"
        return "user" if token in self.fixture.tokens else "invalid"

    def route(self, method, path, query, body, auth):
        fixture = self.fixture
        lower = path.lower()
        segments = path.split("/")[1:]
        # Placeholders match only identifiers, so a new named route such as /Users/Public stays a visible gap.
        ids = [bool(ID.match(segment)) for segment in segments]
        signed_in = auth in ("service", "user")

        def guarded(name, result):
            return (name, 401, None) if not signed_in else (name, *result)

        if method == "GET" and lower == "/system/info/public":
            return "GET /System/Info/Public", 200, fixture.public_info()
        if method == "GET" and lower == "/system/info":
            return guarded("GET /System/Info", (200, dict(fixture.public_info(), HasPendingRestart=False)))
        if method == "POST" and lower == "/users/authenticatebyname":
            try:
                request = json.loads(body or b"{}")
            except ValueError:
                return "POST /Users/AuthenticateByName", 400, None
            fields = {key.lower(): value for key, value in request.items()} if isinstance(request, dict) else {}
            if fields.get("username") != fixture.user["name"] or fields.get("pw") != fixture.user["password"]:
                return "POST /Users/AuthenticateByName", 401, None
            token = uuid.uuid4().hex
            with fixture.lock:
                fixture.tokens.add(token)
            return "POST /Users/AuthenticateByName", 200, {
                "User": fixture.user_dto(),
                "SessionInfo": {"UserId": fixture.user["id"], "UserName": fixture.user["name"], "Id": uuid.uuid4().hex},
                "AccessToken": token,
                "ServerId": fixture.server["id"],
            }
        if method == "POST" and lower == "/sessions/logout":
            # Like Jellyfin, signing out ends only the session whose token the request carries.
            token = self.request_token(query)
            if signed_in:
                with fixture.lock:
                    fixture.tokens.discard(token)
            return guarded("POST /Sessions/Logout", (204, None))
        if method == "GET" and lower == "/users/me":
            if auth == "service":
                return "GET /Users/Me", 400, None
            return guarded("GET /Users/Me", (200, fixture.user_dto()))
        if method == "GET" and lower == "/users":
            return guarded("GET /Users", (200, [fixture.user_dto()]))
        if method == "GET" and len(segments) == 2 and segments[0].lower() == "users" and ids[1]:
            return guarded("GET /Users/{userId}",
                           (200, fixture.user_dto()) if same_id(segments[1], fixture.user["id"]) else (404, None))
        if method == "GET" and lower in ("/userviews", "/library/mediafolders"):
            name = "GET /UserViews" if lower == "/userviews" else "GET /Library/MediaFolders"
            return guarded(name, (200, page([fixture.library_dto()], query)))
        if method == "GET" and lower == "/items":
            return guarded("GET /Items", (200, self.items(query)))
        if method == "GET" and len(segments) == 3 and segments[0].lower() == "users" and ids[1] and \
                segments[2].lower() == "items":
            if not same_id(segments[1], fixture.user["id"]):
                return guarded("GET /Users/{userId}/Items", (404, None))
            return guarded("GET /Users/{userId}/Items", (200, self.items(query)))
        if method == "GET" and len(segments) == 4 and segments[0].lower() == "users" and ids[1] and \
                segments[2].lower() == "items" and ids[3]:
            item = fixture.find_item(segments[3]) if same_id(segments[1], fixture.user["id"]) else None
            return guarded("GET /Users/{userId}/Items/{itemId}", (200, item) if item else (404, None))
        if len(segments) == 3 and segments[0].lower() == "playlists" and ids[1] and segments[2].lower() == "items":
            playlist = fixture.find_playlist(segments[1])
            if method == "GET":
                # The first playlist holds the library's song, as a version 2 playlist held its local songs.
                songs = [fixture.song_dto()] if playlist is fixture.playlists[0] else []
                return guarded("GET /Playlists/{playlistId}/Items",
                               (200, page(songs, query)) if playlist else (404, None))
            if method == "POST":
                return guarded("POST /Playlists/{playlistId}/Items", (204, None) if playlist else (404, None))
        if method == "GET" and len(segments) == 3 and segments[0].lower() == "audio" and ids[1] and \
                (segments[2].lower() in ("stream", "universal") or segments[2].lower().startswith("stream.")):
            name = "GET /Audio/{itemId}/universal" if segments[2].lower() == "universal" else "GET /Audio/{itemId}/stream"
            return guarded(name, (200, song_bytes(fixture.song)) if same_id(segments[1], fixture.song["id"]) else (404, None))
        return None, 404, None

    def items(self, query):
        fixture = self.fixture
        if query.get("ids"):
            wanted = [value for value in query["ids"].split(",") if value]
            found = [item for item in (fixture.find_item(value) for value in wanted) if item]
            return page(found, query)
        types = {value.strip().lower() for value in query.get("includeitemtypes", "").split(",")}
        if "playlist" in types:
            term = query.get("searchterm", "").lower()
            playlists = [fixture.playlist_dto(item) for item in fixture.playlists if term in item["name"].lower()]
            return page(playlists, query)
        # The library holds one song; asking for albums, artists or other kinds finds nothing.
        if types - {"", "audio"}:
            return page([], query)
        term = query.get("searchterm", "").lower()
        return page([fixture.song_dto()] if term in fixture.song["name"].lower() else [], query)

    def answer(self, status, payload):
        audio = isinstance(payload, bytes)
        data = payload if audio else b"" if payload is None else json.dumps(payload).encode("utf-8")
        self.send_response(status)
        if audio:
            self.send_header("Content-Type", "audio/flac")
            self.send_header("Accept-Ranges", "none")
        elif payload is not None:
            self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        if data:
            self.wfile.write(data)


def serve(config):
    Handler.fixture = Fixture(config)
    server = ThreadingHTTPServer(("0.0.0.0", config["port"]), Handler)
    server.daemon_threads = True
    server.serve_forever()


def report(config):
    try:
        with open(config["log"], encoding="utf-8") as source:
            entries = [json.loads(line) for line in source if line.strip()]
    except FileNotFoundError:
        entries = []
    phases = list(dict.fromkeys(entry["phase"] for entry in entries))
    failures = []
    print("Fake media server requests by phase:")
    for phase in phases:
        current = [entry for entry in entries if entry["phase"] == phase]
        print(f"  {phase}: {len(current)} requests")
        for (route, status, auth), count in sorted(Counter(
                (entry["route"], entry["status"], entry["auth"]) for entry in current if entry["known"]).items()):
            print(f"    {count:4d} x {route} -> {status} ({auth})")
        unknown = Counter(entry["route"] for entry in current if not entry["known"])
        for route, count in sorted(unknown.items()):
            print(f"    {count:4d} x {route} -> 404 NOT IMPLEMENTED IN THE FAKE")
        writes = [entry for entry in current if entry["method"] != "GET"]
        for entry in writes:
            print(f"    write: {entry['route']} query={','.join(entry['query']) or '-'} -> {entry['status']}")
        if phase.startswith("v3"):
            for entry in writes:
                if entry["route"] not in ALLOWED_WRITES:
                    failures.append(f"{phase}: version 3 sent an unexpected write to the media server: {entry['route']}")
    gaps = sorted({(entry["phase"], entry["route"]) for entry in entries if not entry["known"]})
    if gaps:
        print("Calls the fake does not implement (answered 404):")
        for phase, route in gaps:
            print(f"  {phase}: {route}")
    def seen(phase, route, auths):
        return any(entry["phase"] == phase and entry["route"] == route and entry["auth"] in auths and
                   entry["status"] in (200, 204) for entry in entries)

    # The import runs by itself on the first start; a music app then works before anyone opens the dashboard.
    for phase, route, auths, meaning in (
            ("v3-start", "GET /Users", ("service",), "administrator lookup for the automatic import"),
            ("v3-start", "GET /Users/{userId}", ("service",), "media-server key check"),
            ("v3-app", "POST /Users/AuthenticateByName", ("none",), "music app sign-in"),
            ("v3-app", "GET /Audio/{itemId}/stream", ("user", "service"), "library song stream"),
            ("v3-import", "POST /Users/AuthenticateByName", ("none",), "administrator sign-in"),
            ("v3-import", "GET /Users/Me", ("user",), "administrator session check"),
            # A new installation verifies its administrator once, then serves music apps with their own sign-in.
            ("v3-fresh-setup", "POST /Users/AuthenticateByName", ("none",), "administrator check when the server is connected"),
            ("v3-fresh-app", "POST /Users/AuthenticateByName", ("none",), "music app sign-in on a new installation"),
            ("v3-fresh-app", "GET /Audio/{itemId}/stream", ("user", "service"), "library song stream on a new installation")):
        if not seen(phase, route, auths):
            failures.append(f"{phase}: no successful {meaning} ({route} with {' or '.join(auths)} credentials)")
    for failure in failures:
        print("FAILED: " + failure)
    return 1 if failures else 0


def main(arguments):
    if len(arguments) != 2 or arguments[0] not in ("serve", "report"):
        print(__doc__.strip(), file=sys.stderr)
        return 2
    with open(arguments[1], encoding="utf-8") as source:
        config = json.load(source)
    if arguments[0] == "serve":
        serve(config)
        return 0
    return report(config)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
