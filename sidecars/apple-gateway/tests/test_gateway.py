from __future__ import annotations

import asyncio
import json
import os
import stat
import sys
from dataclasses import replace
from pathlib import Path
from types import SimpleNamespace
from typing import Any
from unittest.mock import AsyncMock

import httpx
import pytest
from fastapi.testclient import TestClient
from fastapi.responses import StreamingResponse

from apple_gateway.app import (
    API_VERSION,
    FLAC_GUIDANCE_PREFIX,
    _cache_key,
    create_app,
)
from apple_gateway.config import Settings
from apple_gateway.security import media_account
from apple_gateway.runner import AudioCeiling, BoundedProcessRunner, ProcessFailure
from apple_gateway.wrapper import WrapperClient, WrapperResponse


ACCOUNT_HEADERS = {
    "Music-User-Token": "fixture-account-token",
    "X-Apple-Storefront": "us",
    "X-Allstarr-Account-Context": "a" * 64,
}
ACCOUNT = media_account(*ACCOUNT_HEADERS.values())


class FakeWrapper:
    def __init__(self, logged_in: bool = True):
        self.logged_in = logged_in
        self.login_payload: tuple[str, str] | None = None

    async def close(self) -> None:
        return None

    async def health(self) -> WrapperResponse:
        return WrapperResponse(200, {"status": "ok", "version": "0.0.2"})

    async def me(self) -> WrapperResponse:
        return WrapperResponse(200, {"auth": {"state": "authenticated" if self.logged_in else "logged_out"}})

    async def login(self, username: str, password: str) -> WrapperResponse:
        self.login_payload = (username, password)
        return WrapperResponse(202, {"auth": {"state": "awaiting_2fa"}})

    async def login_2fa(self, code: str) -> WrapperResponse:
        return WrapperResponse(200, {"auth": {"state": "authenticated"}})


class FakeRunner:
    def __init__(self):
        self.calls: list[tuple[str, str]] = []
        self.transcodes: list[str] = []
        self.tokens: list[str] = []

    async def download(self, url: str, quality: str, output: Path, temporary: Path, *, media_user_token: str, **_) -> list[Path]:
        self.calls.append((url, quality))
        self.tokens.append(media_user_token)
        output.mkdir(parents=True, exist_ok=False)
        temporary.mkdir(parents=True, exist_ok=False)
        artifact = output / "fixture.m4a"
        artifact.write_bytes(b"source")
        lyrics = output / "fixture.lrc"
        lyrics.write_text("[00:01.00]Fixture lyrics\n", encoding="utf-8")
        return [artifact, lyrics]

    async def download_lyrics(self, url: str, output: Path, temporary: Path, *, media_user_token: str, **_) -> list[Path]:
        self.calls.append((url, "lyrics"))
        self.tokens.append(media_user_token)
        output.mkdir(parents=True, exist_ok=False)
        temporary.mkdir(parents=True, exist_ok=False)
        lyrics = output / "fixture.lrc"
        lyrics.write_text("[00:01.00]Fixture lyrics\n", encoding="utf-8")
        return [lyrics]

    async def to_flac(self, source: Path, target: Path) -> Path:
        self.transcodes.append("file")
        target.write_bytes(b"fLaCfixture")
        return target.resolve()

    async def audio_codec(self, source: Path):
        return "alac"

    async def exceeds_ceiling(self, source: Path, ceiling):
        self.ceiling_checked = ceiling
        return getattr(self, "over_ceiling", False)

    async def seekable_flac(self, source: Path, target: Path, ceiling=None):
        self.applied_ceiling = ceiling
        return await self.to_flac(source, target)

    async def audio_duration(self, source: Path):
        return 2.5

    async def validate_audio(self, source: Path):
        pass

    async def stream_flac(self, source: Path):
        self.transcodes.append("stream")
        yield b"fLaC"
        yield b"fixture"


@pytest.fixture
def settings(tmp_path: Path) -> Settings:
    return Settings(
        wrapper_url="http://wrapper-v2",
        wrapper_decrypt_host="wrapper-v2",
        wrapper_decrypt_port=18080,
        data_root=tmp_path,
        cookies_path=None,
        storefront="us",
        gamdl_path=sys.executable,
        ffmpeg_path=sys.executable,
        subprocess_timeout_seconds=2,
        wrapper_timeout_seconds=2,
        max_concurrency=1,
        max_process_output_bytes=64,
    )


@pytest.fixture
def client(settings: Settings) -> tuple[TestClient, FakeWrapper, FakeRunner]:
    wrapper = FakeWrapper()
    runner = FakeRunner()
    app = create_app(settings, wrapper, runner)
    with TestClient(app, headers=ACCOUNT_HEADERS) as test_client:
        yield test_client, wrapper, runner


def test_a_start_removes_unfinished_downloads_and_keeps_finished_songs(settings):
    left = [settings.data_root / name for name in ("artifacts/a/output/song.m4a", "temporary/audio-b/source", "prepared/c.audio.flac.d.partial")]
    kept = [settings.data_root / name for name in ("prepared/c.audio.flac", "lyrics/c.lrc")]
    for path in [*left, *kept]:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(b"fixture")

    with TestClient(create_app(settings, FakeWrapper(), FakeRunner())):
        assert not any(path.exists() for path in left)
        assert all(path.exists() for path in kept)
        assert (settings.data_root / "temporary").is_dir()

        # A helper starting while songs are being downloaded leaves them alone.
        busy = settings.data_root / "temporary" / "audio-busy"
        busy.mkdir()
        settings.prepare()
        assert busy.is_dir()


def test_capabilities_are_versioned_and_truthful(client):
    response = client[0].get("/api/capabilities")
    assert response.status_code == 200
    assert response.json()["sidecarApiVersion"] == API_VERSION
    ids = {item["id"] for item in response.json()["capabilities"]}
    assert {
        "download-audio-song",
        "synced-lyrics-artifact",
    } <= ids
    assert not any(item.startswith("metadata-") for item in ids)


def test_health_reports_wrapper_and_authentication(client):
    payload = client[0].get("/api/health").json()
    assert payload["wrapper_healthy"] is True
    assert payload["logged_in"] is True
    assert payload["versions"]["wrapper"] == "0.0.2"


def test_login_and_2fa_preserve_pending_status_without_returning_secrets(client):
    response = client[0].post("/api/login", json={"username": "user@example.test", "password": "private"})
    assert response.status_code == 202
    assert "private" not in response.text
    assert client[1].login_payload == ("user@example.test", "private")
    assert client[0].post("/api/login/2fa", json={"code": "123456"}).status_code == 200


@pytest.mark.parametrize("path", [
    "/api/search?q=fixture", "/api/song/101", "/api/album/301", "/api/artist/201",
    "/api/artist/201/albums", "/api/artist/201/tracks", "/api/jobs/download/fixture",
])
def test_catalog_and_job_routes_are_removed(client, path):
    assert client[0].get(path).status_code == 404
    assert client[2].calls == []


def test_job_creation_route_is_removed(client):
    response = client[0].post("/api/jobs/download", json={
        "url": "https://music.apple.com/us/song/101", "quality": "alac",
    })
    assert response.status_code == 404
    assert client[2].calls == []


def test_song_download_uses_safe_id_quality_mapping_and_flac_contract(client):
    response = client[0].get("/api/download/101", params={"quality": "alac-16-44"})
    assert response.status_code == 200
    assert response.headers["content-type"].startswith("audio/flac")
    assert response.content == b"fLaCfixture"
    assert client[2].calls == [("https://music.apple.com/us/song/101", "alac")]
    assert client[2].transcodes == ["file"]
    streamed = client[0].get("/api/stream/102", params={"quality": "aac-320"})
    assert streamed.status_code == 200
    assert streamed.headers["content-type"].startswith("audio/flac")
    assert streamed.content == FLAC_GUIDANCE_PREFIX + b"fLaCfixture"
    assert client[2].transcodes == ["file", "stream"]
    assert client[2].calls[-1] == ("https://music.apple.com/us/song/102", "aac")
    assert client[0].get("/api/download/not-an-id").status_code == 400


