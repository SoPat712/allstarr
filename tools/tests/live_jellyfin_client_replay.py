#!/usr/bin/env python3
"""Replays the requests of real Jellyfin music apps against Jellyfin directly and through Allstarr, and compares them.

The requests come from the apps' published source (Feishin, Finamp, Jellyfin Web, Streamyfin, Fintunes) and, for
Symfonium, from the documented Jellyfin routes a syncing app uses. For library content, status, headers that apps read,
body fields, value types and order must match; rows Allstarr adds from services are listed separately and checked
against the field types of library rows.

Environment (never pass secrets as arguments):
  JELLYFIN_BASE   the media server            ALLSTARR_BASE   Allstarr's music-app address
  JELLYFIN_USER   a throwaway test user       JELLYFIN_PASS   its password
  REPLAY_SEARCH   a search term that finds library songs (default: the longest word of the first song's title and artist)
  REPLAY_ITEM_ID  optional service item id for the service-song checks; otherwise the first one a search returns

Writes happen only as the test user: favorites and played marks are put back, and only playlists made by this run are
changed and deleted. Usage: live_jellyfin_client_replay.py [--only FLOW[,FLOW]] [--json FILE] [--verbose]
"""
from __future__ import annotations

import argparse
import base64
import hashlib
import http.client
import json
import os
import re
import socket
import struct
import sys
import time
import urllib.parse
import uuid
from dataclasses import dataclass, field

HEADERS = ("content-type", "content-length", "content-range", "accept-ranges", "content-disposition", "etag",
           "last-modified", "location", "cache-control", "content-encoding", "access-control-allow-origin")
# Values that differ between any two sign-ins or moments, not between servers.
VOLATILE = {"AccessToken", "PlaySessionId", "LastActivityDate", "LastLoginDate", "LastPlaybackCheckIn", "LocalAddress",
            "Secret", "Code", "LastPausedDate", "DateAdded", "DeviceId", "TranscodingUrl", "RequestReceptionTime",
            "ResponseTransmissionTime", "RemoteEndPoint",
            # Jellyfin itself answers with one or another of an item's UserData keys from one read to the next.
            "Key"}
SERVICE_ID = re.compile(r"^(ext-|allstarr-|vplaylist-)", re.I)


@dataclass
class Reply:
    status: int
    headers: dict
    body: bytes
    seconds: float
    error: str | None = None

    @property
    def json(self):
        try:
            return json.loads(self.body)
        except ValueError:
            return None


@dataclass
class Step:
    name: str
    reply: Reply
    mode: str
    request: str


@dataclass
class Side:
    """One server as seen by one app: its address, credential form and the ids this run made there."""
    base: str
    label: str
    app: str
    device: str
    token: str | None = None
    user: str | None = None
    steps: list = field(default_factory=list)
    made: dict = field(default_factory=dict)

    def authorization(self, token=True):
        value = f'MediaBrowser Client="{self.app}", Device="Replay", DeviceId="{self.device}", Version="1.0.0"'
        return value + (f', Token="{self.token}"' if token and self.token else "")

    def call(self, method, path, query=None, body=None, headers=None, auth=True, limit=None, timeout=60):
        url = urllib.parse.urlsplit(self.base)
        target = url.path.rstrip("/") + path
        if query:
            target += ("&" if "?" in target else "?") + (query if isinstance(query, str) else
                                                          urllib.parse.urlencode(query, doseq=True))
        sent = {"Accept": "application/json, text/plain, */*", "User-Agent": f"{self.app}/1.0.0"}
        if auth:
            sent["Authorization"] = self.authorization()
        data = None
        if body is not None:
            data = body if isinstance(body, bytes) else json.dumps(body).encode()
            sent["Content-Type"] = "application/json"
        elif method == "POST":
            sent["Content-Length"] = "0"
        sent.update(headers or {})
        sent = {key: value for key, value in sent.items() if value is not None}
        kind = http.client.HTTPSConnection if url.scheme == "https" else http.client.HTTPConnection
        connection = kind(url.hostname, url.port, timeout=timeout)
        started = time.monotonic()
        try:
            connection.request(method, target, data, sent)
            response = connection.getresponse()
            content = response.read(limit) if limit else response.read()
            return Reply(response.status, {k.lower(): v for k, v in response.getheaders()}, content,
                         time.monotonic() - started)
        except (OSError, http.client.HTTPException) as error:
            return Reply(0, {}, b"", time.monotonic() - started, type(error).__name__)
        finally:
            connection.close()

    def step(self, name, method, path, query=None, body=None, headers=None, auth=True, mode="json", limit=None):
        if any(step.name == name for step in self.steps):
            raise SystemExit(f"two steps of one flow are called {name!r}")
        reply = self.call(method, path, query, body, headers, auth, limit)
        self.steps.append(Step(name, reply, mode, f"{method} {path.split('?')[0]}"))
        return reply

    def items(self, reply):
        value = reply.json
        return value.get("Items") or [] if isinstance(value, dict) else value or []


def sign_in(side, name, password):
    reply = side.call("POST", "/Users/AuthenticateByName", body={"Username": name, "Pw": password})
    value = reply.json
    if reply.status != 200 or not isinstance(value, dict):
        raise SystemExit(f"sign-in on {side.label} answered HTTP {reply.status}")
    side.token, side.user = value["AccessToken"], value["User"]["Id"]
    return reply


# ---- comparison -------------------------------------------------------------------------------------------------

def kind(value):
    if isinstance(value, bool):
        return "bool"
    if isinstance(value, int):
        return "int"
    if isinstance(value, float):
        return "float"
    return {type(None): "null", str: "string", list: "array", dict: "object"}[type(value)]


def clean(value, side):
    if isinstance(value, dict):
        return {key: "*" if key in VOLATILE and item is not None else clean(item, side) for key, item in value.items()}
    if isinstance(value, list):
        return [clean(item, side) for item in value]
    if isinstance(value, str):
        for name, made in side.made.items():
            if made:
                value = value.replace(made, "{" + name + "}")
        if side.token:
            value = value.replace(side.token, "{token}")
        return value.replace(side.device, "{device}")
    return value


def split_added(value):
    """Takes service rows out of a listing, so the library rows can be compared on their own."""
    if not isinstance(value, dict):
        return value, []
    added, result = [], dict(value)
    for name in ("Items", "SearchHints"):
        rows = value.get(name)
        if isinstance(rows, list):
            extra = [row for row in rows if isinstance(row, dict) and SERVICE_ID.match(str(row.get("Id", "")))]
            if extra:
                added += extra
                result[name] = [row for row in rows if row not in extra]
    if added:
        result.pop("TotalRecordCount", None)
    return result, added


def differences(left, right, path="$", out=None):
    out = [] if out is None else out
    if len(out) > 60:
        return out
    if kind(left) != kind(right):
        out.append(f"{path}: {kind(left)} {short(left)} -> {kind(right)} {short(right)}")
    elif isinstance(left, dict):
        for key in left.keys() - right.keys():
            out.append(f"{path}.{key}: missing (was {kind(left[key])} {short(left[key])})")
        for key in right.keys() - left.keys():
            out.append(f"{path}.{key}: added {kind(right[key])} {short(right[key])}")
        for key in left:
            if key in right:
                differences(left[key], right[key], f"{path}.{key}", out)
    elif isinstance(left, list):
        if len(left) != len(right):
            out.append(f"{path}: {len(left)} rows -> {len(right)} rows")
        ids = [[row.get("Id") for row in rows if isinstance(row, dict)] for rows in (left, right)]
        if ids[0] != ids[1] and sorted(map(str, ids[0])) == sorted(map(str, ids[1])):
            out.append(f"{path}: same rows, other order")
            return out
        for index, pair in enumerate(zip(left, right)):
            differences(*pair, f"{path}[{index}]", out)
    elif left != right:
        out.append(f"{path}: {short(left)} -> {short(right)}")
    return out


def short(value):
    text = json.dumps(value)
    return text if len(text) < 70 else text[:67] + "..."


def summarize(found):
    """The same difference in many rows is one finding."""
    seen = {}
    for text in found:
        key = re.sub(r"\[\d+\]", "[]", text.split(": ", 1)[0]) + "|" + re.sub(r'".*"', '""', text.split(": ", 1)[1])[:24]
        seen.setdefault(key, [text, 0])[1] += 1
    return [text + (f"  (x{count})" if count > 1 else "") for text, count in seen.values()]


def compare(direct, proxied, one, two):
    a, b, notes, added = direct.reply, proxied.reply, [], []
    if a.status != b.status:
        notes.append(f"status {a.status or a.error} -> {b.status or b.error}")
    if a.status == b.status and a.status >= 400:
        return notes, added  # apps read the status of a refusal; its text is each server's own
    left, right = a.json, b.json
    if direct.mode in ("json", "shape"):
        if left is not None or right is not None:
            right, added = split_added(right)
            if added and isinstance(left, dict):
                left = {key: item for key, item in left.items() if key != "TotalRecordCount"}
            if direct.mode == "json" and left is not None and right is not None:
                notes += summarize(differences(clean(left, one), clean(right, two)))
            elif kind(left) != kind(right):
                notes.append(f"body {kind(left)} -> {kind(right)}")
        elif a.body != b.body:
            notes.append(f"body {a.body[:60]!r} -> {b.body[:60]!r}")
    elif direct.mode == "bytes" and a.body != b.body:
        notes.append(f"bytes {len(a.body)} -> {len(b.body)}, contents differ")
    for name in HEADERS:
        if name == "content-length" and direct.mode in ("json", "shape", "status"):
            continue
        one_value, two_value = (each.headers.get(name) for each in (a, b))
        if name == "content-type":
            one_value, two_value = ((value or "").split(";")[0] or None for value in (one_value, two_value))
        if name == "location" and one_value and two_value:
            one_value, two_value = (value.replace(each.base, "") for value, each in ((one_value, one), (two_value, two)))
        if one_value != two_value:
            notes.append(f"header {name}: {one_value} -> {two_value}")
    return notes, added


