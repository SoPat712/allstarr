#!/usr/bin/env python3
"""Small fake Subsonic server for the version 2 upgrade qualification.

It answers only the calls Allstarr makes for a Subsonic media server while starting, relaying a music app's
ping, signing an administrator in to the dashboard, importing an old .env file and reading library access.
Every other method answers 404 and is listed by `report`, so a call added later shows up as a gap instead of
passing silently.

    python3 fake_subsonic.py serve CONFIG.json    # run the server
    python3 fake_subsonic.py report CONFIG.json   # summarise the request log; exit 1 on a failed check

Answers use the JSON envelope (`subsonic-response`) and HTTP 200, also for protocol errors, as Subsonic servers
do. Credentials are checked for the one fixture account: `u` with `p` (plain or `enc:` hex) or with `t` and `s`
(md5 of password + salt). The request log keeps the method, Subsonic method name, parameter names, answer and
which credential kind was used. It never keeps credential values, parameter values or request bodies.
"""
import hashlib
import hmac
import json
import sys
import threading
import time
from collections import Counter
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qsl, unquote, urlsplit

API_VERSION = "1.16.1"
# Methods that change the media server. None of them may be sent while starting, signing in or importing.
WRITES = {
    "startScan", "createPlaylist", "updatePlaylist", "deletePlaylist", "star", "unstar", "setRating", "scrobble",
    "savePlayQueue", "savePlayQueueByIndex", "createShare", "updateShare", "deleteShare", "createBookmark",
    "deleteBookmark", "createInternetRadioStation", "updateInternetRadioStation", "deleteInternetRadioStation",
    "createUser", "updateUser", "deleteUser", "changePassword", "createPodcastChannel", "deletePodcastChannel",
    "deletePodcastEpisode", "downloadPodcastEpisode", "refreshPodcasts", "jukeboxControl", "reportPlayback",
}
# Calls the fake answers. Each one is quoted from the code that sends it:
#   ping        Services/Validation/StartupValidation.cs (GET, no credentials, at start),
#               Controllers/SubsonicController.LyricsDiscovery.cs (a music app's ping relayed with its parameters),
#               Filters/SubsonicAuthFilter.cs (credential check before other music calls),
#               Core/Protocols/LibraryBackendBrandResolver.cs (POST form, brand probe)
#   getUser     Controllers/AdminAuthController.cs SubsonicAuthenticationRequest (POST form u/p, dashboard sign-in),
#               Services/Admin/AdminOidcBackendAuthentication.cs CreateSessionRequest (POST form u/t/s, session check),
#               Core/Configuration/BackendConnectionVerifier.cs VerifyAsync (POST form u/p, setup check)
#   getMusicFolders  Core/Protocols/BackendLibraryPermissionSource.cs Subsonic (library access),
#               Core/Matching/BackendLibraryIndexing.cs SubsonicLibraryCatalogScanner (library index discovery)
#   search3     Core/Matching/BackendLibraryIndexing.cs SubsonicLibraryCatalogScanner (library index pages)
KNOWN = {"ping", "getUser", "getMusicFolders", "search3"}
# The library: released songs with invented ids and paths, enough for the library index to have something to show.
SONGS = [
    {"id": "fixture-song-1", "title": "Bohemian Rhapsody", "artist": "Queen", "album": "A Night at the Opera", "year": 1975,
     "duration": 354, "track": 11, "path": "Queen/A Night at the Opera/11 Bohemian Rhapsody.flac"},
    {"id": "fixture-song-2", "title": "Hey Jude", "artist": "The Beatles", "album": "Hey Jude", "year": 1970,
     "duration": 431, "track": 1, "path": "The Beatles/Hey Jude/01 Hey Jude.flac"},
    {"id": "fixture-song-3", "title": "Dreams", "artist": "Fleetwood Mac", "album": "Rumours", "year": 1977,
     "duration": 257, "track": 2, "path": "Fleetwood Mac/Rumours/02 Dreams.flac"},
]