def test_song_stream_head_reports_only_known_facts_without_preparing_media(client):
    response = client[0].head("/api/stream/102", params={"quality": "aac-96"})

    assert response.status_code == 200
    assert response.headers["content-type"].startswith("audio/flac")
    assert "content-length" not in response.headers
    assert "accept-ranges" not in response.headers
    assert client[2].calls == []
    assert client[2].transcodes == []
    assert client[0].head("/api/stream/not-an-id").status_code == 400
    assert client[0].head("/api/stream/102", params={"quality": "made-up"}).status_code == 400


@pytest.mark.asyncio
async def test_song_stream_prepares_configured_quality_after_immediate_prelude(settings: Settings):
    runner = FakeRunner()
    app = create_app(settings, FakeWrapper(), runner)
    route = next(
        route
        for route in app.routes
        if getattr(route, "path", None) == "/api/stream/{song_id}"
    )

    response = await route.endpoint("102", "alac-16-44", ACCOUNT)

    assert isinstance(response, StreamingResponse)
    assert response.headers["cache-control"] == "no-store"
    assert response.headers["x-accel-buffering"] == "no"
    assert runner.calls == []
    assert b"".join(
        [chunk async for chunk in response.body_iterator]
    ) == FLAC_GUIDANCE_PREFIX + b"fLaCfixture"
    assert runner.calls[-1][1] == "alac"


def test_stream_returns_immediate_prelude_without_waiting_for_duration_probe(client):
    response = client[0].get("/api/stream/102")
    assert "x-allstarr-duration-seconds" not in response.headers
    assert response.content == FLAC_GUIDANCE_PREFIX + b"fLaCfixture"


@pytest.mark.asyncio
async def test_song_stream_sends_prelude_then_waits_for_preparation_and_sends_actual_flac(settings: Settings):
    class BlockingRunner(FakeRunner):
        def __init__(self):
            super().__init__()
            self.started = asyncio.Event()
            self.release = asyncio.Event()

        async def download(
            self, url: str, quality: str, output: Path, temporary: Path, *, media_user_token: str, **_
        ) -> list[Path]:
            self.started.set()
            await self.release.wait()
            return await super().download(url, quality, output, temporary, media_user_token=media_user_token)

    runner = BlockingRunner()
    app = create_app(settings, FakeWrapper(), runner)
    route = next(
        route
        for route in app.routes
        if getattr(route, "path", None) == "/api/stream/{song_id}"
    )
    response = await asyncio.wait_for(route.endpoint("102", "aac-320", ACCOUNT), timeout=0.5)
    assert await anext(response.body_iterator) == FLAC_GUIDANCE_PREFIX
    preparation = asyncio.create_task(anext(response.body_iterator))
    await asyncio.wait_for(runner.started.wait(), timeout=0.5)
    assert not preparation.done()
    runner.release.set()
    assert "x-allstarr-duration-seconds" not in response.headers
    assert await asyncio.wait_for(preparation, timeout=0.5) == b"fLaC"
    await response.body_iterator.aclose()


def test_song_stream_falls_back_to_web_aac_when_lossless_is_unavailable(settings):
    class FallbackRunner(FakeRunner):
        async def download(self, url: str, quality: str, output: Path, temporary: Path, *, media_user_token: str, **_) -> list[Path]:
            self.calls.append((url, quality))
            if quality == "alac":
                raise ProcessFailure("artifact_missing")
            output.mkdir(parents=True, exist_ok=False)
            temporary.mkdir(parents=True, exist_ok=False)
            artifact = output / "fixture.m4a"
            artifact.write_bytes(b"source")
            return [artifact]

    runner = FallbackRunner()
    app = create_app(settings, FakeWrapper(), runner)
    with TestClient(app, headers=ACCOUNT_HEADERS) as test_client:
        response = test_client.get("/api/stream/102", params={"quality": "alac-16-44"})

    assert response.status_code == 200
    assert [quality for _, quality in runner.calls] == ["alac", "aac-web"]


def test_song_stream_reuses_prepared_source(settings):
    runner = FakeRunner()
    app = create_app(settings, FakeWrapper(), runner)
    with TestClient(app, headers=ACCOUNT_HEADERS) as test_client:
        first = test_client.get("/api/stream/102", params={"quality": "aac-320"})
        second = test_client.get("/api/stream/102", params={"quality": "aac-320"})

    assert first.status_code == 200
    assert second.status_code == 200
    assert len(runner.calls) == 1


@pytest.mark.asyncio
async def test_simultaneous_song_streams_share_preparation(settings):
    class BlockingRunner(FakeRunner):
        async def download(self, url: str, quality: str, output: Path, temporary: Path, *, media_user_token: str, **_) -> list[Path]:
            await asyncio.sleep(0.01)
            return await super().download(url, quality, output, temporary, media_user_token=media_user_token)

    runner = BlockingRunner()
    app = create_app(settings, FakeWrapper(), runner)
    route = next(route for route in app.routes if getattr(route, "path", None) == "/api/stream/{song_id}")
    responses = await asyncio.gather(
        route.endpoint("102", "aac-320", ACCOUNT),
        route.endpoint("102", "aac-320", ACCOUNT),
    )
    prefixes = await asyncio.gather(*(anext(response.body_iterator) for response in responses))
    assert prefixes == [FLAC_GUIDANCE_PREFIX, FLAC_GUIDANCE_PREFIX]
    await asyncio.gather(*(anext(response.body_iterator) for response in responses))

    assert len(runner.calls) == 1


def test_song_lyrics_use_gamdl_artifact_and_cache(client):
    response = client[0].get("/api/lyrics/103")
    assert response.status_code == 200
    assert response.headers["X-Lyrics-Timing"] == "line"
    assert response.json() == {
        "source": "GAMDL",
        "format": "LineTimed",
        "content": "[00:01.00]Fixture lyrics\n",
    }
    calls = len(client[2].calls)
    assert client[0].get("/api/lyrics/103").status_code == 200
    assert len(client[2].calls) == calls
    assert client[2].calls == [("https://music.apple.com/us/song/103", "lyrics")]


def test_song_lyrics_return_ttml_without_flattening(client):
    ttml = "<tt><body><p begin='1'><span begin='1' end='2'>Synthetic</span></p></body></tt>"

    async def lyrics(song_id, **kwargs):
        return ttml

    client[2].lyrics = lyrics
    response = client[0].get("/api/lyrics/104")
    assert response.status_code == 200
    assert response.json()["format"] == "TTML"
    assert response.json()["content"] == ttml
    assert response.headers["X-Lyrics-Timing"] == "word"


@pytest.mark.parametrize("timing", ["word", "line"])
def test_song_lyrics_upgrade_legacy_cache_once_and_reuse_result(client, settings, timing):
    word_ttml = (Path(__file__).parent / "fixtures" / "word-lyrics.ttml").read_text()
    line_ttml = "<tt><body><p begin='1' end='3'>Sample sunshine</p></body></tt>"
    legacy = settings.data_root / "lyrics" / f"{_cache_key(ACCOUNT, '104', 'aac-he')}-ttml.lrc"
    legacy.parent.mkdir(parents=True, exist_ok=True)
    legacy.write_text(line_ttml)
    calls = []

    async def lyrics(song_id, **kwargs):
        calls.append((song_id, kwargs))
        return word_ttml if timing == "word" else line_ttml

    client[2].lyrics = lyrics
    for _ in range(2):
        response = client[0].get("/api/lyrics/104")
        assert response.status_code == 200
        assert response.headers["X-Lyrics-Timing"] == timing
        assert response.json()["content"] == (word_ttml if timing == "word" else line_ttml)
    assert calls == [("104", {"media_user_token": ACCOUNT.token, "storefront": "us"})]
    assert legacy.read_text() == line_ttml
    with TestClient(create_app(settings, FakeWrapper(), FakeRunner()), headers=ACCOUNT_HEADERS) as restarted:
        response = restarted.get("/api/lyrics/104")
        assert response.json()["content"] == (word_ttml if timing == "word" else line_ttml)
        assert response.headers["X-Lyrics-Timing"] == timing