def type_map(rows):
    known = {}
    for row in rows:
        for key, value in row.items():
            known.setdefault(key, set()).add(kind(value))
    return known


# ---- the apps ---------------------------------------------------------------------------------------------------

FEISHIN = {"artist": ["Genres", "DateCreated", "ExternalUrls", "Overview", "SortName", "ProviderIds"],
           "album": ["Tags", "Studios", "SortName", "ProviderIds", "ChildCount"],
           "album1": ["Genres", "DateCreated", "ChildCount", "Tags", "ProviderIds"],
           "folder": ["Genres", "DateCreated", "MediaSources", "ParentId"],
           "playlist": ["ChildCount", "Genres", "DateCreated", "ParentId", "Overview"],
           "playlist1": ["Genres", "DateCreated", "MediaSources", "ChildCount", "ParentId", "SortName"],
           "song": ["Genres", "DateCreated", "MediaSources", "ParentId", "Tags", "SortName", "ProviderIds"]}
FINAMP = "ChildCount,DateCreated,DateLastMediaAdded,Etag,Genres,ParentId,ProviderIds,Tags,SortName"
WEB_IMAGES = {"ImageTypeLimit": 1, "EnableImageTypes": "Primary,Backdrop,Banner,Thumb"}


def seed(side):
    """Library ids every flow uses, read once from the media server itself."""
    def rows(types, **query):
        return side.items(side.call("GET", "/Items", {"userId": side.user, "IncludeItemTypes": types, "Recursive": "true",
                                                      "SortBy": "SortName", "Limit": 40, **query}))
    songs = rows("Audio", Fields="MediaSources")
    views = side.items(side.call("GET", "/UserViews", {"userId": side.user}))
    music = next((view["Id"] for view in views if view.get("CollectionType") == "music"), None)
    if not songs or not music:
        raise SystemExit("the test user sees no music library")
    song = next((row for row in songs if row.get("AlbumId") and row.get("ArtistItems")), songs[0])
    album = side.call("GET", f"/Items/{song['AlbumId']}", {"userId": side.user}).json
    genres = side.items(side.call("GET", "/MusicGenres", {"userId": side.user, "Limit": 5}))
    lyric = next(iter(rows("Audio", hasLyrics="true")), None)
    return {"music": music, "song": song["Id"], "album": album["Id"], "songs": [row["Id"] for row in songs],
            "artist": (album.get("AlbumArtists") or song["ArtistItems"])[0]["Id"], "name": song["Name"],
            "genre": genres[0]["Id"] if genres else None, "lyric": (lyric or song)["Id"], "year": album.get("ProductionYear")}


def public(s, c):
    anonymous = {"Authorization": s.authorization(False)}
    s.step("server info before sign-in", "GET", "/System/Info/Public", auth=False)
    s.step("server info, lower case", "GET", "/system/info/public", headers=anonymous)
    s.step("server info HEAD", "HEAD", "/System/Info/Public", auth=False, mode="status")
    s.step("ping", "GET", "/System/Ping", auth=False)
    s.step("ping by POST", "POST", "/System/Ping", auth=False)
    s.step("public users", "GET", "/Users/Public", auth=False)
    s.step("branding configuration", "GET", "/Branding/Configuration", auth=False)
    s.step("branding css", "GET", "/Branding/Css", auth=False, mode="bytes")
    s.step("web app start page", "GET", "/web/", auth=False, mode="bytes")
    s.step("web app without a slash", "GET", "/web", auth=False, mode="status")
    s.step("web app settings", "GET", "/web/config.json", auth=False, mode="bytes")
    s.step("server root", "GET", "/", auth=False, mode="status")
    s.step("quick connect available", "GET", "/QuickConnect/Enabled", headers=anonymous)
    s.step("wrong password", "POST", "/Users/AuthenticateByName", body={"Username": c["name_in"], "Pw": "not-it"},
           headers=anonymous)
    s.step("sign-in without an app name", "POST", "/Users/AuthenticateByName",
           body={"Username": c["name_in"], "Pw": c["password"]}, auth=False)
    s.step("library without a sign-in", "GET", "/Items", auth=False, mode="status")
    s.step("me without a sign-in", "GET", "/Users/Me", auth=False, mode="status")
    s.step("me with a dead token", "GET", "/Users/Me", mode="status",
           headers={"Authorization": s.authorization(False) + ', Token="00000000000000000000000000000000"'})
    preflight = {"Origin": "https://app.example.com", "Access-Control-Request-Method": "GET",
                 "Access-Control-Request-Headers": "authorization"}
    s.step("browser preflight", "OPTIONS", "/Items", headers=preflight, auth=False, mode="status")


def sign_in_forms(s, c):
    s.step("password", "POST", "/Users/AuthenticateByName", body={"Username": c["name_in"], "Pw": c["password"]},
           headers={"Authorization": s.authorization(False)})
    s.step("password, lower-case path", "POST", "/users/authenticatebyname",
           body={"Username": c["name_in"], "Pw": c["password"]}, headers={"Authorization": s.authorization(False)})
    # Signing in again with the same device replaces its token.
    value = s.call("POST", "/Users/AuthenticateByName", body={"Username": c["name_in"], "Pw": c["password"]}).json
    s.token = value["AccessToken"]
    started = s.step("quick connect start", "POST", "/QuickConnect/Initiate", headers={"Authorization": s.authorization(False)})
    secret = (started.json or {}).get("Secret")
    if secret:
        s.made["secret"], s.made["code"] = secret, started.json["Code"]
        s.step("quick connect waiting", "GET", "/QuickConnect/Connect", {"Secret": secret}, auth=False)
        s.step("quick connect approve", "POST", "/QuickConnect/Authorize", {"code": started.json["Code"], "userId": s.user})
        s.step("quick connect approved", "GET", "/QuickConnect/Connect", {"secret": secret}, auth=False)
        value = s.step("quick connect sign-in", "POST", "/Users/AuthenticateWithQuickConnect", body={"Secret": secret},
                       headers={"Authorization": s.authorization(False)}).json
        s.token = (value or {}).get("AccessToken") or s.token
    s.step("quick connect unknown secret", "GET", "/QuickConnect/Connect", {"secret": "0" * 64}, auth=False, mode="status")
    me = "/Users/Me"
    bare = s.authorization(False)
    s.step("MediaBrowser header", "GET", me)
    s.step("ApiKey in the address", "GET", me, {"ApiKey": s.token}, auth=False)
    s.step("apiKey in the address", "GET", me, {"apiKey": s.token}, auth=False)
    s.step("user id in the header (Finamp)", "GET", me, headers={
        "Authorization": f'MediaBrowser UserId="{s.user}", Token="{s.token}", Client="Finamp", Device="Replay",'
                         f'DeviceId="{s.device}", Version="1.1.0"'})
    s.step("legacy: X-Emby-Authorization", "GET", me, headers={"X-Emby-Authorization": s.authorization()}, auth=False)
    s.step("legacy: X-Emby-Token", "GET", me, headers={"X-Emby-Token": s.token}, auth=False)
    s.step("legacy: X-Emby-Token beside an app header", "GET", me, headers={"X-Emby-Token": s.token, "Authorization": bare})
    s.step("legacy: X-MediaBrowser-Token", "GET", me, headers={"X-MediaBrowser-Token": s.token}, auth=False)
    s.step("legacy: api_key", "GET", me, {"api_key": s.token}, auth=False)
    s.step("user", "GET", f"/Users/{s.user}")
    s.step("server info", "GET", "/System/Info")
    s.step("server endpoint", "GET", "/System/Endpoint")