class Fixture:
    def __init__(self, config):
        self.server = config["server"]
        self.user = config["user"]
        self.folder = config["folder"]
        self.phase = "setup"
        self.lock = threading.Lock()
        self.log = open(config["log"], "a", encoding="utf-8", buffering=1)

    def record(self, entry):
        with self.lock:
            entry["phase"] = self.phase
            self.log.write(json.dumps(entry, sort_keys=True) + "\n")

    def envelope(self, **fields):
        return {"subsonic-response": {
            "status": "ok",
            "version": API_VERSION,
            "type": self.server["type"],
            "serverVersion": self.server["version"],
            "openSubsonic": True,
            **fields,
        }}

    def error(self, code, message):
        answer = self.envelope(error={"code": code, "message": message})
        answer["subsonic-response"]["status"] = "failed"
        return answer

    def user_dto(self):
        return {
            "username": self.user["name"],
            "email": "",
            "scrobblingEnabled": True,
            "adminRole": True,
            "settingsRole": True,
            "downloadRole": True,
            "uploadRole": False,
            "playlistRole": True,
            "coverArtRole": True,
            "commentRole": False,
            "podcastRole": False,
            "streamRole": True,
            "jukeboxRole": False,
            "shareRole": False,
            "videoConversionRole": False,
            "folder": [int(self.folder["id"])],
        }