@pytest.mark.asyncio
@pytest.mark.parametrize("syllable", ["present", "missing", "404", "empty"])
async def test_song_lyrics_syllable_result_and_fallback_headers(settings, syllable):
    from apple_gateway.worker import prepare_lyrics

    word_ttml = (Path(__file__).parent / "fixtures" / "word-lyrics.ttml").read_text()
    line_ttml = "<tt><body><p begin='1' end='3'>Sample sunshine</p></body></tt>"
    requests = []

    async def send(request):
        requests.append(request)
        return httpx.Response(404 if syllable == "404" else 200, json={"data": [] if syllable == "missing" else [
            {"attributes": {"ttml": word_ttml if syllable == "present" else ""}}]})

    async with httpx.AsyncClient(transport=httpx.MockTransport(send)) as upstream:
        apple = SimpleNamespace(client=upstream, language="en-US", get_song=AsyncMock(return_value={"data": [{
            "relationships": {"lyrics": {"data": [{"attributes": {"ttml": line_ttml}}]}}
        }]}))

        class Sessions:
            async def prepare(self, token, storefront, operation):
                return await operation(SimpleNamespace(base=SimpleNamespace(apple_music_api=apple)))

        async def lyrics(song_id, *, media_user_token, storefront):
            return await prepare_lyrics(Sessions(), {"song_id": song_id, "token": media_user_token, "storefront": storefront})

        runner = FakeRunner()
        runner.lyrics = lyrics
        app = create_app(settings, FakeWrapper(), runner)
        async with httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url="http://fixture", headers=ACCOUNT_HEADERS) as http:
            response = await http.get("/api/lyrics/104")
        assert response.status_code == 200
        assert response.headers["X-Lyrics-Timing"] == ("word" if syllable == "present" else "line")
        assert response.json()["content"] == (word_ttml if syllable == "present" else line_ttml)
        assert len(requests) == 1


@pytest.mark.asyncio
async def test_song_lyrics_coalesce_word_upgrade(settings):
    runner = FakeRunner()
    started, release = asyncio.Event(), asyncio.Event()
    calls = []
    ttml = (Path(__file__).parent / "fixtures" / "word-lyrics.ttml").read_text()

    async def lyrics(song_id, **kwargs):
        calls.append(song_id)
        started.set()
        await release.wait()
        return ttml

    runner.lyrics = lyrics
    app = create_app(settings, FakeWrapper(), runner)
    async with httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url="http://fixture", headers=ACCOUNT_HEADERS) as http:
        first = asyncio.create_task(http.get("/api/lyrics/104"))
        await started.wait()
        second = asyncio.create_task(http.get("/api/lyrics/104"))
        await asyncio.sleep(0)
        release.set()
        responses = await asyncio.gather(first, second)
    assert calls == ["104"]
    assert all(response.status_code == 200 and response.headers["X-Lyrics-Timing"] == "word" for response in responses)


@pytest.mark.asyncio
async def test_gamdl_command_targets_separate_wrapper_decrypt_socket(settings: Settings, tmp_path: Path):
    class CapturingRunner(BoundedProcessRunner):
        def __init__(self, configured: Settings):
            super().__init__(configured)
            self.argv: list[str] = []

        async def execute(self, argv: list[str], cwd: Path):
            from apple_gateway.runner import ProcessResult
            self.argv = argv
            (tmp_path / "output" / "fixture.m4a").parent.mkdir(parents=True, exist_ok=True)
            (tmp_path / "output" / "fixture.m4a").write_bytes(b"fixture")
            return ProcessResult(0, "", "")

    runner = CapturingRunner(settings)
    await runner.download(
        "https://music.apple.com/us/song/101",
        "alac",
        tmp_path / "output",
        tmp_path / "temporary",
        media_user_token="fixture-account-token",
    )
    host_index = runner.argv.index("--wrapper-decrypt-host")
    port_index = runner.argv.index("--wrapper-decrypt-port")
    assert runner.argv[host_index + 1] == "wrapper-v2"
    assert runner.argv[port_index + 1] == "18080"


@pytest.mark.asyncio
async def test_preparation_log_contains_only_known_numeric_phases(settings, tmp_path, caplog):
    from apple_gateway.runner import ProcessResult

    class TimedRunner(BoundedProcessRunner):
        async def execute(self, argv, cwd):
            (tmp_path / "output" / "fixture.m4a").write_bytes(b"complete")
            return ProcessResult(0, json.dumps({
                "elapsed_ms": 120,
                "phases": [
                    {"phase": "artwork", "started_ms": 20, "elapsed_ms": 80,
                        "url": "https://private.invalid", "token": "private-value"},
                    {"phase": "private-phase", "started_ms": 0, "elapsed_ms": 5},
                    {"phase": [], "started_ms": 0, "elapsed_ms": 5},
                    {"phase": "download", "started_ms": 0, "elapsed_ms": float("nan")},
                ],
                "private": "private-value",
            }), "private-stderr")

    with caplog.at_level("INFO"):
        await TimedRunner(settings).download(
            "https://music.apple.com/us/song/101", "alac", tmp_path / "output", tmp_path / "temporary",
            media_user_token="fixture-account-token",
        )
    assert "Song preparation" in caplog.text
    assert '"phase": "artwork"' in caplog.text
    assert '"elapsed_ms": 80' in caplog.text
    assert "private" not in caplog.text
    assert "fixture-account-token" not in caplog.text
    assert "NaN" not in caplog.text


@pytest.mark.asyncio
async def test_process_runner_caps_output_and_times_out(settings: Settings, tmp_path: Path):
    runner = BoundedProcessRunner(settings)
    result = await runner.execute([sys.executable, "-c", "print('x' * 1000)"], tmp_path)
    assert len(result.stdout.encode()) == settings.max_process_output_bytes

    timeout_settings = replace(settings, subprocess_timeout_seconds=0.05)
    timeout_runner = BoundedProcessRunner(timeout_settings)
    with pytest.raises(ProcessFailure, match="process_timeout"):
        await timeout_runner.execute([sys.executable, "-c", "import time; time.sleep(2)"], tmp_path)


@pytest.mark.asyncio
async def test_process_runner_streams_exact_flac_stdout(settings: Settings, tmp_path: Path):
    producer = tmp_path / "fake-ffmpeg"
    producer.write_text(
        "#!/usr/bin/env python3\n"
        "import sys, time\n"
        "sys.stdout.buffer.write(b'fLaC')\n"
        "sys.stdout.buffer.flush()\n"
        "time.sleep(0.01)\n"
        "sys.stdout.buffer.write(b'fixture')\n",
        encoding="utf-8",
    )
    producer.chmod(0o750)
    source = tmp_path / "source.m4a"
    source.write_bytes(b"encrypted-source-fixture")
    runner = BoundedProcessRunner(replace(settings, ffmpeg_path=str(producer)))

    chunks = [chunk async for chunk in runner.stream_flac(source, chunk_size=4)]

    assert b"".join(chunks) == b"fLaCfixture"


