#!/usr/bin/env python3
"""Bounded, redacted live qualification for Navidrome/OpenSubsonic endpoints."""

from __future__ import annotations

import argparse
import getpass
import hashlib
import json
import os
import secrets
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ET
from collections.abc import Iterable, Mapping, Sequence
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import BinaryIO

MAX_BODY_BYTES = 65_536
# Lists get more room than audio and pictures: an artist with every album and single from the services is over 100 KB.
MAX_LIST_BYTES = 1_048_576
STREAM_SAMPLES = 5
CONCURRENT_STREAM_SAMPLES = 3
API_VERSION = "1.16.1"
STATEFUL_CONFIRMATION = "create-and-delete-throwaway-playlist"


class SmokeError(RuntimeError):
    pass


def utc_now() -> str:
    return (
        datetime.now(timezone.utc)
        .replace(microsecond=0)
        .isoformat()
        .replace("+00:00", "Z")
    )


def normalize_base_url(value: str) -> str:
    parsed = urllib.parse.urlsplit(value.strip())
    if parsed.scheme not in {"http", "https"} or not parsed.netloc:
        raise SmokeError("SUBSONIC_BASE_URL must be an absolute HTTP(S) URL")
    if parsed.username or parsed.password or parsed.query or parsed.fragment:
        raise SmokeError(
            "Subsonic base URLs cannot contain credentials, queries, or fragments"
        )
    return urllib.parse.urlunsplit(
        (parsed.scheme, parsed.netloc, parsed.path.rstrip("/"), "", "")
    )


def read_bounded(stream: BinaryIO, limit: int = MAX_BODY_BYTES) -> bytes:
    body = stream.read(limit + 1)
    if len(body) > limit:
        raise SmokeError(f"response exceeded the {limit}-byte qualification limit")
    return body


def read_early_close(stream: BinaryIO) -> bytes:
    return stream.read(1)


@dataclass(frozen=True)
class Response:
    status: int
    content_type: str
    content_range: str | None
    etag: str | None
    body: bytes
    elapsed_ms: float


@dataclass(frozen=True)
class Envelope:
    status: str
    error_code: int | None

    @property
    def succeeded(self) -> bool:
        return self.status == "ok"


def json_root(body: bytes) -> Mapping[str, object]:
    value = json.loads(body)
    root = value.get("subsonic-response") if isinstance(value, dict) else None
    if not isinstance(root, dict):
        raise SmokeError("response did not contain a Subsonic envelope")
    return root


def envelope(body: bytes, content_type: str = "") -> Envelope:
    if "xml" in content_type.lower() or body.lstrip().startswith(b"<"):
        root = ET.fromstring(body)
        error = next(
            (item for item in root if item.tag.rsplit("}", 1)[-1] == "error"), None
        )
        code = error.attrib.get("code") if error is not None else None
        return Envelope(
            root.attrib.get("status", ""),
            int(code) if code and code.isdigit() else None,
        )
    root = json_root(body)
    error = root.get("error")
    code = error.get("code") if isinstance(error, dict) else None
    return Envelope(
        str(root.get("status", "")), int(code) if isinstance(code, int) else None
    )


def nested_lists(value: object, *keys: str) -> Iterable[Mapping[str, object]]:
    current: list[object] = [value]
    for key in keys:
        following: list[object] = []
        for item in current:
            child = item.get(key) if isinstance(item, dict) else None
            if isinstance(child, list):
                following.extend(child)
            elif child is not None:
                following.append(child)
        current = following
    return (item for item in current if isinstance(item, dict))


def first_id(items: Iterable[Mapping[str, object]]) -> str | None:
    for item in items:
        value = item.get("id")
        if isinstance(value, str) and 0 < len(value) <= 1_000:
            return value
    return None


def public_shape(value: object) -> object:
    if isinstance(value, dict):
        return {key: public_shape(child) for key, child in sorted(value.items())}
    if isinstance(value, list):
        return [public_shape(value[0])] if value else []
    if value is None:
        return None
    return type(value).__name__


def response_item_ids(
    root: Mapping[str, object], container: str, field: str
) -> set[str]:
    parent = root.get(container)
    if not isinstance(parent, dict):
        return set()
    return {
        str(item["id"])
        for item in nested_lists(parent, field)
        if isinstance(item.get("id"), str)
    }


