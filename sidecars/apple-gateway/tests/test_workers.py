from __future__ import annotations

import asyncio
import os
import sys
from dataclasses import replace

import pytest

from apple_gateway.runner import ProcessFailure
from apple_gateway.workers import WorkerPool
from test_gateway import settings


@pytest.fixture
def command(tmp_path):
    script = tmp_path / "worker.py"
    script.write_text('''
import json, os, struct, sys, time
count = 0
def send(kind, value):
    data = value if isinstance(value, bytes) else json.dumps(value).encode()
    sys.stdout.buffer.write(kind + struct.pack(">I", len(data)) + data)
    sys.stdout.buffer.flush()
warm = 0
for line in sys.stdin:
    request = json.loads(line)
    if request.get("mode") == "warm":
        warm += 1
        continue
    if request.get("mode") == "stop":
        send(b"S", {})
        continue
    if request["song_id"] == "warmth":
        send(b"H", {})
        send(b"D", f"{os.getpid()}:{warm}:{request['song_id']}".encode())
        send(b"E", {})
        continue
    if request["song_id"] == "crash":
        os._exit(1)
    if request["song_id"] == "stuck":
        time.sleep(60)
    if request["song_id"] == "failure":
        send(b"F", {"code": "segment_download_failed"})
        continue
    if request["song_id"] == "decode":
        send(b"F", {"code": "transcode_failed", "stage": "transcode", "stderr": "later frame failed"})
        continue
    count += 1
    send(b"H", {"media_type": "audio/flac", "suffix": ".flac"})
    send(b"D", f"{os.getpid()}:{count}:{request['song_id']}".encode())
    if request["song_id"] == "flood":
        for _ in range(100):
            send(b"D", b"x" * 65536)
    if request["song_id"] == "tail":
        time.sleep(60)
    send(b"E", {})
''')
    return [sys.executable, str(script)]


async def consume(pool, song, token="fixture-token"):
    async with pool.open({"song_id": song, "token": token, "storefront": "us"}) as (_, chunks):
        return b"".join([chunk async for chunk in chunks]).decode().split(":")


@pytest.mark.asyncio
async def test_worker_reuses_process_for_multiple_songs(settings, command):
    pool = WorkerPool(settings, command=command)
    try:
        first = await consume(pool, "101")
        second = await consume(pool, "102")
        assert first[0] == second[0]
        assert first[1:] == ["1", "101"]
        assert second[1:] == ["2", "102"]
    finally:
        await pool.close()


@pytest.mark.asyncio
async def test_dead_and_timed_out_workers_are_replaced(settings, command):
    pool = WorkerPool(settings, command=command)
    try:
        first = await consume(pool, "101")
        with pytest.raises(ProcessFailure, match="worker_failed"):
            await consume(pool, "crash")
        second = await consume(pool, "102")
        assert first[0] != second[0]
        with pytest.raises(ProcessFailure, match="process_timeout"):
            await consume(pool, "stuck")
        third = await consume(pool, "103")
        assert second[0] != third[0]
    finally:
        await pool.close()


@pytest.mark.asyncio
async def test_last_reader_cancellation_kills_worker_and_releases_slot(settings, command):
    pool = WorkerPool(settings, command=command)
    try:
        async with pool.open({"song_id": "tail", "token": "fixture-token", "storefront": "us"}) as (_, chunks):
            first = (await anext(chunks)).decode().split(":")
        with pytest.raises(ProcessLookupError):
            os.kill(int(first[0]), 0)
        second = await consume(pool, "102")
        assert first[0] != second[0]
    finally:
        await pool.close()


@pytest.mark.asyncio
@pytest.mark.parametrize("given_up", ["canceled", "crashed"])
async def test_a_song_given_up_on_leaves_the_next_one_a_worker_that_is_signed_in(settings, command, given_up):
    pool = WorkerPool(settings, command=command)
    try:
        if given_up == "canceled":
            async with pool.open({"song_id": "tail", "token": "fixture-token", "storefront": "us"}) as (_, chunks):
                await anext(chunks)
        else:
            with pytest.raises(ProcessFailure):
                await consume(pool, "crash")
        await asyncio.gather(*pool._starting)
        waiting = [item.process.pid for item in pool._workers]
        assert len(waiting) == 1
        assert await consume(pool, "warmth") == [str(waiting[0]), "1", "warmth"]
        assert await consume(pool, "warmth") == [str(waiting[0]), "1", "warmth"]
    finally:
        await pool.close()


@pytest.mark.asyncio
async def test_a_closed_pool_starts_no_worker_for_the_song_it_gave_up(settings, command):
    pool = WorkerPool(settings, command=command)
    async with pool.open({"song_id": "tail", "token": "fixture-token", "storefront": "us"}) as (_, chunks):
        await anext(chunks)
    await pool.close()
    await asyncio.sleep(0)
    assert not pool._workers and not pool._starting