def feishin(s, c):
    user, base = s.user, f"/users/{s.user}/items"
    s.step("music folders", "GET", base)
    s.step("server info", "GET", "/system/info")
    artist = {"Fields": FEISHIN["artist"], "ImageTypeLimit": 1, "Limit": 30, "Recursive": "true", "SortBy": "SortName,Name",
              "SortOrder": "Ascending", "StartIndex": 0, "UserId": user}
    s.step("album artists", "GET", "/artists/albumArtists", artist)
    s.step("album artists, page two in one library", "GET", "/artists/albumArtists",
           {**artist, "StartIndex": 30, "ParentId": c["music"]})
    s.step("album artists count", "GET", "/artists/albumArtists", {**artist, "Limit": 1})
    s.step("album artists, favorites", "GET", "/artists/albumArtists", {**artist, "IsFavorite": "true"})
    s.step("artists", "GET", "/artists", artist)
    album = {"Fields": FEISHIN["album"], "IncludeItemTypes": "MusicAlbum", "Limit": 30, "Recursive": "true",
             "SortBy": "SortName", "SortOrder": "Ascending", "StartIndex": 0}
    s.step("albums", "GET", base, album)
    s.step("albums, recently added in one library", "GET", base,
           {**album, "SortBy": "DateCreated,SortName", "SortOrder": "Descending", "ParentId": c["music"]})
    s.step("albums, last page", "GET", base, {**album, "StartIndex": 100000})
    if c["year"]:
        s.step("albums by year", "GET", base, {**album, "Years": f"{c['year']},{c['year'] + 1}"})
    if c["genre"]:
        s.step("albums by genre", "GET", base, {**album, "GenreIds": c["genre"]})
    s.step("albums of an artist", "GET", base, {**album, "AlbumArtistIds": c["artist"]})
    s.step("albums an artist appears on", "GET", base, {**album, "ContributingArtistIds": c["artist"]})
    s.step("albums, random", "GET", base, {**album, "SortBy": "Random"}, mode="shape")
    s.step("album", "GET", f"{base}/{c['album']}", {"Fields": FEISHIN["album1"]})
    song = {"Fields": FEISHIN["song"], "IncludeItemTypes": "Audio", "Recursive": "true", "StartIndex": 0, "Limit": 30,
            "SortBy": "Album,SortName", "SortOrder": "Ascending"}
    s.step("album songs", "GET", base, {"EnableUserData": "true", "Fields": FEISHIN["song"], "IncludeItemTypes": "Audio",
                                        "ParentId": c["album"], "Recursive": "true", "StartIndex": 0, "UserId": user,
                                        "SortBy": "ParentIndexNumber,IndexNumber,SortName", "SortOrder": "Ascending"})
    s.step("songs", "GET", base, song)
    s.step("songs, most played", "GET", base, {**song, "SortBy": "PlayCount,SortName", "SortOrder": "Descending"})
    s.step("songs, favorites", "GET", base, {**song, "IsFavorite": "true"})
    s.step("songs of albums", "GET", base, {**song, "AlbumIds": c["album"]})
    s.step("songs, never played", "GET", base, {**song, "IsPlayed": "false"})
    s.step("songs with audiobooks on", "GET", base, {**song, "IncludeItemTypes": "Audio,AudioBook"})
    s.step("top songs of an artist", "GET", base, {**song, "ArtistIds": c["artist"], "SortBy": "CommunityRating",
                                                   "SortOrder": "Descending", "UserId": user})
    s.step("song", "GET", f"{base}/{c['song']}")
    s.step("artist", "GET", f"{base}/{c['artist']}", {"Fields": ["Genres", "Overview", "SortName"]})
    s.step("similar artists", "GET", f"/artists/{c['artist']}/similar", {"Limit": 10}, mode="shape")
    s.step("similar songs", "GET", f"/items/{c['song']}/similar", {"Fields": FEISHIN["song"], "Limit": 20, "UserId": user},
           mode="shape")
    s.step("song radio", "GET", f"/items/{c['song']}/InstantMix", {"Fields": FEISHIN["song"], "Limit": 20, "UserId": user},
           mode="shape")
    s.step("genres", "GET", "/musicgenres", {"EnableTotalRecordCount": "true", "Fields": ["ItemCounts"], "Limit": 30,
                                             "Recursive": "true", "SortBy": "SortName", "SortOrder": "Ascending",
                                             "StartIndex": 0, "UserId": user})
    s.step("genres in one library", "GET", "/musicgenres", {"ParentId": c["music"], "UserId": user, "SortBy": "SortName"})
    s.step("filters", "GET", "/items/filters", {"IncludeItemTypes": "Audio", "UserId": user, "ParentId": c["music"]})
    s.step("album filters", "GET", "/items/filters", {"IncludeItemTypes": "MusicAlbum", "UserId": user})
    s.step("studios", "GET", "/studios", {"EnableTotalRecordCount": "true", "IncludeItemTypes": "Audio"})
    s.step("folders of a library", "GET", base, {"ParentId": c["music"]})
    s.step("folder", "GET", base, {"Fields": FEISHIN["folder"], "ParentId": c["music"], "SortBy": "SortName",
                                   "SortOrder": "Ascending"})
    playlists = {"Fields": FEISHIN["playlist"], "IncludeItemTypes": "Playlist", "Limit": 50, "MediaTypes": "Audio, Unknown",
                 "Recursive": "true", "SortBy": "SortName", "SortOrder": "Ascending", "StartIndex": 0}
    s.step("playlists", "GET", base, playlists)
    s.step("lyrics", "GET", f"/audio/{c['lyric']}/Lyrics")
    s.step("lyrics of a song without any", "GET", f"/audio/{c['silent']}/Lyrics", mode="status")
    s.step("user", "GET", f"/users/{user}")
    s.step("scan status", "GET", "/ScheduledTasks", mode="status")


def finamp(s, c):
    user, base = s.user, f"/Users/{s.user}/Items"
    s.step("views", "GET", f"/Users/{user}/Views")
    listing = {"Recursive": "true", "Fields": FINAMP, "StartIndex": 0, "Limit": 30, "ParentId": c["music"],
               "SortBy": "SortName", "SortOrder": "Ascending"}
    for name, types in (("songs", "Audio"), ("albums", "MusicAlbum"), ("artists", "MusicArtist"), ("genres", "MusicGenre"),
                        ("playlists", "Playlist")):
        query = {**listing, "IncludeItemTypes": types}
        if name == "playlists":
            query.pop("ParentId")
        s.step(name, "GET", base, query)
    s.step("songs by letter", "GET", base, {**listing, "IncludeItemTypes": "Audio", "NameStartsWithOrGreater": "M"})
    s.step("albums by letter", "GET", base, {**listing, "IncludeItemTypes": "MusicAlbum", "NameStartsWith": "S"})
    s.step("albums before A", "GET", base, {**listing, "IncludeItemTypes": "MusicAlbum", "NameLessThan": "A"})
    s.step("recently played songs", "GET", base, {**listing, "IncludeItemTypes": "Audio", "SortBy": "DatePlayed",
                                                  "SortOrder": "Descending", "Filters": "IsPlayed"})
    s.step("favorite songs", "GET", base, {**listing, "IncludeItemTypes": "Audio", "Filters": "IsFavorite"})
    s.step("favorite songs, new form", "GET", base, {**listing, "IncludeItemTypes": "Audio", "isFavorite": "true"})
    s.step("downloaded fields", "GET", base, {"IncludeItemTypes": "Audio", "ParentId": c["album"],
                                              "SortBy": "ParentIndexNumber,IndexNumber,SortName",
                                              "Fields": FINAMP + ",MediaSources,SortName,People"})
    s.step("items by id", "GET", base, {"ids": ",".join(c["songs"][:5]), "Fields": FINAMP})
    s.step("latest albums", "GET", f"{base}/Latest", {"IncludeItemTypes": "MusicAlbum", "ParentId": c["music"],
                                                      "Fields": FINAMP, "Limit": 20})
    s.step("latest songs", "GET", f"{base}/Latest", {"IncludeItemTypes": "Audio", "Limit": 20, "GroupItems": "false",
                                                     "Fields": FINAMP})
    s.step("performing artists", "GET", "/Artists", {"ParentId": c["music"], "SortBy": "SortName", "SortOrder": "Ascending",
                                                     "Fields": FINAMP, "StartIndex": 0, "Limit": 30})
    s.step("performing artists by genre", "GET", "/Artists", {"GenreIds": c["genre"], "Fields": FINAMP, "Limit": 30})
    s.step("album artists", "GET", "/Artists/AlbumArtists", {"ParentId": c["music"], "Recursive": "true", "UserId": user,
                                                             "SortBy": "SortName", "SortOrder": "Ascending",
                                                             "Fields": FINAMP, "EnableUserData": "true",
                                                             "StartIndex": 0, "Limit": 30})
    s.step("album artists by letter", "GET", "/Artists/AlbumArtists", {"NameStartsWith": "B", "UserId": user, "Limit": 30,
                                                                       "Fields": FINAMP, "SortBy": "SortName"})
    s.step("genres of albums", "GET", "/Genres", {"IncludeItemTypes": "MusicAlbum", "ParentId": c["music"], "Fields": FINAMP,
                                        "SortBy": "SortName", "StartIndex": 0, "Limit": 30})
    s.step("albums of a genre", "GET", base, {**listing, "IncludeItemTypes": "MusicAlbum", "GenreIds": c["genre"]})
    s.step("albums of an artist", "GET", base, {**listing, "IncludeItemTypes": "MusicAlbum", "AlbumArtistIds": c["artist"],
                                                "SortBy": "PremiereDate,SortName"})
    s.step("songs of an artist", "GET", base, {**listing, "IncludeItemTypes": "Audio", "ArtistIds": c["artist"]})
    s.step("songs an artist appears on", "GET", base, {**listing, "IncludeItemTypes": "Audio",
                                                       "contributingArtistIds": c["artist"]})
    s.step("album", "GET", f"{base}/{c['album']}")
    s.step("artist", "GET", f"{base}/{c['artist']}")
    s.step("song", "GET", f"{base}/{c['song']}")
    s.step("similar albums", "GET", f"/Albums/{c['album']}/Similar", {"userId": user, "limit": 10}, mode="shape")
    s.step("instant mix", "GET", f"/Items/{c['song']}/InstantMix", {"userId": user, "limit": 20, "enableImages": "true",
                                                                     "enableImageTypes": ["Primary", "Disc", "Thumb", "Art"]},
           mode="shape")
    s.step("playback info", "GET", f"/Items/{c['song']}/PlaybackInfo", {"userId": user})
    s.step("playback info by POST", "POST", f"/Items/{c['song']}/PlaybackInfo",
           body={"UserId": user, "DeviceProfile": FINAMP_PROFILE})
    s.step("lyrics", "GET", f"/Audio/{c['lyric']}/Lyrics")
    s.step("capabilities", "POST", "/Sessions/Capabilities/Full", body={
        "PlayableMediaTypes": ["Audio"], "SupportedCommands": ["MoveUp", "SetVolume"], "SupportsMediaControl": True,
        "SupportsPersistentIdentifier": True})
    s.step("capabilities in the address", "POST", "/Sessions/Capabilities", {
        "playableMediaTypes": "Audio", "supportedCommands": "SetVolume", "supportsMediaControl": "true",
        "supportsPersistentIdentifier": "true"})


FINAMP_PROFILE = {"MaxStreamingBitrate": 999999999, "MusicStreamingTranscodingBitrate": 320000,
                  "DirectPlayProfiles": [{"Container": "flac", "Type": "Audio"}, {"Container": "mp3", "Type": "Audio"},
                                         {"Container": "m4a", "AudioCodec": "aac,alac", "Type": "Audio"}],
                  "TranscodingProfiles": [{"Container": "ts", "Type": "Audio", "AudioCodec": "aac", "Protocol": "hls",
                                           "Context": "Streaming"}]}