def compatible_variable_response(
    name: str, direct: Mapping[str, object], other: Mapping[str, object]
) -> bool:
    if name in {"artist", "album"}:
        field = "album" if name == "artist" else "song"
        direct_parent = direct.get(name)
        other_parent = other.get(name)
        direct_ids = response_item_ids(direct, name, field)
        return (
            isinstance(direct_parent, dict)
            and isinstance(other_parent, dict)
            and direct_parent.get("id") == other_parent.get("id")
            and bool(direct_ids)
            and direct_ids <= response_item_ids(other, name, field)
        )
    if name == "search3":
        direct_ids = {
            kind: response_item_ids(direct, "searchResult3", kind)
            for kind in ("artist", "album", "song")
        }
        return any(direct_ids.values()) and all(
            ids <= response_item_ids(other, "searchResult3", kind)
            for kind, ids in direct_ids.items()
        )
    if name == "lyrics":
        # OpenSubsonic makes "offset" optional; Allstarr's own lyrics state it, and Navidrome leaves a zero out.
        def without_offset(root: Mapping[str, object]) -> dict[str, object]:
            listed = root.get("lyricsList")
            if not isinstance(listed, dict):
                return dict(root)
            entries = [
                {key: value for key, value in entry.items() if key != "offset"}
                for entry in nested_lists(root, "lyricsList", "structuredLyrics")
            ]
            return {**root, "lyricsList": {**listed, "structuredLyrics": entries}}

        return public_shape(without_offset(direct)) == public_shape(without_offset(other))
    if name == "similar":
        return bool(response_item_ids(direct, "similarSongs2", "song")) and bool(
            response_item_ids(other, "similarSongs2", "song")
        )
    raise ValueError(f"unsupported variable response: {name}")


def playlist_matches(
    root: Mapping[str, object], playlist_id: str, allowed_names: set[str]
) -> bool:
    playlist = root.get("playlist")
    return (
        isinstance(playlist, dict)
        and playlist.get("id") == playlist_id
        and playlist.get("name") in allowed_names
    )


def stateful_steps() -> tuple[str, ...]:
    return (
        "create",
        "add",
        "reread",
        "rename",
        "reorder",
        "empty",
        "delete-exact-id",
        "verify-delete",
    )


class SubsonicClient:
    def __init__(
        self,
        base_url: str,
        username: str,
        password: str,
        client_name: str,
        timeout: float,
    ):
        self.base_url = normalize_base_url(base_url)
        self.username = username
        self.password = password
        self.client_name = client_name
        self.timeout = timeout

    def _auth(self, mode: str) -> list[tuple[str, str]]:
        if mode == "missing":
            return []
        if mode == "invalid":
            return [("u", "allstarr-invalid-smoke"), ("p", "allstarr-invalid-smoke")]
        if mode == "password":
            return [("u", self.username), ("p", self.password)]
        if mode == "token":
            salt = secrets.token_hex(8)
            token = hashlib.md5(
                (self.password + salt).encode(), usedforsecurity=False
            ).hexdigest()
            return [("u", self.username), ("t", token), ("s", salt)]
        raise ValueError(f"unsupported authentication mode: {mode}")

    def call(
        self,
        method: str,
        params: Sequence[tuple[str, object]] = (),
        *,
        http_method: str = "GET",
        response_format: str | None = "json",
        view_suffix: bool = False,
        auth: str = "token",
        headers: Mapping[str, str] | None = None,
        early_close: bool = False,
    ) -> Response:
        suffix = ".view" if view_suffix else ""
        url = f"{self.base_url}/rest/{method}{suffix}"
        values: list[tuple[str, object]] = [
            ("v", API_VERSION),
            ("c", self.client_name),
            *self._auth(auth),
            *params,
        ]
        if response_format:
            values.append(("f", response_format))
        encoded = urllib.parse.urlencode(values, doseq=True).encode()
        request_headers = {"User-Agent": f"{self.client_name}/1", **(headers or {})}
        if http_method == "POST":
            request_headers["Content-Type"] = "application/x-www-form-urlencoded"
            request = urllib.request.Request(
                url, data=encoded, headers=request_headers, method="POST"
            )
        else:
            request = urllib.request.Request(
                f"{url}?{encoded.decode()}", headers=request_headers, method=http_method
            )

        started = time.monotonic()
        try:
            response = urllib.request.urlopen(request, timeout=self.timeout)
        except urllib.error.HTTPError as error:
            response = error
        try:
            limit = MAX_LIST_BYTES if response_format else MAX_BODY_BYTES
            body = (
                read_early_close(response)
                if early_close
                else read_bounded(response, limit)
            )
            return Response(
                response.status,
                response.headers.get_content_type(),
                response.headers.get("Content-Range"),
                response.headers.get("ETag"),
                body,
                (time.monotonic() - started) * 1_000,
            )
        finally:
            response.close()