@pytest.mark.asyncio
@pytest.mark.parametrize("limit", [1, 2])
async def test_a_signed_in_worker_waits_while_a_song_still_loads(settings, command, limit):
    pool = WorkerPool(replace(settings, max_concurrency=limit), command=command)
    try:
        async with pool.open({"song_id": "tail", "token": "fixture-token", "storefront": "us"}) as (_, chunks):
            loading = (await anext(chunks)).decode().split(":")[0]
            await asyncio.gather(*pool._starting)
            waiting = [str(item.process.pid) for item in pool._workers if not item.busy]
            assert len(waiting) == limit - 1
            if waiting:
                assert await consume(pool, "warmth") == [waiting[0], "1", "warmth"]
                assert waiting[0] != loading
        await asyncio.gather(*pool._starting)
        assert len([item for item in pool._workers if not item.busy]) == 1
    finally:
        await pool.close()


@pytest.mark.asyncio
async def test_worker_limit_applies_until_stream_completion(settings, command):
    pool = WorkerPool(settings, command=command)
    try:
        async with pool.open({"song_id": "tail", "token": "fixture-token", "storefront": "us"}) as (_, chunks):
            first = (await anext(chunks)).decode().split(":")
            pending = asyncio.create_task(consume(pool, "102"))
            await asyncio.sleep(0)
            assert not pending.done()
        second = await asyncio.wait_for(pending, 3)
        assert first[0] != second[0]
    finally:
        await pool.close()


@pytest.mark.asyncio
async def test_worker_reports_stage_failure_and_goes_on_with_the_next_song(settings, command):
    pool = WorkerPool(settings, command=command)
    try:
        before = await consume(pool, "101")
        with pytest.raises(ProcessFailure, match="segment_download_failed"):
            await consume(pool, "failure")
        assert await consume(pool, "102") == [before[0], "2", "102"]
    finally:
        await pool.close()


@pytest.mark.asyncio
async def test_worker_failure_frame_preserves_bounded_stage_diagnostics(settings, command):
    pool = WorkerPool(settings, command=command)
    try:
        with pytest.raises(ProcessFailure) as failure:
            await consume(pool, "decode")
        assert failure.value.stderr == "later frame failed"
        assert failure.value.stage == "transcode"
    finally:
        await pool.close()


@pytest.mark.asyncio
@pytest.mark.parametrize("leave_after", [0, 0.002, 0.05])
async def test_workers_stay_within_the_limit_when_listeners_keep_leaving(settings, command, leave_after):
    pool = WorkerPool(settings, command=command)
    playing = asyncio.Event()

    async def listen():
        async with pool.open({"song_id": "flood", "token": "fixture-token", "storefront": "us"}) as (_, chunks):
            playing.set()
            async for _ in chunks:
                await asyncio.sleep(0)

    # The web server cancels a request whose listener left again and again, at every wait, until it is over.
    async def leave(task):
        while not task.done():
            task.cancel()
            await asyncio.sleep(0)
        await asyncio.gather(task, return_exceptions=True)

    async def skip():
        playing.clear()
        song = asyncio.create_task(listen())
        await asyncio.wait_for(playing.wait(), 3)
        await asyncio.sleep(leave_after)
        await leave(song)

    try:
        for _ in range(8):
            await skip()
        assert len(pool._workers) <= settings.max_concurrency
        await asyncio.gather(*pool._returning)
        assert not any(worker.busy for worker in pool._workers)
        first = [worker.process.pid for worker in pool._workers]
        assert int((await consume(pool, "102"))[0]) in first
    finally:
        await pool.close()


@pytest.mark.asyncio
async def test_a_skipped_song_leaves_its_worker_to_the_next_one(settings, command):
    pool = WorkerPool(settings, command=command)

    async def skip(read_on):
        async with pool.open({"song_id": "flood", "token": "fixture-token", "storefront": "us"}) as (_, chunks):
            first = (await anext(chunks)).decode().split(":")
            reading = asyncio.create_task(consume_all(chunks) if read_on else asyncio.sleep(60))
            await asyncio.sleep(0.005 if read_on else 0.05)
            reading.cancel()
            await asyncio.gather(reading, return_exceptions=True)
            return first

    async def consume_all(chunks):
        async for _ in chunks:
            pass

    try:
        # What it had already sent is read past, wherever in it the listener left.
        worker = None
        for count in range(1, 7):
            first = await asyncio.wait_for(skip(read_on=count % 2 == 0), 3)
            worker = worker or first[0]
            assert first == [worker, str(count), "flood"]
        assert await consume(pool, "102") == [worker, "7", "102"]
    finally:
        await pool.close()