@pytest.mark.asyncio
async def test_process_runner_leaves_piped_flac_duration_to_core(
    settings: Settings, tmp_path: Path
):
    packed = (48_000 << 44) | (1 << 41) | (15 << 36)
    header = b"fLaC\x00\x00\x00\x22" + b"\x00" * 10 + packed.to_bytes(8, "big")
    producer = tmp_path / "fake-ffmpeg"
    producer.write_text(
        "#!/usr/bin/env python3\n"
        f"import sys; sys.stdout.buffer.write({(header + b'unchanged-frames')!r})\n",
        encoding="utf-8",
    )
    producer.chmod(0o750)
    probe = tmp_path / "ffprobe"
    probe.write_text(
        "#!/usr/bin/env python3\n"
        "print('{\"streams\":[{}],\"format\":{\"duration\":\"2.5\"}}')\n",
        encoding="utf-8",
    )
    probe.chmod(0o750)
    source = tmp_path / "source.m4a"
    source.write_bytes(b"source")
    runner = BoundedProcessRunner(replace(settings, ffmpeg_path=str(producer)))

    output = b"".join([chunk async for chunk in runner.stream_flac(source)])

    assert await runner.audio_duration(source) == 2.5
    assert output == header + b"unchanged-frames"



@pytest.mark.asyncio
async def test_process_runner_relays_existing_flac_without_reencoding(settings: Settings, tmp_path: Path):
    source = tmp_path / "source.flac"
    source.write_bytes(b"fLaCready")
    runner = BoundedProcessRunner(settings)

    chunks = [chunk async for chunk in runner.stream_flac(source, chunk_size=3)]

    assert b"".join(chunks) == b"fLaCready"


@pytest.mark.asyncio
async def test_wrapper_client_rejects_redirects_and_redacts_nested_tokens():
    async def handler(request: httpx.Request) -> httpx.Response:
        if request.url.path == "/redirect":
            return httpx.Response(302, headers={"location": "https://evil.example"})
        return httpx.Response(200, json={"auth": {"state": "authenticated", "token": "secret"}})

    http_client = httpx.AsyncClient(base_url="http://wrapper/", transport=httpx.MockTransport(handler), follow_redirects=False)
    wrapper = WrapperClient("http://wrapper", 2, http_client)
    assert (await wrapper.request("GET", "redirect")).payload["error"] == "wrapper_redirect_rejected"
    payload = (await wrapper.me()).payload
    assert payload == {"auth": {"state": "authenticated"}}
    await http_client.aclose()


@pytest.mark.parametrize("method", ["GET", "HEAD"])
@pytest.mark.parametrize("kind", ["stream", "download", "lyrics", "audio"])
@pytest.mark.parametrize("failure", ["missing", "token", "storefront", "scope", "duplicate"])
def test_media_requires_valid_selected_account_before_any_work(settings, method, kind, failure):
    headers = ACCOUNT_HEADERS.copy()
    if failure == "missing":
        headers.pop("Music-User-Token")
    elif failure == "token":
        headers["Music-User-Token"] = "fixture;other=value"
    elif failure == "storefront":
        headers["X-Apple-Storefront"] = "US"
    elif failure == "scope":
        headers["X-Allstarr-Account-Context"] = "../private"
    else:
        headers = list(headers.items()) + [("Music-User-Token", "second-fixture-token")]
    runner = FakeRunner()
    with TestClient(create_app(settings, FakeWrapper(), runner)) as test_client:
        response = test_client.request(method, f"/api/{kind}/101", headers=headers)
    assert response.status_code == 401
    if method == "GET":
        assert response.json() == {"detail": "account_context_required"}
        assert "fixture;" not in response.text
        assert "second-fixture" not in response.text
    assert runner.calls == []
    assert runner.transcodes == []


@pytest.mark.parametrize("kind,original_container", [
    ("download", False), ("stream", False), ("lyrics", False), ("audio", False), ("audio", True),
])
def test_media_cache_separates_account_revision_storefront_and_quality(settings, kind, original_container):
    runner = FakeRunner()
    variants = [
        (ACCOUNT_HEADERS, "aac"),
        ({**ACCOUNT_HEADERS, "Music-User-Token": "second-account-token", "X-Allstarr-Account-Context": "b" * 64}, "aac"),
        ({**ACCOUNT_HEADERS, "X-Allstarr-Account-Context": "c" * 64}, "aac"),
        ({**ACCOUNT_HEADERS, "X-Apple-Storefront": "gb"}, "aac"),
        (ACCOUNT_HEADERS, "aac-he"),
    ]
    with TestClient(create_app(settings, FakeWrapper(), runner)) as test_client:
        for headers, quality in variants:
            response = test_client.get(f"/api/{kind}/101", headers=headers, params={
                "quality": quality, "original_container": str(original_container).lower(),
            })
            assert response.status_code == 200
        assert len(runner.calls) == 5
        for headers, quality in variants:
            assert test_client.get(f"/api/{kind}/101", headers=headers, params={
                "quality": quality, "original_container": str(original_container).lower(),
            }).status_code == 200
    assert len(runner.calls) == 5
    assert runner.tokens == [
        "fixture-account-token", "second-account-token", "fixture-account-token",
        "fixture-account-token", "fixture-account-token",
    ]
    assert runner.calls[3][0] == "https://music.apple.com/gb/song/101"
    cached = list((settings.data_root / ("lyrics" if kind == "lyrics" else "prepared")).glob("*"))
    assert len(cached) == (10 if kind == "audio" else 5)
    assert all("fixture" not in path.name and "token" not in path.name for path in cached)


@pytest.mark.parametrize("kind", ["stream", "download", "lyrics"])
def test_head_validates_account_without_preparing_artifacts(client, kind):
    response = client[0].head(f"/api/{kind}/101")
    assert response.status_code == 200
    assert "content-length" not in response.headers
    assert client[2].calls == []
    assert client[2].tokens == []


@pytest.mark.asyncio
async def test_simultaneous_lyrics_for_same_account_coalesce(settings):
    class BlockingRunner(FakeRunner):
        async def download_lyrics(self, url, output, temporary, *, media_user_token, **_):
            await asyncio.sleep(0.01)
            return await super().download_lyrics(url, output, temporary, media_user_token=media_user_token)

    runner = BlockingRunner()
    app = create_app(settings, FakeWrapper(), runner)
    route = next(route for route in app.routes if getattr(route, "path", None) == "/api/lyrics/{song_id}" and "GET" in route.methods)
    results = await asyncio.gather(
        route.endpoint("101", "aac-he", ACCOUNT),
        route.endpoint("101", "aac-he", ACCOUNT),
    )
    assert results[0].body == results[1].body
    assert results[0].headers["X-Lyrics-Timing"] == results[1].headers["X-Lyrics-Timing"] == "line"
    assert len(runner.calls) == 1


@pytest.mark.asyncio
async def test_simultaneous_accounts_do_not_share_preparation(settings):
    entered = 0
    both_entered = asyncio.Event()

    class BlockingRunner(FakeRunner):
        async def download(self, url, quality, output, temporary, *, media_user_token, **_):
            nonlocal entered
            entered += 1
            if entered == 2:
                both_entered.set()
            await asyncio.wait_for(both_entered.wait(), 1)
            return await super().download(url, quality, output, temporary, media_user_token=media_user_token)

    runner = BlockingRunner()
    app = create_app(settings, FakeWrapper(), runner)
    route = next(route for route in app.routes if getattr(route, "path", None) == "/api/stream/{song_id}" and "GET" in route.methods)
    other = media_account("other-account-token", "us", "b" * 64)
    responses = await asyncio.wait_for(asyncio.gather(*(route.endpoint("101", "aac", account) for account in (ACCOUNT, other))), 2)
    assert await asyncio.gather(*(anext(response.body_iterator) for response in responses)) == [FLAC_GUIDANCE_PREFIX] * 2
    assert await asyncio.gather(*(anext(response.body_iterator) for response in responses)) == [b"fLaC"] * 2
    assert set(runner.tokens) == {"fixture-account-token", "other-account-token"}
    assert len(runner.calls) == 2
    for response in responses:
        await response.body_iterator.aclose()