class Results:
    def __init__(
        self, run_id: str, started_at: str, client_name: str, artifact_dir: Path
    ):
        self.run_id = run_id
        self.started_at = started_at
        self.client_name = client_name
        self.artifact_dir = artifact_dir
        self.checks = 0
        self.failures = 0
        self.records: list[dict[str, object]] = []
        self.blockers: list[str] = []

    def check_envelope(
        self, label: str, response: Response, expected_success: bool = True
    ) -> Mapping[str, object] | None:
        self.checks += 1
        try:
            observed = envelope(response.body, response.content_type)
            passed = observed.succeeded == expected_success
            root = json_root(response.body) if "json" in response.content_type else None
            detail = f"envelope={observed.status} error={observed.error_code}"
        except (SmokeError, ValueError, json.JSONDecodeError, ET.ParseError) as error:
            observed = None
            root = None
            passed = False
            detail = f"parse={type(error).__name__}"
        self._record(label, response, passed, detail)
        return root

    def check_http(
        self, label: str, response: Response, expected_statuses: set[int]
    ) -> bool:
        self.checks += 1
        passed = (
            response.status in expected_statuses
            and 0 < len(response.body) <= MAX_BODY_BYTES
        )
        detail = (
            f"range={'yes' if response.content_range else 'no'} "
            f"etag={'yes' if response.etag else 'no'} "
            f"sha256={hashlib.sha256(response.body).hexdigest()[:12]}"
        )
        self._record(label, response, passed, detail)
        return passed

    def check_early_close(self, label: str, response: Response) -> None:
        self.checks += 1
        passed = response.status in {200, 206} and len(response.body) == 1
        self._record(label, response, passed, "early-close=yes retained-bytes=1")

    def check_value(self, label: str, passed: bool) -> None:
        self.checks += 1
        if not passed:
            self.failures += 1
        print(f"{'PASS' if passed else 'FAIL'} {label}")
        self.records.append({"label": label, "passed": passed})

    def blocked(self, reason: str) -> None:
        self.blockers.append(reason)
        print(f"BLOCKED {reason}")

    def _record(
        self, label: str, response: Response, passed: bool, detail: str
    ) -> None:
        if not passed:
            self.failures += 1
        print(
            f"{'PASS' if passed else 'FAIL'} {label} http={response.status} "
            f"bytes={len(response.body)} ms={response.elapsed_ms:.1f} {detail}"
        )
        self.records.append(
            {
                "label": label,
                "passed": passed,
                "httpStatus": response.status,
                "bytes": len(response.body),
                "elapsedMilliseconds": round(response.elapsed_ms, 1),
                "contentType": response.content_type,
                "hasContentRange": bool(response.content_range),
                "hasEtag": bool(response.etag),
            }
        )

    def write(self) -> None:
        self.artifact_dir.mkdir(mode=0o700, parents=True, exist_ok=True)
        report = {
            "runId": self.run_id,
            "startedAt": self.started_at,
            "endedAt": utc_now(),
            "client": self.client_name,
            "maximumBodyBytes": MAX_BODY_BYTES,
            "checks": self.checks,
            "failures": self.failures,
            "blockers": self.blockers,
            "results": self.records,
        }
        (self.artifact_dir / "report.json").write_text(
            json.dumps(report, indent=2) + "\n"
        )


def require_root(
    results: Results, label: str, response: Response
) -> Mapping[str, object]:
    root = results.check_envelope(label, response)
    if root is None or root.get("status") != "ok":
        raise SmokeError(f"{label} did not return a successful JSON envelope")
    return root