def jellyfin_web(s, c):
    user = s.user
    s.step("views", "GET", "/UserViews", {"userId": user})
    s.step("views, older route", "GET", f"/Users/{user}/Views")
    s.step("display preferences", "GET", "/DisplayPreferences/usersettings", {"userId": user, "client": "emby"})
    s.step("music view preferences", "GET", f"/DisplayPreferences/{c['music']}", {"userId": user, "client": "emby"},
           mode="status")
    s.step("endpoint", "GET", "/System/Endpoint")
    s.step("web pages of plugins", "GET", "/web/ConfigurationPages", {"enableInMainMenu": "true"}, mode="status")
    s.step("library view item", "GET", f"/Users/{user}/Items/{c['music']}")
    common = {"SortOrder": "Ascending", "Recursive": "true", "Fields": "PrimaryImageAspectRatio,SortName", "StartIndex": 0,
              **WEB_IMAGES, "Limit": 100, "ParentId": c["music"]}
    s.step("albums", "GET", f"/Users/{user}/Items", {**common, "SortBy": "SortName", "IncludeItemTypes": "MusicAlbum"})
    s.step("songs", "GET", f"/Users/{user}/Items", {**common, "SortBy": "Album,SortName", "IncludeItemTypes": "Audio",
                                                    "Fields": "ParentId"})
    s.step("album artists", "GET", "/Artists/AlbumArtists", {**common, "SortBy": "SortName", "userId": user})
    s.step("artists", "GET", "/Artists", {**common, "SortBy": "SortName", "userId": user})
    s.step("genres", "GET", "/Genres", {**common, "SortBy": "SortName", "IncludeItemTypes": "MusicAlbum", "userId": user,
                                        "Fields": "PrimaryImageAspectRatio,ItemCounts"})
    s.step("recently added", "GET", f"/Users/{user}/Items/Latest", {
        "IncludeItemTypes": "Audio", "Limit": 24, "Fields": "PrimaryImageAspectRatio", "ParentId": c["music"], **WEB_IMAGES,
        "EnableTotalRecordCount": "false"})
    s.step("latest, new route", "GET", "/Items/Latest", {
        "userId": user, "limit": 16, "fields": ["PrimaryImageAspectRatio", "Path"], "parentId": c["music"],
        "imageTypeLimit": 1, "enableImageTypes": ["Primary", "Backdrop", "Thumb"]})
    s.step("continue listening", "GET", "/UserItems/Resume", {
        "userId": user, "limit": 12, "fields": "PrimaryImageAspectRatio", "enableTotalRecordCount": "false",
        "mediaTypes": "Audio", **WEB_IMAGES})
    s.step("continue listening, older route", "GET", f"/Users/{user}/Items/Resume", {
        "Limit": 12, "Recursive": "true", "Fields": "PrimaryImageAspectRatio", "MediaTypes": "Audio", **WEB_IMAGES})
    s.step("recently played", "GET", f"/Users/{user}/Items", {
        "SortBy": "DatePlayed", "SortOrder": "Descending", "IncludeItemTypes": "Audio", "Limit": 10, "Recursive": "true",
        "Fields": "PrimaryImageAspectRatio", "Filters": "IsPlayed", "ParentId": c["music"], **WEB_IMAGES,
        "EnableTotalRecordCount": "false"})
    s.step("favorites", "GET", f"/Users/{user}/Items", {
        "SortBy": "SeriesName,SortName", "SortOrder": "Ascending", "Filters": "IsFavorite", "Recursive": "true",
        "Fields": "PrimaryImageAspectRatio", "CollapseBoxSetItems": "false", "ExcludeLocationTypes": "Virtual",
        "EnableTotalRecordCount": "false", "Limit": 20, "IncludeItemTypes": "MusicAlbum"})
    s.step("album page", "GET", f"/Users/{user}/Items/{c['album']}")
    s.step("album songs", "GET", f"/Users/{user}/Items", {
        "ParentId": c["album"], "Fields": "ItemCounts,PrimaryImageAspectRatio,CanDelete,MediaSourceCount",
        "SortBy": "ParentIndexNumber,IndexNumber,SortName"})
    s.step("artist page", "GET", f"/Users/{user}/Items/{c['artist']}")
    s.step("more like this", "GET", f"/Items/{c['album']}/Similar", {
        "userId": user, "limit": 12, "fields": "PrimaryImageAspectRatio,CanDelete", "ExcludeArtistIds": c["artist"]},
        mode="shape")
    s.step("item counts", "GET", "/Items/Counts", {"userId": user})
    s.step("filters", "GET", "/Items/Filters", {"UserId": user, "ParentId": c["music"], "IncludeItemTypes": "Audio"})
    s.step("new filters", "GET", "/Items/Filters2", {"UserId": user, "ParentId": c["music"], "IncludeItemTypes": "Audio"})
    s.step("playlists for a new entry", "GET", f"/Users/{user}/Items", {
        "Recursive": "true", "IncludeItemTypes": "Playlist", "SortBy": "SortName", "EnableTotalRecordCount": "false"})
    s.step("collections", "GET", f"/Users/{user}/Items", {"IncludeItemTypes": "BoxSet", "Recursive": "true"}, mode="status")
    s.step("special features", "GET", f"/Users/{user}/Items/{c['song']}/SpecialFeatures", mode="status")
    s.step("ancestors", "GET", f"/Items/{c['song']}/Ancestors", {"userId": user})
    s.step("theme songs", "GET", f"/Items/{c['album']}/ThemeMedia", {"userId": user, "InheritFromParent": "true"},
           mode="status")
    s.step("suggestions", "GET", "/Items/Suggestions", {"userId": user, "type": "Audio", "limit": 10}, mode="shape")
    s.step("sync play groups", "GET", "/SyncPlay/List", mode="status")
    s.step("sessions", "GET", "/Sessions", {"controllableByUserId": user}, mode="shape")
    s.step("cultures", "GET", "/Localization/Cultures", mode="status")


def streamyfin(s, c):
    user = s.user
    s.step("time", "GET", "/GetUtcTime")
    s.step("views", "GET", "/UserViews", {"userId": user})
    page = {"userId": user, "parentId": c["music"], "sortOrder": "Ascending", "limit": 40, "startIndex": 0,
            "recursive": "true"}
    s.step("albums", "GET", "/Items", {**page, "includeItemTypes": "MusicAlbum", "sortBy": "SortName"})
    s.step("artists", "GET", "/Artists", {k: v for k, v in page.items() if k != "recursive"})
    s.step("playlists", "GET", "/Items", {"userId": user, "includeItemTypes": "Playlist", "sortBy": "SortName",
                                          "sortOrder": "Ascending", "limit": 40, "startIndex": 0, "recursive": "true",
                                          "mediaTypes": "Audio"})
    images = {"imageTypeLimit": 1, "enableImageTypes": ["Primary", "Backdrop", "Banner", "Thumb"]}
    s.step("latest", "GET", "/Items/Latest", {"userId": user, "parentId": c["music"], "includeItemTypes": "Audio", "limit": 20,
                                              "fields": "PrimaryImageAspectRatio", **images})
    s.step("recently played", "GET", "/Items", {
        "userId": user, "parentId": c["music"], "includeItemTypes": "Audio", "sortBy": "DatePlayed",
        "sortOrder": "Descending", "limit": 10, "recursive": "true", "fields": ["PrimaryImageAspectRatio", "SortName"],
        "filters": "IsPlayed", **images})
    s.step("album", "GET", f"/Items/{c['album']}", {"userId": user})
    s.step("album songs", "GET", "/Items", {"userId": user, "parentId": c["album"], "sortBy": "IndexNumber",
                                            "sortOrder": "Ascending"})
    s.step("artist", "GET", f"/Items/{c['artist']}", {"userId": user})
    s.step("albums of an artist", "GET", "/Items", {
        "userId": user, "artistIds": c["artist"], "includeItemTypes": "MusicAlbum",
        "sortBy": ["ProductionYear", "SortName"], "sortOrder": ["Descending", "Ascending"], "recursive": "true"})
    s.step("item without a user", "GET", f"/Items/{c['song']}")


def fintunes(s, c):
    user, base = s.user, f"/Users/{s.user}/Items"
    options = {"SortBy": "AlbumArtist,SortName", "SortOrder": "Ascending", "IncludeItemTypes": "MusicAlbum",
               "Recursive": "true", "Fields": "PrimaryImageAspectRatio,SortName,BasicSyncInfo,DateCreated", **WEB_IMAGES}
    s.step("all albums", "GET", base, options)
    s.step("all songs", "GET", base, {**options, "IncludeItemTypes": "Audio", "Limit": 200})
    s.step("recent albums", "GET", base, {"IncludeItemTypes": "MusicAlbum", "Fields": "DateCreated", "Limit": 24,
                                          "SortOrder": "Descending", "SortBy": "DateCreated", "Recursive": "true"})
    s.step("album songs", "GET", base, {"ParentId": c["album"], "SortBy": "ParentIndexNumber,IndexNumber,SortName",
                                        "Fields": "MediaStreams"})
    s.step("similar albums", "GET", f"/Items/{c['album']}/Similar", {"userId": user, "limit": 12}, mode="shape")
    s.step("artists without a user id", "GET", "/Artists/AlbumArtists", {
        "SortBy": "SortName", "SortOrder": "Ascending", "Recursive": "true",
        "Fields": "PrimaryImageAspectRatio,SortName,BasicSyncInfo,DateCreated,Overview", **WEB_IMAGES})
    s.step("playlists", "GET", base, {**options, "IncludeItemTypes": "Playlist", "SortBy": "SortName",
                                      "Fields": "PrimaryImageAspectRatio,SortName,BasicSyncInfo,DateCreated,ChildCount"})


def symfonium(s, c):
    """Symfonium is closed source. It keeps its own copy of the library, so this pages through everything it stores."""
    user = s.user
    fields = "Genres,DateCreated,MediaSources,ParentId,Path,SortName,ProviderIds,Overview,Studios,People,Tags"
    for types in ("Audio", "MusicAlbum", "MusicArtist", "Playlist", "MusicGenre"):
        for start in (0, 200):
            s.step(f"sync {types} from {start}", "GET", "/Items", {
                "userId": user, "IncludeItemTypes": types, "Recursive": "true", "Fields": fields, "StartIndex": start,
                "Limit": 200, "EnableTotalRecordCount": "true", "SortBy": "DateCreated,SortName", "SortOrder": "Descending"})
    s.step("changed since", "GET", "/Items", {"userId": user, "IncludeItemTypes": "Audio", "Recursive": "true", "Limit": 50,
                                              "MinDateLastSaved": "2020-01-01T00:00:00Z", "SortBy": "SortName"})
    s.step("search hints", "GET", "/Search/Hints", {"userId": user, "searchTerm": "zzqxj", "limit": 10,
                                                    "includeItemTypes": "Audio"})


