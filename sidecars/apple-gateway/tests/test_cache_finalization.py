from __future__ import annotations

import asyncio
import hashlib
import json
import shutil
import subprocess
from contextlib import asynccontextmanager
from dataclasses import replace
from pathlib import Path

import pytest
from fastapi.responses import FileResponse
from gamdl.interface.types import MediaTags
from mutagen.flac import FLAC, SeekPoint, SeekTable
from mutagen.mp4 import MP4

from apple_gateway.app import create_app
from apple_gateway.finalization import _fill_room
from apple_gateway.progressive import SEEK_TABLE_ROOM, AudioHeader, _tagged_output, boxes
from progressive_fixtures import FIXTURES
from test_gateway import ACCOUNT, FakeWrapper, settings
from test_progressive import endpoint
from test_progressive import ProgressiveRunner


SAMPLES = json.loads((FIXTURES / "manifest.json").read_text())


def probe(ffmpeg, path, *arguments):
    return json.loads(subprocess.run([str(Path(ffmpeg).with_name("ffprobe")), "-v", "error",
        *arguments, "-of", "json", str(path)], check=True, capture_output=True).stdout)


def audio_offset(data):
    offset = 4
    while True:
        last = data[offset] & 128
        offset += 4 + int.from_bytes(data[offset + 1:offset + 4], "big")
        if last:
            return offset


def with_room(data, room=SEEK_TABLE_ROOM):
    """The sample as the gateway streams it, with padding at the end of its header."""
    offset = 4
    while True:
        last, final = offset, data[offset] & 128
        offset += 4 + int.from_bytes(data[offset + 1:offset + 4], "big")
        if final:
            break
    header = bytearray(data[:offset])
    header[last] &= 127
    return bytes(header) + b"\x81" + room.to_bytes(3, "big") + bytes(room) + data[offset:]


class FixtureRunner:
    def __init__(self, sample, data):
        self.sample = sample
        self.data = data

    @asynccontextmanager
    async def open_audio(self, *args, **kwargs):
        data = self.data

        async def chunks():
            for offset in range(0, len(data), 8192):
                yield data[offset:offset + 8192]
                await asyncio.sleep(0)

        yield AudioHeader(self.sample["mime"], Path(self.sample["file"]).suffix), chunks()


@pytest.mark.asyncio
@pytest.mark.parametrize("sample", SAMPLES, ids=lambda sample: sample["file"])
async def test_cached_progressive_audio_has_complete_metadata_and_identical_packets(settings, tmp_path, sample):
    ffmpeg = shutil.which("ffmpeg")
    if ffmpeg is None:
        pytest.skip("ffmpeg is required")
    source = tmp_path / f"streamed{Path(sample['file']).suffix}"
    data = (FIXTURES / sample["file"]).read_bytes()
    source.write_bytes(with_room(data) if sample["codec"] == "flac" else data)
    app = create_app(replace(settings, ffmpeg_path=ffmpeg), FakeWrapper(), FixtureRunner(sample, source.read_bytes()))
    response = await endpoint(app)("101", "alac-16-44", ACCOUNT)
    streamed = b"".join([chunk async for chunk in response.body_iterator])
    assert streamed == source.read_bytes()
    cached = await endpoint(app)("101", "alac-16-44", ACCOUNT)
    assert isinstance(cached, FileResponse)
    path = Path(cached.path)
    facts = probe(ffmpeg, path, "-show_entries", "format=duration")
    original = probe(ffmpeg, source, "-select_streams", "a:0", "-show_packets",
        "-show_data_hash", "sha256", "-show_entries", "packet=data_hash,size,duration")
    packets = probe(ffmpeg, path, "-select_streams", "a:0", "-show_packets",
        "-show_data_hash", "sha256", "-show_entries", "packet=data_hash,size,duration")
    assert [{key: packet[key] for key in ("data_hash", "size", "duration")} for packet in packets["packets"]] == [
        {key: packet[key] for key in ("data_hash", "size", "duration")} for packet in original["packets"]]
    assert float(facts["format"]["duration"]) == pytest.approx(
        sum(int(packet["duration"]) for packet in packets["packets"]) / sample["sample_rate"], abs=0.001)
    if sample["codec"] == "flac":
        tags = FLAC(path)
        pcm = subprocess.run([ffmpeg, "-nostdin", "-v", "error", "-xerror", "-threads", "1",
            "-i", str(source), "-map", "0:a:0", "-threads", "1", "-f",
            "s16le" if sample["bit_depth"] == 16 else "s24le", "-"], check=True, capture_output=True).stdout
        assert tags.info.total_samples == len(pcm) // (sample["channels"] * sample["bit_depth"] // 8)
        assert tags.info.md5_signature == int.from_bytes(hashlib.md5(pcm).digest(), "big")
        table = next(block for block in tags.metadata_blocks if block.code == 3)
        assert table.seekpoints and table.seekpoints[0].first_sample == 0
        offset = audio_offset(streamed)
        assert path.read_bytes()[offset:] == streamed[offset:] and audio_offset(path.read_bytes()) == offset
        frames = probe(ffmpeg, path, "-select_streams", "a:0", "-show_packets",
            "-show_entries", "packet=pts,pos,duration")["packets"]
        for point in table.seekpoints:
            assert any(int(frame["pts"]) == point.first_sample and int(frame["pos"]) == offset + point.byte_offset
                and int(frame["duration"]) == point.num_samples for frame in frames)
        assert tags["title"] == FLAC(source)["title"]
        assert [picture.data for picture in tags.pictures] == [picture.data for picture in FLAC(source).pictures]
    else:
        raw = path.read_bytes()
        assert b"moof" not in [kind for kind, *_ in boxes(raw)]
        assert MP4(path)["\xa9nam"] == MP4(source)["\xa9nam"]
        assert MP4(path).get("covr") == MP4(source).get("covr")
    assert not list(path.parent.glob("*.partial"))