@pytest.mark.asyncio
async def test_last_canceled_stream_waiter_cancels_account_preparation(settings):
    started = asyncio.Event()
    canceled = asyncio.Event()

    class BlockingRunner(FakeRunner):
        async def download(self, url, quality, output, temporary, *, media_user_token, **_):
            started.set()
            try:
                await asyncio.Future()
            finally:
                canceled.set()

    app = create_app(settings, FakeWrapper(), BlockingRunner())
    route = next(route for route in app.routes if getattr(route, "path", None) == "/api/stream/{song_id}" and "GET" in route.methods)
    response = await route.endpoint("101", "aac", ACCOUNT)
    assert await anext(response.body_iterator) == FLAC_GUIDANCE_PREFIX
    preparation = asyncio.create_task(anext(response.body_iterator))
    await asyncio.wait_for(started.wait(), 1)
    preparation.cancel()
    with pytest.raises(asyncio.CancelledError):
        await preparation
    assert canceled.is_set()


@pytest.mark.asyncio
@pytest.mark.parametrize("result_code", [0, 1, 78, 79])
async def test_runner_cookie_is_private_exact_and_removed_on_completion(settings, tmp_path, result_code):
    from apple_gateway.runner import ProcessResult

    class CapturingRunner(BoundedProcessRunner):
        async def execute(self, argv, cwd):
            self.cookie = Path(argv[argv.index("--cookies-path") + 1])
            self.argv = argv
            assert self.cookie.parent == cwd
            assert stat.S_IMODE(self.cookie.stat().st_mode) == 0o600
            assert self.cookie.read_text() == (
                "# Netscape HTTP Cookie File\n"
                ".music.apple.com\tTRUE\t/\tTRUE\t0\tmedia-user-token\tselected-fixture-token\n"
            )
            assert "selected-fixture-token" not in argv
            assert "--use-wrapper" in argv
            assert "apple_gateway.account_cli" in argv
            output = Path(argv[argv.index("--output-path") + 1])
            (output / "fixture.m4a").write_bytes(b"audio")
            return ProcessResult(result_code, "", "")

    shared = tmp_path / "operator.cookies"
    shared.write_text("must-not-be-used")
    runner = CapturingRunner(replace(settings, cookies_path=shared))
    operation = runner.download(
        "https://music.apple.com/us/song/101", "alac", tmp_path / "output", tmp_path / "temporary",
        media_user_token="selected-fixture-token",
    )
    if result_code == 0:
        assert len(await operation) == 1
    else:
        expected = {1: "gamdl_failed", 78: "account_mismatch", 79: "account_unavailable"}[result_code]
        with pytest.raises(ProcessFailure, match=expected):
            await operation
    assert not runner.cookie.exists()
    assert str(shared) not in runner.argv
    assert shared.read_text() == "must-not-be-used"


@pytest.mark.asyncio
async def test_runner_removes_cookie_after_cancellation(settings, tmp_path):
    entered = asyncio.Event()

    class BlockingRunner(BoundedProcessRunner):
        async def execute(self, argv, cwd):
            self.cookie = Path(argv[argv.index("--cookies-path") + 1])
            assert self.cookie.is_file()
            entered.set()
            await asyncio.Future()

    runner = BlockingRunner(settings)
    task = asyncio.create_task(runner.download(
        "https://music.apple.com/us/song/101", "alac", tmp_path / "output", tmp_path / "temporary",
        media_user_token="cancel-fixture-token",
    ))
    await asyncio.wait_for(entered.wait(), 1)
    task.cancel()
    with pytest.raises(asyncio.CancelledError):
        await task
    assert not runner.cookie.exists()


@pytest.mark.asyncio
async def test_runner_concurrent_accounts_get_distinct_cookie_files(settings, tmp_path):
    from apple_gateway.runner import ProcessResult
    cookies = {}
    both_entered = asyncio.Event()

    class CapturingRunner(BoundedProcessRunner):
        async def execute(self, argv, cwd):
            cookie = Path(argv[argv.index("--cookies-path") + 1])
            cookies[cookie] = cookie.read_text().splitlines()[-1].split("\t")[-1]
            if len(cookies) == 2:
                both_entered.set()
            await asyncio.wait_for(both_entered.wait(), 1)
            assert cookie.is_file()
            output = Path(argv[argv.index("--output-path") + 1])
            (output / "fixture.m4a").write_bytes(b"audio")
            return ProcessResult(0, "", "")

    runner = CapturingRunner(settings)
    await asyncio.gather(*(runner.download(
        "https://music.apple.com/us/song/101", "alac", tmp_path / f"out-{index}", tmp_path / f"tmp-{index}",
        media_user_token=token,
    ) for index, token in enumerate(("first-fixture-token", "second-fixture-token"))))
    assert set(cookies.values()) == {"first-fixture-token", "second-fixture-token"}
    assert len(cookies) == 2
    assert all(not path.exists() for path in cookies)


@pytest.mark.asyncio
async def test_runner_cancellation_reaps_subprocess(settings, tmp_path):
    pid_file = tmp_path / "child.pid"
    program = f"import os,time; f=open({str(pid_file)!r}, 'w'); f.write(str(os.getpid())); f.close(); time.sleep(30)"
    runner = BoundedProcessRunner(settings)
    task = asyncio.create_task(runner.execute([sys.executable, "-c", program], tmp_path))
    # The file is there a moment before its content is, and a busy machine needs a while to start a process.
    for _ in range(1000):
        if pid_file.is_file() and pid_file.stat().st_size:
            break
        await asyncio.sleep(0.01)
    pid = int(pid_file.read_text())
    task.cancel()
    with pytest.raises(asyncio.CancelledError):
        await task
    with pytest.raises(ProcessLookupError):
        os.kill(pid, 0)


def test_download_reports_account_mismatch_as_a_safe_diagnostic_code(settings):
    class MismatchedRunner(FakeRunner):
        async def download(self, *args, **kwargs):
            raise ProcessFailure("account_mismatch")

    with TestClient(create_app(settings, FakeWrapper(), MismatchedRunner()), headers=ACCOUNT_HEADERS) as client:
        response = client.get("/api/download/101")
    assert response.status_code == 403
    assert response.headers["x-allstarr-failure-code"] == "account_mismatch"
    assert response.json() == {"detail": "account_mismatch"}


@pytest.mark.asyncio
async def test_stream_preparation_mismatch_stops_body_after_immediate_prelude(settings):
    from fastapi import HTTPException

    class MismatchedRunner(FakeRunner):
        async def download(self, *args, **kwargs):
            raise ProcessFailure("account_mismatch")

    app = create_app(settings, FakeWrapper(), MismatchedRunner())
    route = next(route for route in app.routes if getattr(route, "path", None) == "/api/stream/{song_id}" and "GET" in route.methods)
    response = await route.endpoint("101", "aac", ACCOUNT)
    assert response.status_code == 200
    assert await anext(response.body_iterator) == FLAC_GUIDANCE_PREFIX
    with pytest.raises(HTTPException) as failure:
        await anext(response.body_iterator)
    assert failure.value.status_code == 403
    assert failure.value.detail == "account_mismatch"
    assert not list((settings.data_root / "artifacts").glob("*"))


@pytest.mark.asyncio
async def test_stream_sends_headers_and_prelude_within_one_second_before_ten_second_audio(settings):
    class DelayedRunner(FakeRunner):
        async def download(self, *args, **kwargs):
            await asyncio.sleep(10)
            return await super().download(*args, **kwargs)

    app = create_app(settings, FakeWrapper(), DelayedRunner())
    route = next(route for route in app.routes if getattr(route, "path", None) == "/api/stream/{song_id}" and "GET" in route.methods)
    events = []
    prelude = asyncio.Event()

    async def send(message):
        events.append(message)
        if message["type"] == "http.response.body" and message.get("body", b"").startswith(b"ID3"):
            prelude.set()

    async def receive():
        await asyncio.Future()

    async def serve():
        response = await route.endpoint("102", "aac-320", ACCOUNT)
        await response({"type": "http", "asgi": {"spec_version": "2.4"}}, receive, send)

    serving = asyncio.create_task(serve())
    try:
        await asyncio.wait_for(prelude.wait(), 1)
        assert not serving.done()
        assert events[0]["type"] == "http.response.start"
        assert events[0]["status"] == 200
        assert events[1]["body"] == b"ID3\x04\x00\x00\x00\x00\x00\x00"
        await serving
        assert b"".join(event.get("body", b"") for event in events[2:]) == b"fLaCfixture"
    finally:
        if not serving.done():
            serving.cancel()
            with pytest.raises(asyncio.CancelledError):
                await serving