def search(s, c):
    user, term, base = s.user, c["search"], f"/users/{s.user}/items"
    s.step("Feishin albums", "GET", base, {
        "EnableTotalRecordCount": "true", "Fields": FEISHIN["album"], "ImageTypeLimit": 1, "IncludeItemTypes": "MusicAlbum",
        "Limit": 20, "Recursive": "true", "SearchTerm": term, "SortBy": "SortName", "SortOrder": "Ascending", "StartIndex": 0})
    s.step("Feishin artists", "GET", "/artists/albumArtists", {
        "EnableTotalRecordCount": "true", "Fields": FEISHIN["artist"], "ImageTypeLimit": 1, "IncludeArtists": "true",
        "Limit": 20, "Recursive": "true", "SearchTerm": term, "StartIndex": 0, "UserId": user})
    s.step("Feishin songs", "GET", base, {
        "EnableTotalRecordCount": "true", "Fields": FEISHIN["song"], "IncludeItemTypes": "Audio", "Limit": 20,
        "Recursive": "true", "SearchTerm": term, "SortBy": "Album,SortName", "SortOrder": "Ascending", "StartIndex": 0,
        "UserId": user})
    s.step("Finamp songs", "GET", base, {"IncludeItemTypes": "Audio", "ParentId": c["music"], "Recursive": "true",
                                         "SearchTerm": term, "Fields": FINAMP, "StartIndex": 0, "Limit": 30,
                                         "SortBy": "SortName", "SortOrder": "Ascending"})
    s.step("Finamp page two", "GET", base, {"IncludeItemTypes": "Audio", "Recursive": "true", "SearchTerm": term,
                                            "Fields": FINAMP, "StartIndex": 30, "Limit": 30})
    s.step("Finamp playlists", "GET", base, {"IncludeItemTypes": "Playlist", "Recursive": "true", "SearchTerm": term,
                                             "Fields": FINAMP, "Limit": 30})
    s.step("Fintunes everything", "GET", base, {
        "IncludeItemTypes": "Audio,MusicAlbum,Playlist", "SortBy": "SearchScore,Album,SortName", "SortOrder": "Ascending",
        "Recursive": "true", "Fields": "PrimaryImageAspectRatio,SortName,BasicSyncInfo,DateCreated,Overview",
        "SearchTerm": term, "Limit": 24, **WEB_IMAGES})
    web = {"userId": user, "searchTerm": term, "limit": 100, "recursive": "true", "enableTotalRecordCount": "false",
           "imageTypeLimit": 1, "fields": ["PrimaryImageAspectRatio", "CanDelete", "MediaSourceCount"]}
    for types in ("Audio", "MusicAlbum", "Playlist"):
        s.step(f"Jellyfin Web {types}", "GET", "/Items", {**web, "includeItemTypes": types})
    s.step("Jellyfin Web artists", "GET", "/Artists", {k: v for k, v in web.items() if k != "recursive"})
    s.step("Jellyfin Web films", "GET", "/Items", {**web, "includeItemTypes": "Movie"}, mode="status")
    s.step("hints", "GET", "/Search/Hints", {"userId": user, "searchTerm": term, "limit": 20})
    s.step("nothing found", "GET", base, {"IncludeItemTypes": "Audio", "Recursive": "true", "Limit": 10,
                                          "SearchTerm": "zzqxjvwk"})


def artwork(s, c):
    for name, item in (("song", c["song"]), ("album", c["album"]), ("artist", c["artist"])):
        path = f"/Items/{item}/Images/Primary"
        s.step(f"{name}, original", "GET", path, auth=False, mode="bytes")
        s.step(f"{name}, Feishin 300", "GET", path, {"quality": 96, "width": 300}, mode="bytes")
        s.step(f"{name}, Finamp", "GET", path, {"format": "jpg", "quality": 90, "MaxWidth": 200, "MaxHeight": 200}, mode="bytes")
        s.step(f"{name}, Fintunes", "GET", path, {"format": "jpeg"}, auth=False, mode="bytes")
        s.step(f"{name}, Jellyfin Web fill", "GET", path, {"fillHeight": 339, "fillWidth": 339, "quality": 96}, mode="bytes",
               headers={"Accept": "image/avif,image/webp,image/apng,image/*,*/*;q=0.8"})
        s.step(f"{name}, indexed", "GET", path + "/0", {"maxWidth": 100}, auth=False, mode="bytes")
    first = s.step("album HEAD", "HEAD", f"/Items/{c['album']}/Images/Primary", auth=False, mode="bytes")
    validators = {}
    if first.headers.get("etag"):
        validators["If-None-Match"] = first.headers["etag"]
    if first.headers.get("last-modified"):
        validators["If-Modified-Since"] = first.headers["last-modified"]
    if validators:
        s.step("unchanged album cover", "GET", f"/Items/{c['album']}/Images/Primary", headers=validators, auth=False,
               mode="status")
    s.step("missing cover type", "GET", f"/Items/{c['album']}/Images/Logo", auth=False, mode="status")
    s.step("unknown item", "GET", "/Items/00000000000000000000000000000001/Images/Primary", auth=False, mode="status")
    s.step("user picture", "GET", f"/Users/{s.user}/Images/Primary", {"format": "jpg"}, mode="status")
    s.step("artwork list", "GET", f"/Items/{c['album']}/Images")


def playback(s, c):
    key, song = {"ApiKey": s.token}, c["song"]
    s.step("Finamp file", "GET", f"/Items/{song}/File", key, auth=False, mode="bytes")
    s.step("Finamp file, first bytes", "GET", f"/Items/{song}/File", key, auth=False, mode="bytes", headers={"Range": "bytes=0-1"})
    s.step("Feishin download", "GET", f"/Items/{song}/Download", {"apiKey": s.token, "playSessionId": ""}, auth=False,
           mode="bytes")
    s.step("download with a header", "GET", f"/Items/{song}/Download", mode="bytes")
    s.step("download HEAD", "HEAD", f"/Items/{song}/Download", {"apiKey": s.token}, auth=False, mode="bytes")
    stream = f"/Audio/{song}/stream"
    s.step("static stream", "GET", stream, {"static": "true", **key}, auth=False, mode="bytes")
    s.step("static stream with a container", "GET", stream + ".flac", {"static": "true", **key}, auth=False, mode="bytes")
    s.step("static stream HEAD", "HEAD", stream, {"static": "true", **key}, auth=False, mode="bytes")
    for name, value in (("seek", "bytes=500000-"), ("window", "bytes=100000-199999"), ("suffix", "bytes=-5000"),
                        ("past the end", "bytes=99999999999-"), ("several", "bytes=0-9,20-29")):
        s.step(f"range, {name}", "GET", stream, {"static": "true", **key}, auth=False, mode="bytes", headers={"Range": value})
    s.step("stream without a sign-in", "GET", stream, {"static": "true"}, auth=False, mode="status")
    fintunes_url = {"TranscodingProtocol": "http", "TranscodingContainer": "aac", "AudioCodec": "aac",
                    "Container": "mp3,aac,m4a|aac,m4b|aac,flac,alac,m4a|alac,m4b|alac,wav,m4a,aiff,aif",
                    "audioBitRate": 320000, "UserId": s.user, "DeviceId": s.device}
    s.step("universal, plays the original", "GET", f"/Audio/{song}/universal", {**fintunes_url, **key}, auth=False,
           mode="bytes", headers={"Range": "bytes=0-65535"})
    s.step("universal HEAD", "HEAD", f"/Audio/{song}/universal", {**fintunes_url, **key}, auth=False, mode="status")
    s.step("universal, converted by Feishin", "GET", f"/audio/{song}/universal", {
        "userId": s.user, "deviceId": "", "audioCodec": "mp3", "apiKey": s.token, "playSessionId": f"feishin-{song}-{s.label}",
        "container": "mp3", "transcodingProtocol": "http", "transcodingContainer": "mp3", "maxStreamingBitrate": 128000},
        auth=False, mode="status", limit=200000)
    s.step("converted for a renderer", "GET", f"/Audio/{song}/stream.mp3", {
        "audioCodec": "mp3", "static": "false", "apiKey": s.token, "playSessionId": f"renderer-{song}-{s.label}",
        "audioBitRate": 128000, "startTimeTicks": 300000000}, auth=False, mode="status", limit=200000)
    hls = s.step("Finamp HLS list", "GET", f"/Audio/{song}/main.m3u8", {
        "ApiKey": s.token, "audioCodec": "aac", "playSessionId": f"finamp-{s.label}", "audioSampleRate": 44100,
        "segmentContainer": "mp4", "audioBitRate": 320000}, auth=False, mode="status")
    lines = [line for line in hls.body.decode("utf-8", "replace").splitlines() if line and not line.startswith("#")]
    if hls.status == 200 and lines:
        target = urllib.parse.urljoin(f"/Audio/{song}/main.m3u8", lines[0])
        s.step("Finamp HLS first part", "GET", target, auth=False, mode="status", limit=200000)
    s.step("universal over HLS", "GET", f"/Audio/{song}/universal", {
        "UserId": s.user, "DeviceId": s.device, "MaxStreamingBitrate": 128000, "Container": "opus", "ApiKey": s.token,
        "TranscodingContainer": "mp4", "TranscodingProtocol": "hls", "AudioCodec": "aac"}, auth=False, mode="status")
    s.step("speed test", "GET", "/Playback/BitrateTest", {"Size": 500000}, mode="status")
    s.step("unknown song", "GET", "/Items/00000000000000000000000000000001/File", key, auth=False, mode="status")
    report = {"ItemId": song, "MediaSourceId": song, "PlaySessionId": f"replay-{s.label}", "CanSeek": True, "IsPaused": False,
              "IsMuted": False, "PlayMethod": "DirectPlay", "RepeatMode": "RepeatNone", "PositionTicks": 0, "VolumeLevel": 100}
    s.step("play started", "POST", "/Sessions/Playing", body={**report, "NowPlayingQueue": [{"Id": song}]})
    s.step("play progress", "POST", "/Sessions/Playing/Progress", body={**report, "PositionTicks": 50000000,
                                                                       "EventName": "timeupdate"})
    s.step("play paused", "POST", "/Sessions/Playing/Progress", body={**report, "PositionTicks": 60000000, "IsPaused": True,
                                                                     "EventName": "pause"})
    live = next((row for row in s.items(s.call("GET", "/Sessions")) if row.get("DeviceId") == s.device), {})
    s.steps.append(Step("session shows the song", Reply(200, {}, json.dumps({
        "NowPlayingItem": live.get("NowPlayingItem"), "PlayState": live.get("PlayState")}).encode(), 0), "json", "GET /Sessions"))
    s.step("play ping", "POST", "/Sessions/Playing/Ping", {"playSessionId": f"replay-{s.label}"})
    s.step("play stopped", "POST", "/Sessions/Playing/Stopped", body={**report, "PositionTicks": 70000000})
    s.step("play report without an item", "POST", "/Sessions/Playing/Progress", body={"PositionTicks": 1})
    s.step("play report, Fintunes", "POST", "/Sessions/Playing", body={
        **report, "ShuffleMode": "Sorted", "PlaybackRate": 1, "PlayMethod": "transcode", "PlaybackStartTimeTicks": None})
    s.step("play stopped again", "POST", "/Sessions/Playing/Stopped", body={"ItemId": song, "PositionTicks": 0})
    s.call("DELETE", f"/UserPlayedItems/{song}", {"userId": s.user})