def media_ids(
    client: SubsonicClient,
    results: Results,
) -> tuple[str, str, list[str], dict[str, Mapping[str, object]]]:
    catalog = require_root(
        results,
        "direct bounded getAlbumList2",
        client.call("getAlbumList2", [("type", "newest"), ("size", 10)]),
    )
    for candidate in nested_lists(catalog, "albumList2", "album"):
        album_id = candidate.get("id")
        artist_id = candidate.get("artistId")
        if not isinstance(album_id, str) or not isinstance(artist_id, str):
            continue
        album = require_root(
            results,
            "direct candidate getAlbum",
            client.call("getAlbum", [("id", album_id)]),
        )
        song_ids = [
            value
            for value in (
                first_id([item]) for item in nested_lists(album, "album", "song")
            )
            if value
        ]
        if len(song_ids) < 2:
            continue
        artist = require_root(
            results,
            "direct getArtist",
            client.call("getArtist", [("id", artist_id)]),
        )
        song = require_root(
            results,
            "direct getSong",
            client.call("getSong", [("id", song_ids[0])]),
        )
        return (
            artist_id,
            album_id,
            song_ids[:2],
            {"artist": artist, "album": album, "song": song},
        )
    raise SmokeError("no bounded album candidate had two songs for qualification")


def inventory(client: SubsonicClient, results: Results) -> None:
    results.check_envelope(
        "password GET JSON ping", client.call("ping", auth="password")
    )
    results.check_envelope(
        "token POST JSON ping.view",
        client.call("ping", http_method="POST", view_suffix=True, auth="token"),
    )
    results.check_envelope(
        "password POST XML ping.view",
        client.call(
            "ping",
            http_method="POST",
            response_format="xml",
            view_suffix=True,
            auth="password",
        ),
    )
    results.check_envelope(
        "invalid authentication",
        client.call("ping", auth="invalid"),
        expected_success=False,
    )
    results.check_envelope(
        "missing authentication",
        client.call("ping", http_method="POST", response_format="xml", auth="missing"),
        expected_success=False,
    )
    results.check_envelope("getLicense", client.call("getLicense"))
    results.check_envelope(
        "getOpenSubsonicExtensions POST XML",
        client.call(
            "getOpenSubsonicExtensions", http_method="POST", response_format="xml"
        ),
    )
    results.check_envelope("getMusicFolders", client.call("getMusicFolders"))
    results.check_envelope(
        "getAlbumList2 POST",
        client.call(
            "getAlbumList2", [("type", "newest"), ("size", 5)], http_method="POST"
        ),
    )
    results.check_envelope(
        "search3 independent windows",
        client.call(
            "search3",
            [
                ("query", "a"),
                ("artistCount", 3),
                ("artistOffset", 0),
                ("albumCount", 4),
                ("albumOffset", 1),
                ("songCount", 5),
                ("songOffset", 2),
            ],
        ),
    )
    playlists = require_root(results, "getPlaylists JSON", client.call("getPlaylists"))
    playlist_container = playlists.get("playlists")
    results.check_value(
        "getPlaylists container accepts an empty list",
        isinstance(playlist_container, dict)
        and (
            "playlist" not in playlist_container
            or isinstance(playlist_container["playlist"], list)
        ),
    )
    results.check_envelope(
        "getPlaylists POST XML",
        client.call("getPlaylists", http_method="POST", response_format="xml"),
    )