def test_audio_file_is_complete_seekable_and_reused(client):
    response = client[0].get("/api/audio/101")
    assert response.status_code == 200
    assert response.content == b"fLaCfixture"
    assert response.headers["content-length"] == "11"
    assert response.headers["content-type"] == "audio/flac"
    assert response.headers["accept-ranges"] == "bytes"
    partial = client[0].get("/api/audio/101", headers={"Range": "bytes=4-6"})
    assert partial.status_code == 206
    assert partial.content == b"fix"
    assert partial.headers["content-range"] == "bytes 4-6/11"
    invalid = client[0].get("/api/audio/101", headers={"Range": "bytes=11-"})
    assert invalid.status_code == 416
    assert invalid.headers["content-range"] == "*/11"
    head = client[0].head("/api/audio/101")
    assert head.status_code == 200
    assert head.content == b""
    assert head.headers["content-length"] == "11"
    assert head.headers["content-type"] == "audio/flac"
    assert len(client[2].calls) == 1
    assert client[2].transcodes == ["file"]


def test_audio_head_prepares_uncached_file(client):
    response = client[0].head("/api/audio/101")
    assert response.status_code == 200
    assert response.headers["content-length"] == "11"
    assert response.content == b""
    assert client[2].transcodes == ["file"]


@pytest.mark.asyncio
async def test_audio_conversion_coalesces_and_publishes_atomically(settings):
    started, release = asyncio.Event(), asyncio.Event()

    class BlockingRunner(FakeRunner):
        async def seekable_flac(self, source, target):
            started.set()
            await release.wait()
            return await self.to_flac(source, target)

    runner = BlockingRunner()
    app = create_app(settings, FakeWrapper(), runner)
    async with httpx.AsyncClient(transport=httpx.ASGITransport(app), base_url="http://test", headers=ACCOUNT_HEADERS) as client:
        first = asyncio.create_task(client.get("/api/audio/101"))
        await asyncio.wait_for(started.wait(), 1)
        second = asyncio.create_task(client.get("/api/audio/101"))
        await asyncio.sleep(0.01)
        assert not list((settings.data_root / "prepared").glob("*.audio.flac"))
        release.set()
        responses = await asyncio.gather(first, second)
    assert all(response.content == b"fLaCfixture" for response in responses)
    assert int(responses[0].headers["x-allstarr-prepare-process-ms"]) >= 1
    assert responses[1].headers["x-allstarr-prepare-download-ms"] == "0"
    assert responses[1].headers["x-allstarr-prepare-process-ms"] == "0"
    assert len(runner.calls) == 1
    assert runner.transcodes == ["file"]
    assert not list(settings.data_root.rglob("*.partial"))


@pytest.mark.asyncio
async def test_audio_preparation_timing_headers_are_numeric_and_zero_on_cache_hits(settings):
    class TimedRunner(FakeRunner):
        async def download(self, *args, **kwargs):
            await asyncio.sleep(0.01)
            return await super().download(*args, **kwargs)

        async def seekable_flac(self, source, target):
            await asyncio.sleep(0.01)
            return await super().seekable_flac(source, target)

    runner = TimedRunner()
    async with httpx.AsyncClient(transport=httpx.ASGITransport(create_app(settings, FakeWrapper(), runner)),
                               base_url="http://test", headers=ACCOUNT_HEADERS) as client:
        fresh = await client.get("/api/audio/101")
        for name in ["x-allstarr-prepare-download-ms", "x-allstarr-prepare-process-ms"]:
            assert fresh.headers[name].isdigit()
            assert int(fresh.headers[name]) >= 1
        for cached in [await client.get("/api/audio/101"), await client.head("/api/audio/101")]:
            assert cached.status_code == 200
            assert cached.headers["x-allstarr-prepare-download-ms"] == "0"
            assert cached.headers["x-allstarr-prepare-process-ms"] == "0"
    assert len(runner.calls) == 1


def test_audio_aac_fallback_keeps_original_mp4(settings):
    class FallbackRunner(FakeRunner):
        async def download(self, url, quality, output, temporary, **kwargs):
            if quality == "alac":
                self.calls.append((url, quality))
                raise ProcessFailure("artifact_missing")
            return await super().download(url, quality, output, temporary, **kwargs)

        async def audio_codec(self, source):
            return "aac"

    runner = FallbackRunner()
    with TestClient(create_app(settings, FakeWrapper(), runner), headers=ACCOUNT_HEADERS) as client:
        response = client.get("/api/audio/101")
        partial = client.get("/api/audio/101", headers={"Range": "bytes=0-2"})
    assert response.content == b"source"
    assert response.headers["content-type"] == "audio/mp4"
    assert response.headers["content-length"] == "6"
    assert partial.status_code == 206
    assert partial.content == b"sou"
    assert [quality for _, quality in runner.calls] == ["alac", "aac-web"]
    assert runner.transcodes == []


@pytest.mark.parametrize("code,status", [("audio_artifact_missing", 502), ("account_mismatch", 403), ("process_timeout", 504)])
def test_audio_failure_is_returned_before_media(settings, code, status):
    class FailingRunner(FakeRunner):
        async def download(self, *args, **kwargs):
            raise ProcessFailure(code)

    with TestClient(create_app(settings, FakeWrapper(), FailingRunner()), headers=ACCOUNT_HEADERS) as client:
        response = client.get("/api/audio/101")
    assert response.status_code == status
    assert response.json() == {"detail": code}
    assert not response.content.startswith(FLAC_GUIDANCE_PREFIX)
    if status == 403:
        assert response.headers["x-allstarr-failure-code"] == code


def test_audio_capability_is_advertised(client):
    payload = client[0].get("/api/capabilities").json()
    assert payload["sidecarApiVersion"] == "2.1.0"
    assert {"id": "audio-file", "state": "supported"} in payload["capabilities"]


def test_audio_failure_log_redacts_sensitive_stderr(settings, caplog):
    class FailingRunner(FakeRunner):
        async def download(self, *args, **kwargs):
            raise ProcessFailure("gamdl_failed", stderr=(
                "discarded line\nMusic-User-Token: fixture-account-token\n"
                "Cookie: session=private-cookie\nhttps://private.example/path?secret=value"
            ))

    with caplog.at_level("INFO"), TestClient(create_app(settings, FakeWrapper(), FailingRunner()), headers=ACCOUNT_HEADERS) as client:
        assert client.get("/api/audio/101").status_code == 502
    assert "gamdl_failed" in caplog.text
    assert "song=101" in caplog.text
    assert "discarded line" not in caplog.text
    assert "fixture-account-token" not in caplog.text
    assert "private-cookie" not in caplog.text
    assert "private.example" not in caplog.text


@pytest.mark.asyncio
async def test_one_probe_answers_codec_and_quality_limit(settings, tmp_path):
    import shutil
    if not shutil.which("ffmpeg") or not shutil.which("ffprobe"):
        pytest.skip("ffmpeg and ffprobe are required")
    runner = BoundedProcessRunner(replace(settings, ffmpeg_path=shutil.which("ffmpeg")))
    source = tmp_path / "source.m4a"
    await runner.execute([
        shutil.which("ffmpeg"), "-v", "error", "-f", "lavfi", "-i",
        "sine=frequency=440:sample_rate=96000:duration=0.1", "-sample_fmt", "s32p", "-c:a", "alac", str(source),
    ], tmp_path)
    probes = []
    execute = runner.execute

    async def counted(argv, cwd):
        probes.append(argv[0])
        return await execute(argv, cwd)

    runner.execute = counted
    assert await runner.audio_codec(source) == "alac"
    assert await runner.exceeds_ceiling(source, AudioCeiling(16, 44100))
    assert len(probes) == 1
    assert not await runner.exceeds_ceiling(source, AudioCeiling(24, 96000))
    assert len(probes) == 2