def user_data(s, c):
    user, song = s.user, c["song"]
    for name, item in (("song", song), ("album", c["album"]), ("artist", c["artist"])):
        s.step(f"favorite {name}", "POST", f"/Users/{user}/FavoriteItems/{item}", body={})
        s.step(f"{name} is a favorite", "GET", f"/Users/{user}/Items/{item}")
        s.step(f"unfavorite {name}", "DELETE", f"/Users/{user}/FavoriteItems/{item}")
    s.step("favorite, new route", "POST", f"/UserFavoriteItems/{song}", {"userId": user})
    s.step("favorites list", "GET", "/Items", {"userId": user, "isFavorite": "true", "recursive": "true",
                                               "includeItemTypes": "Audio"})
    s.step("unfavorite, new route", "DELETE", f"/UserFavoriteItems/{song}", {"userId": user})
    s.step("favorite without a body or user", "POST", f"/UserFavoriteItems/{song}")
    s.step("unfavorite without a user", "DELETE", f"/UserFavoriteItems/{song}")
    s.step("like", "POST", f"/UserItems/{song}/Rating", {"userId": user, "likes": "true"})
    s.step("like, older route", "POST", f"/Users/{user}/Items/{song}/Rating", {"likes": "false"})
    s.step("remove the rating", "DELETE", f"/UserItems/{song}/Rating", {"userId": user})
    s.step("rating by user data", "POST", f"/UserItems/{song}/UserData", {"userId": user}, body={"Rating": 8})
    s.step("user data", "GET", f"/UserItems/{song}/UserData", {"userId": user})
    s.step("clear rating by user data", "POST", f"/UserItems/{song}/UserData", {"userId": user},
           body={"Rating": 0, "Likes": None})
    s.step("mark played", "POST", f"/Users/{user}/PlayedItems/{song}", {"DatePlayed": "20260101000000"})
    s.step("mark unplayed", "DELETE", f"/Users/{user}/PlayedItems/{song}")
    s.step("mark played, new route", "POST", f"/UserPlayedItems/{song}", {"userId": user, "datePlayed": "2026-01-01T00:00:00Z"})
    s.step("mark unplayed, new route", "DELETE", f"/UserPlayedItems/{song}", {"userId": user})
    s.step("favorite an unknown item", "POST", "/UserFavoriteItems/00000000000000000000000000000001", mode="status")


def playlists(s, c):
    user, songs = s.user, c["songs"]
    name = "Replay list"
    listing = {"Fields": FEISHIN["playlist1"], "IncludeItemTypes": "Audio", "UserId": user}
    made = s.step("create, Feishin", "POST", "/playlists", body={"IsPublic": False, "MediaType": "Audio", "Name": name,
                                                                "UserId": user}).json or {}
    s.made["playlist"] = pid = made.get("Id")
    if not pid:
        return
    s.step("empty playlist", "GET", f"/playlists/{pid}/items", listing)
    s.step("add, Feishin", "POST", f"/playlists/{pid}/items", {"Ids": ",".join(songs[:4]), "UserId": user},
           headers={"Content-Type": "application/json"}, body=b"null")
    s.step("add without a body, Finamp", "POST", f"/Playlists/{pid}/Items", {"ids": songs[4], "userId": user})
    rows = s.items(s.step("songs", "GET", f"/playlists/{pid}/items", listing))
    entries = [row.get("PlaylistItemId") for row in rows]
    s.step("songs, Finamp", "GET", f"/Playlists/{pid}/Items", {"UserId": user, "IncludeItemTypes": "Audio", "Fields": FINAMP,
                                                               "Recursive": "true"})
    s.step("songs, Fintunes", "GET", f"/Playlists/{pid}/Items", {"SortBy": "IndexNumber,SortName", "UserId": user})
    s.step("songs, Streamyfin", "GET", "/Items", {"userId": user, "parentId": pid})
    s.step("songs, paged", "GET", f"/Playlists/{pid}/Items", {"userId": user, "startIndex": 1, "limit": 2})
    s.step("songs, Jellyfin Web", "GET", f"/Playlists/{pid}/Items", {
        "userId": user, "Fields": "ItemCounts,PrimaryImageAspectRatio,CanDelete,MediaSourceCount", **WEB_IMAGES})
    if len(entries) > 3:
        s.step("move the last song first", "POST", f"/playlists/{pid}/items/{entries[4]}/move/0")
        s.step("move the first song last", "POST", f"/playlists/{pid}/items/{entries[0]}/move/4")
        s.step("order after moving", "GET", f"/playlists/{pid}/items", listing)
        s.step("remove", "DELETE", f"/playlists/{pid}/items", {"EntryIds": ",".join(entries[1:3])})
        s.step("remove, lower case", "DELETE", f"/Playlists/{pid}/Items", {"entryIds": entries[3]})
        s.step("order after removing", "GET", f"/playlists/{pid}/items", listing)
    s.step("rename, Feishin", "POST", f"/playlists/{pid}", body={"IsPublic": False, "Name": name + " 2"})
    s.step("replace the songs, Feishin", "POST", f"/playlists/{pid}", body={"Ids": songs[5:8]})
    s.step("after replacing", "GET", f"/playlists/{pid}/items", listing)
    s.step("playlist", "GET", f"/users/{user}/items/{pid}", {"Fields": FEISHIN["playlist1"], "Ids": pid})
    s.step("playlist definition, Finamp", "GET", f"/Playlists/{pid}")
    s.step("may I edit", "GET", f"/Playlists/{pid}/Users/{user}")
    s.step("people", "GET", f"/Playlists/{pid}/Users")
    s.step("instant mix of a playlist", "GET", f"/Playlists/{pid}/InstantMix", {"userId": user, "limit": 10}, mode="shape")
    s.step("in the list", "GET", f"/users/{user}/items", {"IncludeItemTypes": "Playlist", "Recursive": "true",
                                                         "SearchTerm": name, "Fields": FEISHIN["playlist"]})
    s.step("favorite playlist", "POST", f"/Users/{user}/FavoriteItems/{pid}", body={})
    s.step("unfavorite playlist", "DELETE", f"/Users/{user}/FavoriteItems/{pid}")
    s.step("add an unknown song", "POST", f"/Playlists/{pid}/Items", {"ids": "00000000000000000000000000000001", "userId": user},
           mode="status")
    s.step("delete", "DELETE", f"/items/{pid}")
    s.step("gone", "GET", f"/users/{user}/items/{pid}", mode="status")
    made = s.step("create with songs, Finamp", "POST", "/Playlists", body={
        "Name": name + " 3", "Ids": songs[:3], "UserId": user, "MediaType": "Audio", "IsPublic": False}).json or {}
    s.made["playlist2"] = pid = made.get("Id")
    if pid:
        s.step("songs of the new playlist", "GET", f"/Playlists/{pid}/Items", {"UserId": user, "Fields": FINAMP})
        s.step("delete the new playlist", "DELETE", f"/Items/{pid}")
    made = s.step("create in the address", "POST", "/Playlists", {"name": name + " 4", "ids": songs[0], "userId": user,
                                                                  "mediaType": "Audio"}).json or {}
    s.made["playlist3"] = made.get("Id")
    if made.get("Id"):
        s.step("delete the address playlist", "DELETE", f"/Items/{made['Id']}")