def details(
    client: SubsonicClient,
    results: Results,
    artist_id: str,
    album_id: str,
    song_ids: list[str],
    song_root: Mapping[str, object],
    prefix: str,
) -> dict[str, Mapping[str, object]]:
    selected_song = next(nested_lists(song_root, "song"), {})
    title = (
        selected_song.get("title")
        if isinstance(selected_song.get("title"), str)
        else "a"
    )
    artist_name = (
        selected_song.get("artist")
        if isinstance(selected_song.get("artist"), str)
        else "a"
    )
    cover_id = (
        selected_song.get("coverArt")
        if isinstance(selected_song.get("coverArt"), str)
        else album_id
    )

    search = require_root(
        results,
        f"{prefix} dynamic search3",
        client.call(
            "search3",
            [("query", title), ("artistCount", 5), ("albumCount", 5), ("songCount", 5)],
        ),
    )
    similar = require_root(
        results,
        f"{prefix} getSimilarSongs2",
        client.call("getSimilarSongs2", [("id", song_ids[0]), ("count", 5)]),
    )
    top = require_root(
        results,
        f"{prefix} getTopSongs",
        client.call("getTopSongs", [("artist", artist_name), ("count", 5)]),
    )
    lyrics = require_root(
        results,
        f"{prefix} getLyricsBySongId",
        client.call("getLyricsBySongId", [("id", song_ids[0])]),
    )
    cover = client.call(
        "getCoverArt", [("id", cover_id), ("size", 256)], response_format=None
    )
    results.check_http(f"{prefix} bounded getCoverArt", cover, {200})
    stream_request = dict(
        method="stream",
        params=[("id", song_ids[0])],
        response_format=None,
        headers={"Range": "bytes=0-65535"},
    )
    stream_samples = []
    for sample in range(STREAM_SAMPLES):
        response = client.call(**stream_request)
        stream_samples.append(response)
        results.check_http(
            f"{prefix} bounded stream {'cold' if sample == 0 else f'warm {sample}'}",
            response,
            {200, 206},
        )
    with ThreadPoolExecutor(max_workers=CONCURRENT_STREAM_SAMPLES) as pool:
        concurrent = [
            pool.submit(client.call, **stream_request)
            for _ in range(CONCURRENT_STREAM_SAMPLES)
        ]
        concurrent_samples = [future.result() for future in concurrent]
        for sample, response in enumerate(concurrent_samples, start=1):
            results.check_http(
                f"{prefix} bounded stream concurrent {sample}",
                response,
                {200, 206},
            )
    baseline = stream_samples[0].body
    results.check_value(
        f"{prefix} sequential stream body parity",
        all(response.body == baseline for response in stream_samples),
    )
    results.check_value(
        f"{prefix} concurrent stream body parity",
        all(response.body == baseline for response in concurrent_samples),
    )
    results.check_early_close(
        f"{prefix} bounded stream cancellation",
        client.call(**stream_request, early_close=True),
    )
    results.check_envelope(
        f"{prefix} post-cancellation ping",
        client.call("ping"),
    )
    return {
        "search3": search,
        "similar": similar,
        "top": top,
        "lyrics": lyrics,
        "stream": {
            "status": stream_samples[0].status,
            "content_range": stream_samples[0].content_range,
            "bytes": len(baseline),
            "sha256": hashlib.sha256(baseline).hexdigest(),
        },
    }


def exact_details(
    client: SubsonicClient,
    results: Results,
    artist_id: str,
    album_id: str,
    song_id: str,
    prefix: str,
) -> dict[str, Mapping[str, object]]:
    return {
        "artist": require_root(
            results,
            f"{prefix} getArtist",
            client.call("getArtist", [("id", artist_id)]),
        ),
        "album": require_root(
            results, f"{prefix} getAlbum", client.call("getAlbum", [("id", album_id)])
        ),
        "song": require_root(
            results, f"{prefix} getSong", client.call("getSong", [("id", song_id)])
        ),
    }


def compare_read_only(
    direct: dict[str, Mapping[str, object]],
    other: dict[str, Mapping[str, object]],
    results: Results,
) -> None:
    for name in sorted(direct.keys() & other.keys()):
        compatible = (
            compatible_variable_response(name, direct[name], other[name])
            if name in {"album", "artist", "lyrics", "search3", "similar"}
            else direct[name] == other[name]
            if name == "stream"
            else public_shape(direct[name]) == public_shape(other[name])
        )
        results.check_value(
            f"Allstarr {name} response {'parity' if name == 'stream' else 'shape'}",
            compatible,
        )