@pytest.mark.parametrize(("room", "count"), [(0, 0), (4, 0), (21, 0), (22, 1), (23, 0), (40, 2), (41, 1), (44, 2), (58, 3),
    (80, 4), (8196, 14), (9_000_000, 14)])
def test_the_seek_table_and_padding_fill_exactly_the_room_the_stream_left(room, count):
    table = SeekTable(b"")
    table.seekpoints = [SeekPoint(index * 441_000, index * 1_000_000, 4096) for index in range(14)]
    blocks = _fill_room(table, room)
    assert sum(len(data) + 4 for _, data in blocks) == room
    points = SeekTable(b"".join(data for code, data in blocks if code == 3)).seekpoints
    assert all(point in table.seekpoints for point in points)
    assert len(points) == count
    assert not points or points[0].first_sample == 0


@pytest.mark.asyncio
async def test_a_streamed_flac_leaves_room_for_its_seek_table():
    data = (FIXTURES / "alac-16-44100.flac").read_bytes()

    async def encoded():
        yield data

    media = type("Media", (), {"tags": MediaTags(title="Song"), "cover_bytes": None})
    streamed = b"".join([chunk async for chunk in _tagged_output(encoded(), AudioHeader("audio/flac", ".flac"), media)])
    offset = audio_offset(streamed)
    assert streamed[offset - SEEK_TABLE_ROOM - 4:offset] == b"\x81" + SEEK_TABLE_ROOM.to_bytes(3, "big") + bytes(SEEK_TABLE_ROOM)
    assert streamed[offset:] == data[audio_offset(data):]


@pytest.mark.asyncio
@pytest.mark.parametrize("fail", [False, True])
async def test_finalization_is_private_until_complete_and_preserves_active_listener_bytes(settings, monkeypatch, caplog, fail):
    entered, release = asyncio.Event(), asyncio.Event()

    async def finalize(source, target, ffmpeg):
        target.write_bytes(b"finalized-cache")
        entered.set()
        await release.wait()
        if fail:
            raise OSError("fixture finalization failed")

    monkeypatch.setattr("apple_gateway.finalization.finalize_audio", finalize)
    runner = ProgressiveRunner()
    app = create_app(settings, FakeWrapper(), runner)
    first = await endpoint(app)("101", "alac-16-44", ACCOUNT)
    prefix = await anext(first.body_iterator)
    runner.release.set()
    await entered.wait()
    assert not list((settings.data_root / "prepared").glob("*.flac"))
    second = await endpoint(app)("101", "alac-16-44", ACCOUNT)
    replay = await anext(second.body_iterator)
    release.set()
    assert prefix + b"".join([chunk async for chunk in first.body_iterator]) == b"fLaCfirst-audiolast-audio"
    assert replay + b"".join([chunk async for chunk in second.body_iterator]) == b"fLaCfirst-audiolast-audio"
    cached = await endpoint(app)("101", "alac-16-44", ACCOUNT)
    assert Path(cached.path).read_bytes() == (b"fLaCfirst-audiolast-audio" if fail else b"finalized-cache")
    assert not list((settings.data_root / "prepared").glob("*.partial"))
    assert ("retaining validated output" in caplog.text) == fail


@pytest.mark.asyncio
async def test_disconnect_during_finalization_cancels_and_cleans_both_private_files(settings, monkeypatch):
    entered = asyncio.Event()

    async def finalize(source, target, ffmpeg):
        target.write_bytes(b"unfinished-cache")
        entered.set()
        await asyncio.Event().wait()

    monkeypatch.setattr("apple_gateway.finalization.finalize_audio", finalize)
    runner = ProgressiveRunner()
    app = create_app(settings, FakeWrapper(), runner)
    response = await endpoint(app)("101", "alac-16-44", ACCOUNT)
    await anext(response.body_iterator)
    runner.release.set()
    await entered.wait()
    await response.body_iterator.aclose()
    assert not list((settings.data_root / "prepared").glob("*"))


@pytest.mark.asyncio
async def test_full_decode_failure_never_publishes_even_when_finalization_could_be_skipped(settings, monkeypatch, caplog):
    from apple_gateway.runner import ProcessFailure
    from unittest.mock import Mock

    runner = ProgressiveRunner()
    runner.remember_file_retry = Mock()

    async def validate(source):
        raise ProcessFailure("transcode_failed", stderr="invalid final frame")

    runner.validate_audio = validate
    app = create_app(settings, FakeWrapper(), runner)
    response = await endpoint(app)("101", "alac-16-44", ACCOUNT)
    assert await anext(response.body_iterator)
    runner.release.set()
    with pytest.raises(ProcessFailure, match="transcode_failed"):
        _ = [chunk async for chunk in response.body_iterator]
    assert not list((settings.data_root / "prepared").glob("*"))
    assert "invalid final frame" in caplog.text and "stage=validate" in caplog.text
    runner.remember_file_retry.assert_called_once_with("101")