@pytest.mark.asyncio
async def test_regular_flac_has_sample_count_and_seek_table(settings, tmp_path):
    import shutil
    if not shutil.which("ffmpeg") or not shutil.which("metaflac"):
        pytest.skip("ffmpeg and metaflac are required")
    runner = BoundedProcessRunner(replace(settings, ffmpeg_path=shutil.which("ffmpeg")))
    source = tmp_path / "source.m4a"
    await runner.execute([
        shutil.which("ffmpeg"), "-v", "error", "-f", "lavfi", "-i",
        "sine=frequency=440:sample_rate=44100:duration=0.1", "-c:a", "alac", str(source),
    ], tmp_path)
    assert await runner.audio_codec(source) == "alac"
    target = await runner.seekable_flac(source, tmp_path / "complete.partial")
    data = target.read_bytes()
    assert data[:4] == b"fLaC"
    assert int.from_bytes(data[18:26], "big") & ((1 << 36) - 1) == 4410
    offset, blocks = 4, {}
    while True:
        header = data[offset:offset + 4]
        size = int.from_bytes(header[1:4], "big")
        blocks[header[0] & 0x7f] = data[offset + 4:offset + 4 + size]
        offset += 4 + size
        if header[0] & 0x80:
            break
    assert len(blocks[3]) >= 18
    assert int.from_bytes(blocks[3][:8], "big") == 0


@pytest.mark.asyncio
@pytest.mark.parametrize("codec", ["alac", "aac"])
@pytest.mark.parametrize("original_first", [True, False])
async def test_original_audio_preserves_complete_m4a_and_separates_converted_cache(settings, tmp_path, codec, original_first):
    import shutil
    ffmpeg = shutil.which("ffmpeg")
    if not ffmpeg or not shutil.which("metaflac"):
        pytest.skip("ffmpeg and metaflac are required")
    media_runner = BoundedProcessRunner(replace(settings, ffmpeg_path=ffmpeg))
    fixture = tmp_path / "complete.m4a"
    result = await media_runner.execute([
        ffmpeg, "-v", "error", "-f", "lavfi", "-i",
        "sine=frequency=440:sample_rate=44100:duration=0.1", "-c:a", codec, str(fixture),
    ], tmp_path)
    assert result.return_code == 0
    original = fixture.read_bytes()

    class MediaRunner(FakeRunner):
        async def download(self, *args, **kwargs):
            artifacts = await super().download(*args, **kwargs)
            artifacts[0].write_bytes(original)
            return artifacts

        async def audio_codec(self, source):
            return await media_runner.audio_codec(source)

        async def seekable_flac(self, source, target):
            self.transcodes.append("file")
            return await media_runner.seekable_flac(source, target)

    runner = MediaRunner()
    app = create_app(settings, FakeWrapper(), runner)
    async with httpx.AsyncClient(transport=httpx.ASGITransport(app), base_url="http://test", headers=ACCOUNT_HEADERS) as client:
        for prefer_original in [original_first, not original_first]:
            response = await client.get("/api/audio/101", params={"original_container": str(prefer_original).lower()})
            assert response.status_code == 200
            if prefer_original or codec == "aac":
                assert response.content == original
                assert response.headers["content-type"] == "audio/mp4"
            else:
                assert response.content.startswith(b"fLaC")
                assert response.headers["content-type"] == "audio/flac"
            if prefer_original and original_first:
                assert runner.transcodes == []
        for byte_range, expected in [("bytes=0-31", original[:32]), ("bytes=-32", original[-32:])]:
            response = await client.get("/api/audio/101?original_container=true", headers={"Range": byte_range})
            assert response.status_code == 206
            assert response.content == expected
            assert response.headers["content-range"].endswith(f"/{len(original)}")
        head = await client.head("/api/audio/101?original_container=true")
        assert head.headers["content-length"] == str(len(original))
        assert head.content == b""
        assert head.headers["x-allstarr-prepare-download-ms"] == "0"
        assert head.headers["x-allstarr-prepare-process-ms"] == "0"
    assert len(runner.calls) == 1
    assert runner.transcodes == (["file"] if codec == "alac" else [])
    assert not list(settings.data_root.rglob("*.partial"))
    with TestClient(create_app(settings, FakeWrapper(), runner), headers=ACCOUNT_HEADERS) as client:
        assert client.get("/api/audio/101?original_container=true").content == original
        assert client.get("/api/audio/101").headers["content-type"] == ("audio/flac" if codec == "alac" else "audio/mp4")
    assert len(runner.calls) == 1


@pytest.mark.parametrize("codec", ["unknown", "mp3"])
def test_original_audio_rejects_unexpected_codec(settings, codec):
    class InvalidRunner(FakeRunner):
        async def audio_codec(self, source):
            return codec

    runner = InvalidRunner()
    with TestClient(create_app(settings, FakeWrapper(), runner), headers=ACCOUNT_HEADERS) as client:
        response = client.get("/api/audio/101?original_container=true")
    assert response.status_code == 502
    assert response.json() == {"detail": "audio_artifact_missing"}
    assert runner.transcodes == []
    assert not list(settings.data_root.rglob("*.audio.*"))


@pytest.mark.parametrize("cancel", [False, True])
@pytest.mark.asyncio
async def test_original_audio_copy_failure_cleans_partial_and_preserves_source(settings, monkeypatch, cancel):
    import shutil
    copyfile = shutil.copyfile

    def interrupted_copy(source, target, *args, **kwargs):
        if ".audio.original." in target.name:
            target.write_bytes(b"incomplete")
            if cancel:
                asyncio.current_task().cancel()
                return target
            raise OSError("copy interrupted")
        return copyfile(source, target, *args, **kwargs)

    runner = FakeRunner()
    app = create_app(settings, FakeWrapper(), runner)
    monkeypatch.setattr(shutil, "copyfile", interrupted_copy)
    async with httpx.AsyncClient(transport=httpx.ASGITransport(app), base_url="http://test", headers=ACCOUNT_HEADERS) as client:
        if cancel:
            with pytest.raises(asyncio.CancelledError):
                await client.get("/api/audio/101?original_container=true")
        else:
            assert (await client.get("/api/audio/101?original_container=true")).status_code == 502
        assert not list(settings.data_root.rglob("*.partial"))
        assert not list(settings.data_root.rglob("*.audio.*"))
        monkeypatch.setattr(shutil, "copyfile", copyfile)
        assert (await client.get("/api/audio/101?original_container=true")).content == b"source"
    assert len(runner.calls) == 1
    assert runner.transcodes == []


@pytest.mark.asyncio
async def test_original_and_converted_audio_share_source_but_not_inflight_output(settings):
    started, release = asyncio.Event(), asyncio.Event()

    class BlockingRunner(FakeRunner):
        async def seekable_flac(self, source, target):
            started.set()
            await release.wait()
            return await self.to_flac(source, target)

    runner = BlockingRunner()
    app = create_app(settings, FakeWrapper(), runner)
    async with httpx.AsyncClient(transport=httpx.ASGITransport(app), base_url="http://test", headers=ACCOUNT_HEADERS) as client:
        converted = asyncio.create_task(client.get("/api/audio/101"))
        try:
            await asyncio.wait_for(started.wait(), 1)
            original = await asyncio.wait_for(client.get("/api/audio/101?original_container=true"), 1)
            assert original.content == b"source"
            assert not converted.done()
            assert not list(settings.data_root.rglob("*.audio.flac"))
        finally:
            release.set()
            response = await converted
        assert response.content == b"fLaCfixture"
    assert len(runner.calls) == 1
    assert runner.transcodes == ["file"]