def run_stateful(client: SubsonicClient, results: Results, song_ids: list[str]) -> None:
    if len(song_ids) < 2:
        raise SmokeError(
            "stateful qualification requires two dynamically selected local songs"
        )
    print(f"DRY-RUN stateful steps={','.join(stateful_steps())}")
    run_name = f"allstarr-smoke-{results.run_id}"
    renamed = f"{run_name}-renamed"
    allowed_names = {run_name, renamed}
    playlist_id: str | None = None

    def playlist_root(label: str) -> Mapping[str, object]:
        assert playlist_id is not None
        return require_root(
            results, label, client.call("getPlaylist", [("id", playlist_id)])
        )

    def exact_song_ids(root: Mapping[str, object]) -> list[str]:
        return [
            str(item["id"])
            for item in nested_lists(root, "playlist", "entry")
            if isinstance(item.get("id"), str)
        ]

    try:
        created = require_root(
            results,
            "create exact throwaway playlist",
            client.call(
                "createPlaylist",
                [("name", run_name), ("songId", song_ids[0])],
                http_method="POST",
            ),
        )
        playlist_id = first_id(nested_lists(created, "playlist"))
        if not playlist_id or not playlist_matches(created, playlist_id, {run_name}):
            raise SmokeError(
                "createPlaylist did not return the exact throwaway playlist"
            )

        results.check_envelope(
            "add selected song",
            client.call(
                "updatePlaylist",
                [("playlistId", playlist_id), ("songIdToAdd", song_ids[1])],
                http_method="POST",
            ),
        )
        results.check_value(
            "reread added order",
            exact_song_ids(playlist_root("reread added playlist")) == song_ids,
        )
        results.check_envelope(
            "rename exact throwaway playlist",
            client.call(
                "updatePlaylist",
                [("playlistId", playlist_id), ("name", renamed)],
                http_method="POST",
            ),
        )
        results.check_value(
            "reread renamed identity",
            playlist_matches(
                playlist_root("reread renamed playlist"), playlist_id, {renamed}
            ),
        )
        results.check_envelope(
            "reorder selected songs",
            client.call(
                "updatePlaylist",
                [
                    ("playlistId", playlist_id),
                    ("songIndexToRemove", 0),
                    ("songIdToAdd", song_ids[0]),
                ],
                http_method="POST",
            ),
        )
        results.check_value(
            "reread reordered songs",
            exact_song_ids(playlist_root("reread reordered playlist"))
            == [song_ids[1], song_ids[0]],
        )
        results.check_envelope(
            "empty exact throwaway playlist",
            client.call(
                "updatePlaylist",
                [
                    ("playlistId", playlist_id),
                    ("songIndexToRemove", 1),
                    ("songIndexToRemove", 0),
                ],
                http_method="POST",
            ),
        )
        results.check_value(
            "reread empty playlist",
            exact_song_ids(playlist_root("reread empty playlist")) == [],
        )
        if not playlist_matches(
            playlist_root("verify before exact delete"), playlist_id, allowed_names
        ):
            raise SmokeError(
                "refusing to delete a playlist whose exact ID and name no longer match"
            )
        results.check_envelope(
            "delete exact throwaway playlist",
            client.call("deletePlaylist", [("id", playlist_id)], http_method="POST"),
        )
        deleted = client.call("getPlaylist", [("id", playlist_id)])
        absent = not envelope(deleted.body, deleted.content_type).succeeded
        results.check_value("verify exact throwaway playlist deleted", absent)
        if not absent:
            raise SmokeError(
                "deletePlaylist returned success but the exact playlist still exists"
            )
        playlist_id = None
    finally:
        if playlist_id:
            try:
                current = json_root(
                    client.call("getPlaylist", [("id", playlist_id)]).body
                )
                if playlist_matches(current, playlist_id, allowed_names):
                    cleanup = client.call(
                        "deletePlaylist", [("id", playlist_id)], http_method="POST"
                    )
                    if envelope(cleanup.body, cleanup.content_type).succeeded:
                        deleted = client.call("getPlaylist", [("id", playlist_id)])
                        if envelope(deleted.body, deleted.content_type).succeeded:
                            print(
                                "CLEANUP-BLOCKED exact playlist still exists after delete",
                                file=sys.stderr,
                            )
                        else:
                            print("PASS cleanup exact throwaway playlist")
                    else:
                        print(
                            "CLEANUP-BLOCKED exact playlist delete returned a failed envelope",
                            file=sys.stderr,
                        )
                else:
                    print(
                        "CLEANUP-BLOCKED exact playlist ID/name verification failed",
                        file=sys.stderr,
                    )
            except (
                SmokeError,
                ValueError,
                OSError,
                json.JSONDecodeError,
                ET.ParseError,
            ) as error:
                print(f"CLEANUP-BLOCKED {type(error).__name__}", file=sys.stderr)