def odds(s, c):
    """Forms that are easy to get wrong: base paths, letter case, compression, odd ids."""
    s.step("double slash", "GET", f"//Users/{s.user}/Views", mode="status")
    s.step("trailing slash", "GET", "/UserViews/", {"userId": s.user}, mode="status")
    s.step("emby prefix", "GET", "/emby/System/Info/Public", auth=False, mode="status")
    s.step("dashed song id", "GET", f"/Items/{uuid.UUID(c['song'])}", {"userId": s.user})
    s.step("dashed song file", "HEAD", f"/Items/{uuid.UUID(c['song'])}/File", {"ApiKey": s.token}, auth=False, mode="bytes")
    s.step("compressed answer", "GET", "/Items", {"userId": s.user, "includeItemTypes": "Audio", "recursive": "true",
                                                  "limit": 20}, headers={"Accept-Encoding": "gzip, deflate, br"}, mode="status")
    for profile in ("CamelCase", "PascalCase"):
        s.step(f"{profile} profile", "GET", f"/Items/{c['song']}", {"userId": s.user}, headers={
            "Accept": f'application/json; profile="{profile}"'})
    s.step("malformed id", "GET", "/Items/not-an-id", {"userId": s.user}, mode="status")
    s.step("unknown id", "GET", "/Items/00000000000000000000000000000001", {"userId": s.user}, mode="status")
    s.step("someone else's id", "GET", "/Items", {"userId": "00000000000000000000000000000001"}, mode="status")
    s.step("negative limit", "GET", "/Items", {"userId": s.user, "includeItemTypes": "Audio", "recursive": "true",
                                               "limit": -1}, mode="status")
    s.step("zero limit", "GET", "/Items", {"userId": s.user, "includeItemTypes": "Audio", "recursive": "true", "limit": 0})
    s.step("no types, recursive", "GET", "/Items", {"userId": s.user, "recursive": "true", "limit": 10, "parentId": c["album"]})
    s.step("media type filter", "GET", "/Items", {"userId": s.user, "recursive": "true", "limit": 10, "mediaTypes": "Audio",
                                                  "sortBy": "SortName"})
    s.step("without totals", "GET", "/Items", {"userId": s.user, "recursive": "true", "limit": 10, "sortBy": "SortName",
                                               "includeItemTypes": "Audio", "enableTotalRecordCount": "false"})
    s.step("without user data or images", "GET", "/Items", {
        "userId": s.user, "recursive": "true", "limit": 10, "includeItemTypes": "MusicAlbum", "sortBy": "SortName",
        "enableUserData": "false", "enableImages": "false"})
    s.step("artist by name", "GET", "/Artists/" + urllib.parse.quote(c["artist_name"], safe=""), {"userId": s.user})
    s.step("genre by name", "GET", "/MusicGenres/" + urllib.parse.quote(c["genre_name"] or "Pop", safe=""), {"userId": s.user})
    s.step("persons", "GET", "/Persons", mode="status")
    s.step("years", "GET", "/Years", {"userId": s.user, "limit": 10, "includeItemTypes": "Audio", "recursive": "true"},
           mode="status")
    for name, types in (("album artists' songs", "Audio"), ("folders", "Folder")):
        s.step(name, "GET", "/Items", {"userId": s.user, "recursive": "true", "limit": 5, "includeItemTypes": types,
                                       "sortBy": "AlbumArtist,Album,SortName"}, mode="json" if types == "Audio" else "status")


def websocket(s, c):
    """The first messages of the live socket, with the credential forms Finamp and Jellyfin Web use."""
    for name, path, headers in (
            ("ApiKey, Jellyfin Web", f"/socket?ApiKey={s.token}&deviceId={s.device}", {}),
            ("api_key, older apps", f"/socket?api_key={s.token}&deviceId={s.device}", {}),
            ("header, Finamp", "/socket", {"Authorization": s.authorization()}),
            ("no sign-in", "/socket", {})):
        s.steps.append(Step(f"socket with {name}", open_socket(s.base, path, headers), "json", "GET /socket"))


def open_socket(base, path, headers):
    url = urllib.parse.urlsplit(base)
    started = time.monotonic()
    try:
        raw = socket.create_connection((url.hostname, url.port or 80), 10)
        raw.settimeout(6)
        lines = [f"GET {url.path.rstrip('/')}{path} HTTP/1.1", f"Host: {url.netloc}", "Upgrade: websocket",
                 "Connection: Upgrade", "Sec-WebSocket-Version: 13",
                 "Sec-WebSocket-Key: " + base64.b64encode(os.urandom(16)).decode()]
        raw.sendall("\r\n".join(lines + [f"{k}: {v}" for k, v in headers.items()] + ["", ""]).encode())
        stream = raw.makefile("rb")
        status = int((stream.readline().split() or [0, 0])[1])
        while stream.readline() not in (b"\r\n", b""):
            pass
        messages = []
        if status == 101:
            for text in ('{"MessageType":"KeepAlive"}', '{"MessageType":"SessionsStart","Data":"0,1500"}'):
                mask, payload = os.urandom(4), text.encode()
                raw.sendall(bytes([0x81, 0x80 | len(payload)]) + mask +
                            bytes(byte ^ mask[i % 4] for i, byte in enumerate(payload)))
            try:
                while len(messages) < 6:
                    first = stream.read(2)
                    if len(first) < 2 or first[0] & 15 == 8:
                        break
                    size = first[1] & 127
                    if size == 126:
                        size = struct.unpack(">H", stream.read(2))[0]
                    elif size == 127:
                        size = struct.unpack(">Q", stream.read(8))[0]
                    content = stream.read(size)
                    if first[0] & 15 == 1:
                        messages.append(json.loads(content).get("MessageType"))
            except TimeoutError:
                pass
        raw.close()
        return Reply(status, {}, json.dumps(sorted(set(messages))).encode(), time.monotonic() - started)
    except (OSError, ValueError, IndexError) as error:
        return Reply(0, {}, b"", time.monotonic() - started, type(error).__name__)


FLOWS = {"public": public, "sign-in": sign_in_forms, "feishin": feishin, "finamp": finamp, "web": jellyfin_web,
         "streamyfin": streamyfin, "fintunes": fintunes, "symfonium": symfonium, "search": search, "artwork": artwork,
         "playback": playback, "user-data": user_data, "playlists": playlists, "odds": odds, "socket": websocket}


# ---- service songs ----------------------------------------------------------------------------------------------