@pytest.mark.asyncio
async def test_original_audio_rejects_invalid_m4a_before_publication(settings):
    import shutil
    ffmpeg = shutil.which("ffmpeg")
    if not ffmpeg:
        pytest.skip("ffmpeg is required")
    media_runner = BoundedProcessRunner(replace(settings, ffmpeg_path=ffmpeg))

    class InvalidRunner(FakeRunner):
        async def audio_codec(self, source):
            return await media_runner.audio_codec(source)

    runner = InvalidRunner()
    app = create_app(settings, FakeWrapper(), runner)
    async with httpx.AsyncClient(transport=httpx.ASGITransport(app), base_url="http://test", headers=ACCOUNT_HEADERS) as client:
        response = await client.get("/api/audio/101?original_container=true")
    assert response.status_code == 502
    assert response.json() == {"detail": "audio_artifact_missing"}
    assert runner.transcodes == []
    assert not list(settings.data_root.rglob("*.audio.*"))
    assert not list(settings.data_root.rglob("*.partial"))


def test_audio_cache_survives_restart_and_expires_as_one_track(settings, monkeypatch):
    import apple_gateway.app as gateway
    runner = FakeRunner()
    with TestClient(create_app(settings, FakeWrapper(), runner), headers=ACCOUNT_HEADERS) as client:
        assert client.get("/api/audio/101").status_code == 200
    restarted = FakeRunner()
    with TestClient(create_app(settings, FakeWrapper(), restarted), headers=ACCOUNT_HEADERS) as client:
        assert client.get("/api/audio/101").content == b"fLaCfixture"
        assert restarted.calls == []
        for path in (settings.data_root / "prepared").iterdir():
            os.utime(path, (1, 1))
        assert client.get("/api/audio/101").status_code == 200
        assert len(restarted.calls) == 1
        monkeypatch.setattr(gateway, "PREPARED_CACHE_MAX_TRACKS", 2)
        assert client.get("/api/audio/102").status_code == 200
        assert client.get("/api/audio/103").status_code == 200
        assert len(list((settings.data_root / "prepared").iterdir())) == 4
        assert client.get("/api/audio/101").status_code == 200
        assert len(restarted.calls) == 4


def test_audio_failed_conversion_removes_partial_and_can_retry(settings):
    class FailedConversion(FakeRunner):
        async def seekable_flac(self, source, target):
            if not self.transcodes:
                self.transcodes.append("failed")
                target.write_bytes(b"incomplete")
                raise ProcessFailure("transcode_failed")
            return await super().seekable_flac(source, target)

    runner = FailedConversion()
    with TestClient(create_app(settings, FakeWrapper(), runner), headers=ACCOUNT_HEADERS) as client:
        response = client.get("/api/audio/101")
        assert response.status_code == 502
        assert response.json() == {"detail": "transcode_failed"}
        assert not list(settings.data_root.rglob("*.partial"))
        assert not list(settings.data_root.rglob("*.audio.flac"))
        assert client.get("/api/audio/101").content == b"fLaCfixture"
    assert len(runner.calls) == 1


@pytest.mark.asyncio
async def test_audio_waiter_cancellation_removes_conversion_partial(settings):
    started, canceled = asyncio.Event(), asyncio.Event()

    class BlockingRunner(FakeRunner):
        async def seekable_flac(self, source, target):
            target.write_bytes(b"incomplete")
            started.set()
            try:
                await asyncio.Future()
            finally:
                canceled.set()

    app = create_app(settings, FakeWrapper(), BlockingRunner())
    async with httpx.AsyncClient(transport=httpx.ASGITransport(app), base_url="http://test", headers=ACCOUNT_HEADERS) as client:
        request = asyncio.create_task(client.get("/api/audio/101"))
        await asyncio.wait_for(started.wait(), 1)
        request.cancel()
        with pytest.raises(asyncio.CancelledError):
            await request
    assert canceled.is_set()
    assert not list(settings.data_root.rglob("*.partial"))
    assert not list(settings.data_root.rglob("*.audio.flac"))


@pytest.mark.parametrize("original_container", [False, True])
def test_prepared_audio_cache_keeps_strong_etag_for_range_reopens(settings, original_container):
    runner = FakeRunner()
    with TestClient(create_app(settings, FakeWrapper(), runner)) as client:
        url = "/api/audio/101?original_container=" + str(original_container).lower()
        first = client.get(url, headers=ACCOUNT_HEADERS)
        assert first.status_code == 200
        tag = first.headers["etag"]
        for method in ("GET", "HEAD"):
            response = client.request(method, url, headers={**ACCOUNT_HEADERS, "Range": "bytes=0-3", "If-Range": tag})
            assert response.status_code == 206
            assert response.headers["etag"] == tag
            if method == "GET":
                assert response.content == first.content[:4]


def test_lossless_above_the_requested_tier_is_reduced(settings):
    runner = FakeRunner()
    runner.over_ceiling = True
    app = create_app(settings, FakeWrapper(), runner)
    with TestClient(app, headers=ACCOUNT_HEADERS) as client:
        response = client.get("/api/audio/101", params={"quality": "alac-16-44", "original_container": "true"})
    assert response.status_code == 200
    assert response.headers["content-type"].startswith("audio/flac")
    assert (runner.applied_ceiling.bit_depth, runner.applied_ceiling.sample_rate) == (16, 44100)


def test_lossless_within_the_requested_tier_is_left_alone(settings):
    runner = FakeRunner()
    app = create_app(settings, FakeWrapper(), runner)
    with TestClient(app, headers=ACCOUNT_HEADERS) as client:
        assert client.get("/api/audio/101", params={"quality": "alac-16-44"}).status_code == 200
    assert runner.ceiling_checked.bit_depth == 16
    assert runner.applied_ceiling is None


@pytest.mark.asyncio
async def test_songs_after_the_first_use_a_helper_started_ahead_of_time(settings: Settings, tmp_path: Path):
    import sys
    helper = tmp_path / "helper.py"
    helper.write_text(
        "import json, os, sys\n"
        "if sys.argv[1:] == ['--wait-for-arguments']:\n"
        "    request = json.loads(sys.stdin.readline())\n"
        "    os.chdir(request['cwd'])\n"
        "    print('ready', os.path.basename(os.getcwd()), *request['argv'])\n"
        "else:\n"
        "    print('started', os.path.basename(os.getcwd()), *sys.argv[1:])\n"
    )

    class HelperRunner(BoundedProcessRunner):
        WARM_COMMAND = (sys.executable, str(helper))

    runner = HelperRunner(settings)
    work = tmp_path / "work"
    work.mkdir()
    try:
        first = await runner.execute([sys.executable, str(helper), "one"], work)
        assert first.stdout.split() == ["started", "work", "one"]
        await runner._warming
        second = await runner.execute([sys.executable, str(helper), "two"], work)
        assert second.stdout.split() == ["ready", "work", "two"]
        other = await runner.execute([sys.executable, "-c", "print('unrelated')"], work)
        assert other.stdout.strip() == "unrelated"
        await runner._warming
        waiting = runner._warm
        assert waiting is not None and waiting.returncode is None
    finally:
        await runner.close()
    assert waiting.returncode is not None


@pytest.mark.asyncio
async def test_reusable_worker_starts_with_the_gateway(settings: Settings, tmp_path: Path):
    import sys
    helper = tmp_path / "helper.py"
    helper.write_text("import sys\nsys.stdin.readline()\n")

    runner = BoundedProcessRunner(settings)
    runner._audio_workers._command = [sys.executable, str(helper)]
    application = create_app(settings, FakeWrapper(), runner)
    async with application.router.lifespan_context(application):
        await runner._audio_warming
        waiting = runner._audio_workers._workers[0].process
        assert waiting is not None and waiting.returncode is None
    assert waiting.returncode is not None