def credentials() -> tuple[str, str]:
    username = (
        os.environ.get("SUBSONIC_USERNAME") or input("Subsonic username: ").strip()
    )
    password = os.environ.get("SUBSONIC_PASSWORD") or getpass.getpass(
        "Subsonic password: "
    )
    if not username or not password:
        raise SmokeError("a Subsonic username and password are required")
    return username, password


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--stateful",
        action="store_true",
        help="create and delete one exact throwaway playlist",
    )
    args = parser.parse_args()

    base_url = os.environ.get("SUBSONIC_BASE_URL")
    if not base_url:
        raise SmokeError("set SUBSONIC_BASE_URL; the script has no live-server default")
    username, password = credentials()
    timeout = float(os.environ.get("SUBSONIC_TIMEOUT_SECONDS", "20"))
    if not 0 < timeout <= 120:
        raise SmokeError("SUBSONIC_TIMEOUT_SECONDS must be between 0 and 120")
    if (
        args.stateful
        and os.environ.get("SUBSONIC_STATEFUL_CONFIRM") != STATEFUL_CONFIRMATION
    ):
        raise SmokeError(
            f"--stateful requires SUBSONIC_STATEFUL_CONFIRM={STATEFUL_CONFIRMATION}"
        )

    started_at = utc_now()
    run_id = (
        started_at.replace("-", "").replace(":", "").replace("T", "-").removesuffix("Z")
    )
    client_name = f"AllstarrSubsonicSmoke-{run_id}"
    artifact_value = os.environ.get("SUBSONIC_ARTIFACT_DIR")
    artifact_dir = (
        Path(artifact_value)
        if artifact_value
        else Path(tempfile.mkdtemp(prefix=f"allstarr-subsonic-{run_id}-"))
    )
    results = Results(run_id, started_at, client_name, artifact_dir)
    direct = SubsonicClient(base_url, username, password, client_name, timeout)
    print(
        f"live-subsonic-start={started_at} run-id={run_id} client={client_name} "
        f"max-body-bytes={MAX_BODY_BYTES} stateful={int(args.stateful)}"
    )

    try:
        inventory(direct, results)
        artist_id, album_id, song_ids, direct_details = media_ids(direct, results)
        direct_details.update(
            details(
                direct,
                results,
                artist_id,
                album_id,
                song_ids,
                direct_details["song"],
                "direct",
            )
        )
        results.blocked(
            "star/unstar/scrobble mutations are not part of read-only qualification"
        )
        print(
            "PASS dynamically selected local artist/album/song without recording identifiers"
        )

        allstarr_url = os.environ.get("ALLSTARR_SUBSONIC_BASE_URL")
        if allstarr_url:
            allstarr = SubsonicClient(
                allstarr_url, username, password, client_name, timeout
            )
            results.check_envelope(
                "Allstarr password authentication", allstarr.call("ping")
            )
            results.check_envelope(
                "Allstarr token authentication", allstarr.call("ping", auth="token")
            )
            direct_playlists = require_root(
                results, "direct playlist comparison", direct.call("getPlaylists")
            )
            allstarr_playlists = require_root(
                results, "Allstarr playlist comparison", allstarr.call("getPlaylists")
            )
            results.check_value(
                "Allstarr playlist response shape",
                public_shape(direct_playlists) == public_shape(allstarr_playlists),
            )
            allstarr_details = exact_details(
                allstarr, results, artist_id, album_id, song_ids[0], "Allstarr"
            )
            allstarr_details.update(
                details(
                    allstarr,
                    results,
                    artist_id,
                    album_id,
                    song_ids,
                    allstarr_details["song"],
                    "Allstarr",
                )
            )
            compare_read_only(direct_details, allstarr_details, results)
        else:
            results.blocked(
                "Allstarr comparison requires ALLSTARR_SUBSONIC_BASE_URL and a dedicated instance"
            )

        if args.stateful:
            run_stateful(direct, results, song_ids)
        else:
            results.blocked(
                f"playlist writes require --stateful and SUBSONIC_STATEFUL_CONFIRM={STATEFUL_CONFIRMATION}"
            )
    finally:
        results.write()
        ended_at = utc_now()
        print(f"log-correlation since={started_at} user-agent={client_name}/1")
        print(
            f"live-subsonic-end={ended_at} checks={results.checks} failures={results.failures} "
            f"report={artifact_dir / 'report.json'}"
        )
    return 0 if results.failures == 0 else 1


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except (SmokeError, ValueError, urllib.error.URLError) as error:
        print(f"ERROR {type(error).__name__}: {error}", file=sys.stderr)
        raise SystemExit(2)