def service_song(s, c, item_id):
    """Every step an app takes with one song that is not in the library. Returns (name, ok, note) rows."""
    out, user = [], s.user

    def check(name, reply, ok, note=""):
        out.append((name, bool(ok), f"HTTP {reply.status or reply.error} {reply.seconds:.2f}s {note}".strip()))

    native = s.call("GET", f"/Users/{user}/Items", {"ids": ",".join(c["songs"]), "Fields": FEISHIN["song"]})
    known = type_map(s.items(native))
    detail = s.call("GET", f"/Users/{user}/Items/{item_id}", {"Fields": FEISHIN["song"]})
    row = detail.json or {}
    wrong = [f"{key} is {kind(value)}, library has {'/'.join(sorted(known[key]))}" for key, value in row.items()
             if key in known and kind(value) not in known[key] and value is not None and known[key] != {"null"}]
    missing = [key for key, kinds in known.items() if key not in row and
               sum(key in other for other in s.items(native)) == len(s.items(native))]
    check("item", detail, detail.status == 200 and row.get("Id") == item_id, f"type={row.get('Type')}")
    check("item field types", detail, not wrong, "; ".join(wrong))
    check("fields every library song has", detail, not missing, "missing " + ", ".join(missing) if missing else "")
    current = s.call("GET", f"/Items/{item_id}", {"userId": user})
    check("item, new route", current, (current.json or {}).get("Id") == item_id)
    by_ids = s.call("GET", f"/Users/{user}/Items", {"ids": f"{c['song']},{item_id}", "Fields": FINAMP})
    check("items by id, mixed", by_ids, sorted(r["Id"] for r in s.items(by_ids)) == sorted([c["song"], item_id]),
          f"{len(s.items(by_ids))} of 2")
    for name, query in (("cover, Feishin", {"quality": 96, "width": 300}),
                        ("cover, Finamp", {"format": "jpg", "quality": 90, "MaxWidth": 200, "MaxHeight": 200})):
        image = s.call("GET", f"/Items/{item_id}/Images/Primary", query, auth=False)
        check(name, image, image.status == 200 and image.headers.get("content-type", "").startswith("image/"),
              f"{len(image.body)} bytes")
    if row.get("AlbumId"):
        image = s.call("GET", f"/Items/{row['AlbumId']}/Images/Primary", {"format": "jpeg"}, auth=False)
        check("album cover, Fintunes", image, image.status == 200, f"{len(image.body)} bytes")
        album = s.call("GET", f"/Users/{user}/Items/{row['AlbumId']}")
        check("its album", album, (album.json or {}).get("Type") == "MusicAlbum")
        songs = s.call("GET", f"/Users/{user}/Items", {"ParentId": row["AlbumId"], "Recursive": "true", "IncludeItemTypes": "Audio",
                                                       "SortBy": "ParentIndexNumber,IndexNumber,SortName"})
        check("its album's songs", songs, len(s.items(songs)) > 0, f"{len(s.items(songs))} songs")
    if row.get("ArtistItems"):
        artist = s.call("GET", f"/Users/{user}/Items/{row['ArtistItems'][0]['Id']}")
        check("its artist", artist, (artist.json or {}).get("Type") == "MusicArtist")
    lyrics = s.call("GET", f"/Audio/{item_id}/Lyrics")
    check("lyrics", lyrics, lyrics.status in (200, 404) and (lyrics.status == 404 or "Lyrics" in (lyrics.json or {})))
    for method in ("GET", "POST"):
        info = s.call(method, f"/Items/{item_id}/PlaybackInfo", {"userId": user},
                      body={"DeviceProfile": FINAMP_PROFILE} if method == "POST" else None)
        sources = (info.json or {}).get("MediaSources") or [{}]
        check(f"playback info by {method}", info, sources[0].get("Id") and (sources[0].get("SupportsDirectPlay") or
              sources[0].get("SupportsDirectStream") or sources[0].get("SupportsTranscoding")),
              f"container={sources[0].get('Container')}")
    key = {"ApiKey": s.token}
    for name, path, query, wanted in (
            ("Finamp file, first bytes", f"/Items/{item_id}/File", key, "bytes=0-1"),
            ("Feishin download", f"/Items/{item_id}/Download", {"apiKey": s.token, "playSessionId": ""}, None),
            ("static stream", f"/Audio/{item_id}/stream", {"static": "true", **key}, None),
            ("static stream, seek", f"/Audio/{item_id}/stream", {"static": "true", **key}, "bytes=500000-"),
            ("universal, Fintunes", f"/Audio/{item_id}/universal", {
                "TranscodingProtocol": "http", "TranscodingContainer": "aac", "AudioCodec": "aac",
                "Container": "mp3,aac,m4a|aac,flac,alac,m4a|alac,wav,m4a", "UserId": user, "DeviceId": s.device, **key}, None),
            ("universal, converted by Feishin", f"/audio/{item_id}/universal", {
                "userId": user, "deviceId": "", "audioCodec": "mp3", "apiKey": s.token, "playSessionId": f"feishin-{item_id}",
                "container": "mp3", "transcodingProtocol": "http", "transcodingContainer": "mp3",
                "maxStreamingBitrate": 128000}, None)):
        reply = s.call("GET", path, query, auth=False, headers={"Range": wanted} if wanted else None, limit=300000)
        check(name, reply, reply.status in (200, 206) and reply.headers.get("content-type", "").startswith("audio/") and
              len(reply.body) > 0, f"{reply.headers.get('content-type')} range={reply.headers.get('content-range')}")
    head = s.call("HEAD", f"/Audio/{item_id}/universal", {"Container": "flac,mp3", **key}, auth=False)
    check("universal HEAD", head, head.status == 200)
    hls = s.call("GET", f"/Audio/{item_id}/main.m3u8", {"audioCodec": "aac", "segmentContainer": "mp4", "audioSampleRate": 44100,
                                                         "audioBitRate": 320000, "playSessionId": "finamp", **key}, auth=False)
    check("Finamp HLS list", hls, hls.status == 200 and hls.body.startswith(b"#EXTM3U"))
    report = {"ItemId": item_id, "MediaSourceId": item_id, "PlaySessionId": "replay-service", "PositionTicks": 0, "CanSeek": True}
    for name, path in (("play started", "/Sessions/Playing"), ("play progress", "/Sessions/Playing/Progress"),
                       ("play stopped", "/Sessions/Playing/Stopped")):
        reply = s.call("POST", path, body=report)
        check(name, reply, reply.status == 204)
    mix = s.call("GET", f"/Items/{item_id}/InstantMix", {"userId": user, "limit": 10})
    check("instant mix", mix, len(s.items(mix)) > 0, f"{len(s.items(mix))} songs")
    similar = s.call("GET", f"/items/{item_id}/similar", {"UserId": user, "Limit": 10})
    check("similar songs", similar, similar.status == 200, f"{len(s.items(similar))} songs")
    heart = s.call("POST", f"/Users/{user}/FavoriteItems/{item_id}", body={})
    check("favorite", heart, (heart.json or {}).get("IsFavorite") is True)
    hearts = s.call("GET", f"/Users/{user}/Items", {"IsFavorite": "true", "Recursive": "true", "IncludeItemTypes": "Audio"})
    check("in the favorites", hearts, any(r["Id"] == item_id for r in s.items(hearts)))
    heart = s.call("DELETE", f"/Users/{user}/FavoriteItems/{item_id}")
    check("unfavorite", heart, (heart.json or {}).get("IsFavorite") is False)
    for name, method, path, query, body in (
            ("like", "POST", f"/UserItems/{item_id}/Rating", {"userId": user, "likes": "true"}, None),
            ("user data", "GET", f"/UserItems/{item_id}/UserData", {"userId": user}, None),
            ("mark played", "POST", f"/Users/{user}/PlayedItems/{item_id}", None, None),
            ("mark unplayed", "DELETE", f"/UserPlayedItems/{item_id}", {"userId": user}, None)):
        reply = s.call(method, path, query, body)
        check(name, reply, reply.status == 200 and isinstance(reply.json, dict))
    made = s.call("POST", "/Playlists", body={"Name": "Replay service list", "Ids": [c["song"], item_id], "UserId": user,
                                              "MediaType": "Audio"})
    pid = (made.json or {}).get("Id")
    check("playlist with a service song", made, pid)
    if pid:
        rows = s.items(s.call("GET", f"/Playlists/{pid}/Items", {"UserId": user}))
        check("both songs in it", made, [r["Id"] for r in rows] == [c["song"], item_id], f"{len(rows)} of 2")
        add = s.call("POST", f"/playlists/{pid}/items", {"Ids": f"{item_id},{c['songs'][1]}", "UserId": user})
        check("add it to a playlist", add, add.status == 204)
        rows = s.items(s.call("GET", f"/Playlists/{pid}/Items", {"UserId": user}))
        entries = [r.get("PlaylistItemId") for r in rows]
        check("entry ids for every row", add, rows and all(entries) and len(set(entries)) == len(entries), f"{len(rows)} rows")
        for row_ in [r for r in rows if r["Id"] == item_id][:1]:
            move = s.call("POST", f"/playlists/{pid}/items/{row_['PlaylistItemId']}/move/0")
            rows = s.items(s.call("GET", f"/Playlists/{pid}/Items", {"UserId": user}))
            check("move it first", move, move.status == 204 and rows and rows[0]["Id"] == item_id)
            gone = s.call("DELETE", f"/playlists/{pid}/items", {"EntryIds": rows[0].get("PlaylistItemId")})
            after = s.items(s.call("GET", f"/Playlists/{pid}/Items", {"UserId": user}))
            check("remove it", gone, gone.status == 204 and len(after) == len(rows) - 1, f"{len(rows)} -> {len(after)}")
        gone = s.call("DELETE", f"/Items/{pid}")
        check("delete the playlist", gone, gone.status == 204)
    return out


# ---- running ----------------------------------------------------------------------------------------------------

def main():
    options = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    options.add_argument("--only", default="", help="comma-separated flows: " + ", ".join([*FLOWS, "service"]))
    options.add_argument("--json", help="also write the findings to this file")
    options.add_argument("--verbose", action="store_true", help="also list matching requests")
    chosen = options.parse_args()
    try:
        direct_base, proxied_base = os.environ["JELLYFIN_BASE"].rstrip("/"), os.environ["ALLSTARR_BASE"].rstrip("/")
        name, password = os.environ["JELLYFIN_USER"], os.environ["JELLYFIN_PASS"]
    except KeyError as missing:
        raise SystemExit(f"{missing.args[0]} is not set; see the notes at the top of this file")
    run = hashlib.sha256(os.urandom(8)).hexdigest()[:8]

    def side(base, label, app):
        result = Side(base, label, app, f"replay-{run}-{label}-{re.sub(r'[^a-z]', '', app.lower())}")
        sign_in(result, name, password)
        return result

    reader = side(direct_base, "direct", "Seed")
    context = seed(reader)
    context.update(name_in=name, password=password, silent=context["songs"][-1])
    context["artist_name"] = reader.call("GET", f"/Items/{context['artist']}", {"userId": reader.user}).json["Name"]
    context["search"] = os.environ.get("REPLAY_SEARCH") or max(
        re.findall(r"\w+", f'{context["name"]} {context["artist_name"]}'), key=len)
    genre = reader.call("GET", f"/Items/{context['genre']}", {"userId": reader.user}).json if context["genre"] else None
    context["genre_name"] = (genre or {}).get("Name")
    wanted = [flow for flow in chosen.only.split(",") if flow] or [*FLOWS, "service"]
    unknown = [flow for flow in wanted if flow not in FLOWS and flow != "service"]
    if unknown:
        raise SystemExit("unknown flow: " + ", ".join(unknown))
    findings, failed, total = [], 0, 0
    for flow in (item for item in wanted if item != "service"):
        one, two = side(direct_base, "direct", flow), side(proxied_base, "proxied", flow)
        for each in (one, two):
            FLOWS[flow](each, context)
        print(f"== {flow}: {len(two.steps)} requests")
        if len(one.steps) != len(two.steps):
            print(f"  DIFF  {len(one.steps)} steps directly, {len(two.steps)} through Allstarr; compared by name")
        others = {step.name: step for step in two.steps}
        for step in one.steps:
            total += 1
            other = others.get(step.name)
            if other is None:
                notes, added = ["never reached through Allstarr"], []
            else:
                notes, added = compare(step, other, one, two)
            times = f"{step.reply.seconds:.2f}s -> {other.reply.seconds:.2f}s" if other else ""
            if notes:
                failed += 1
                print(f"  DIFF  {step.name}  [{step.request}] {times}")
                for note in notes[:14]:
                    print(f"          {note}")
            elif chosen.verbose:
                print(f"  same  {step.name}  HTTP {step.reply.status} {times}")
            if added and chosen.verbose:
                print(f"          {len(added)} service rows added")
            findings.append({"flow": flow, "step": step.name, "request": step.request, "status": step.reply.status,
                             "notes": notes, "added": len(added), "direct": round(step.reply.seconds, 3),
                             "proxied": round(other.reply.seconds, 3) if other else None})
    if "service" in wanted:
        app = side(proxied_base, "proxied", "service")
        item = os.environ.get("REPLAY_ITEM_ID")
        if not item:
            found = app.items(app.call("GET", f"/Users/{app.user}/Items", {
                "SearchTerm": context["search"], "IncludeItemTypes": "Audio", "Recursive": "true", "Limit": 50}))
            item = next((row["Id"] for row in found if SERVICE_ID.match(row["Id"])), None)
        if not item:
            print("== service: no service song found; add a music source or set REPLAY_ITEM_ID")
        else:
            rows = service_song(app, context, item)
            print(f"== service: {len(rows)} checks")
            for label, ok, note in rows:
                total += 1
                failed += not ok
                if not ok or chosen.verbose:
                    print(f"  {'ok  ' if ok else 'FAIL'}  {label}  {note}")
                findings.append({"flow": "service", "step": label, "notes": [] if ok else [note], "ok": ok})
    if chosen.json:
        with open(chosen.json, "w", encoding="utf-8") as target:
            json.dump(findings, target, indent=1)
    print(f"{total - failed} of {total} match")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