class Handler(BaseHTTPRequestHandler):
    fixture = None  # set by serve()
    server_version = "FakeSubsonic/1.0"

    def log_message(self, *args):
        pass

    def do_GET(self):
        self.dispatch("GET")

    def do_POST(self):
        self.dispatch("POST")

    def do_PUT(self):
        self.dispatch("PUT")

    def do_DELETE(self):
        self.dispatch("DELETE")

    def dispatch(self, method):
        parts = urlsplit(self.path)
        path = unquote(parts.path).rstrip("/") or "/"
        pairs = parse_qsl(parts.query, keep_blank_values=True)
        length = int(self.headers.get("Content-Length") or 0)
        body = self.rfile.read(length) if length > 0 else b""
        if path.startswith("/__harness/"):
            self.control(method, path, dict(pairs))
            return
        # Subsonic accepts its parameters in the query or, for POST, as a form body; Allstarr sends both kinds.
        content_type = (self.headers.get("Content-Type") or "").split(";")[0].strip().lower()
        if method == "POST" and content_type == "application/x-www-form-urlencoded":
            pairs += parse_qsl(body.decode("utf-8"), keep_blank_values=True)
        params = {}
        for key, value in pairs:
            params.setdefault(key, value)
        name = path[len("/rest/"):] if path.startswith("/rest/") else None
        if name and name.endswith(".view"):
            name = name[:-len(".view")]
        route = f"{method} rest/{name}" if name else f"{method} {path}"
        auth = self.authentication(params)
        known = name in KNOWN and method in ("GET", "POST")
        if not known:
            status, payload, result = 404, None, "-"
        elif params.get("f") != "json":
            # Every caller asks for JSON; an XML caller is a gap the fake does not cover.
            known, status, payload, result = False, 404, None, "-"
            route += " (not json)"
        else:
            try:
                payload = self.route(name, params, auth)
            except (ValueError, KeyError, TypeError) as error:
                payload = self.fixture.error(0, f"fake failed: {type(error).__name__}")
            status = 200
            envelope = payload["subsonic-response"]
            result = envelope["status"] if envelope["status"] == "ok" else f"failed:{envelope['error']['code']}"
        self.fixture.record({
            "time": time.time(),
            "method": method,
            "name": name or path,
            "route": route,
            "known": known,
            "params": sorted(params),
            "status": status,
            "result": result,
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

    def authentication(self, params):
        if params.get("apiKey"):
            return "apikey"
        if not params.get("u"):
            return "none"
        if params["u"] != self.fixture.user["name"]:
            return "invalid"
        password = self.fixture.user["password"]
        if params.get("p"):
            given = params["p"]
            if given.startswith("enc:"):
                try:
                    given = bytes.fromhex(given[4:]).decode("utf-8")
                except ValueError:
                    return "invalid"
            return "password" if hmac.compare_digest(given, password) else "invalid"
        if params.get("t") and params.get("s"):
            expected = hashlib.md5((password + params["s"]).encode("utf-8")).hexdigest()
            return "token" if hmac.compare_digest(params["t"].lower(), expected) else "invalid"
        return "none"

    def route(self, name, params, auth):
        fixture = self.fixture
        # The order follows Subsonic servers: required parameters first, then the credential check.
        if auth == "apikey":
            return fixture.error(42, "Provided authentication mechanism not supported")
        if not params.get("u") or not params.get("v") or not params.get("c"):
            return fixture.error(10, "Required parameter is missing")
        if auth != "password" and auth != "token":
            return fixture.error(40, "Wrong username or password")
        if name == "ping":
            return fixture.envelope()
        if name == "getUser":
            if not params.get("username"):
                return fixture.error(10, "Required parameter is missing: username")
            if params["username"].lower() != fixture.user["name"].lower():
                return fixture.error(70, "User not found")
            return fixture.envelope(user=fixture.user_dto())
        if name == "getMusicFolders":
            return fixture.envelope(musicFolders={"musicFolder": [
                {"id": int(fixture.folder["id"]), "name": fixture.folder["name"]}]})
        if name == "search3":
            if "query" not in params:
                return fixture.error(10, "Required parameter is missing: query")
            folder = params.get("musicFolderId")
            if folder is not None and folder != str(fixture.folder["id"]):
                return fixture.error(70, "Music folder not found")
            # An empty query lists the whole library page by page, as the library index asks; any other query matches titles.
            query = params["query"].strip('"').lower()
            matches = [song for song in SONGS if not query or query in song["title"].lower()]
            offset, count = int(params.get("songOffset", "0")), int(params.get("songCount", "20"))
            page = [{**song, "parent": "fixture-album", "isDir": False, "type": "music", "suffix": "flac",
                     "contentType": "audio/flac", "created": "2026-01-15T00:00:00Z", "albumId": "fixture-album",
                     "artistId": "fixture-artist"} for song in matches[offset:offset + count]]
            return fixture.envelope(searchResult3={"song": page} if page else {})
        raise KeyError(name)

    def answer(self, status, payload):
        # Compact separators, as Subsonic servers write them; the start check looks for "status":"ok" verbatim.
        data = b"" if payload is None else json.dumps(payload, separators=(",", ":")).encode("utf-8")
        self.send_response(status)
        if payload is not None:
            self.send_header("Content-Type", "application/json")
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
    print("Fake Subsonic server requests by phase:")
    for phase in phases:
        current = [entry for entry in entries if entry["phase"] == phase]
        print(f"  {phase}: {len(current)} requests")
        for (route, result, auth), count in sorted(Counter(
                (entry["route"], entry["result"], entry["auth"]) for entry in current if entry["known"]).items()):
            print(f"    {count:4d} x {route} -> {result} ({auth})")
        unknown = Counter(entry["route"] for entry in current if not entry["known"])
        for route, count in sorted(unknown.items()):
            print(f"    {count:4d} x {route} -> 404 NOT IMPLEMENTED IN THE FAKE")
        writes = [entry for entry in current if entry["name"] in WRITES]
        for entry in writes:
            print(f"    write: {entry['route']} params={','.join(entry['params']) or '-'} -> {entry['status']}")
        if phase != "setup":
            for entry in writes:
                failures.append(f"{phase}: version 3 sent a write to the media server: {entry['route']}")
    gaps = sorted({(entry["phase"], entry["route"]) for entry in entries if not entry["known"]})
    if gaps:
        print("Calls the fake does not implement (answered 404):")
        for phase, route in gaps:
            print(f"  {phase}: {route}")

    def seen(phase, name, auth):
        return any(entry["phase"] == phase and entry["name"] == name and entry["auth"] == auth and
                   entry["result"] == "ok" for entry in entries)

    for phase, name, auth, meaning in (
            ("subsonic-start", "ping", "token", "relayed music-app ping"),
            ("subsonic-import", "getUser", "password", "administrator sign-in"),
            ("subsonic-import", "getUser", "token", "administrator session check")):
        if not seen(phase, name, auth):
            failures.append(f"{phase}: no successful {meaning} (rest/{name} with {auth} credentials)")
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
