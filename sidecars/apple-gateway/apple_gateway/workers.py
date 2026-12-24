from __future__ import annotations

import asyncio
import contextlib
import hashlib
import json
import logging
import os
import signal
import sys
from contextlib import asynccontextmanager

from .runner import ProcessFailure

logger = logging.getLogger("uvicorn.error")


STOP_SECONDS = 1


class _Worker:
    def __init__(self, process, stderr):
        self.process = process
        self.stderr = stderr
        self.account = None
        self.busy = False
        self.prefix = None

    async def stop(self):
        with contextlib.suppress(ProcessLookupError):
            os.killpg(self.process.pid, signal.SIGKILL)
        await asyncio.gather(self.process.wait(), self.process.stdout.read(), self.stderr)

    async def leave_song(self):
        """Has the worker drop its song and reads past what it had already sent. False when it doesn't answer in time."""
        try:
            self.process.stdin.write(b'{"mode": "stop"}\n')
            deadline = asyncio.get_running_loop().time() + STOP_SECONDS
            while (await self.frame(deadline))[0] != b"S":
                pass
            return True
        except (ProcessFailure, OSError):
            return False

    async def frame(self, deadline):
        remaining = deadline - asyncio.get_running_loop().time()
        if remaining <= 0:
            raise ProcessFailure("process_timeout")

        # A reader that leaves between a frame's prefix and its payload keeps the prefix for whoever reads on.
        async def read():
            if self.prefix is None:
                self.prefix = await self.process.stdout.readexactly(5)
            length = int.from_bytes(self.prefix[1:], "big")
            if length > 4 * 1024 * 1024:
                raise ProcessFailure("worker_failed")
            payload = await self.process.stdout.readexactly(length)
            kind, self.prefix = self.prefix[:1], None
            return kind, payload

        try:
            return await asyncio.wait_for(read(), remaining)
        except asyncio.TimeoutError:
            raise ProcessFailure("process_timeout") from None
        except (asyncio.IncompleteReadError, BrokenPipeError, ConnectionResetError):
            raise ProcessFailure("worker_failed") from None


class WorkerPool:
    def __init__(self, settings, *, command=None, semaphore=None):
        self._settings = settings
        self._command = command or [sys.executable, "-m", "apple_gateway.worker"]
        self._semaphore = semaphore or asyncio.Semaphore(settings.max_concurrency)
        self._lock = asyncio.Lock()
        self._workers = []
        self._closed = False
        self._starting = set()
        self._returning = set()

    async def _diagnostics(self, stream):
        retained = bytearray()
        while chunk := await stream.read(8192):
            retained.extend(chunk)
            del retained[:-self._settings.max_process_output_bytes]
        return retained.decode("utf-8", errors="replace")

    async def _start(self, reason):
        settings = self._settings
        environment = {**os.environ, "APPLE_GATEWAY_DATA_ROOT": str(settings.data_root),
            "APPLE_GATEWAY_WRAPPER_URL": settings.wrapper_url,
            "APPLE_GATEWAY_WRAPPER_DECRYPT_HOST": settings.wrapper_decrypt_host,
            "APPLE_GATEWAY_WRAPPER_DECRYPT_PORT": str(settings.wrapper_decrypt_port),
            "APPLE_GATEWAY_FFMPEG_PATH": settings.ffmpeg_path,
            "APPLE_GATEWAY_WRAPPER_TIMEOUT_SECONDS": str(settings.wrapper_timeout_seconds),
            "APPLE_GATEWAY_PROCESS_TIMEOUT_SECONDS": str(max(10, settings.subprocess_timeout_seconds))}
        process = await asyncio.create_subprocess_exec(*self._command,
            stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.PIPE,
            start_new_session=True, env=environment)
        worker = _Worker(process, asyncio.create_task(self._diagnostics(process.stderr)))
        self._workers.append(worker)
        logger.info("Audio worker started reason=%s workers=%d", reason, len(self._workers))
        return worker

    async def warm_up(self):
        async with self._lock:
            if not self._closed and not self._workers:
                await self._start("startup")

    # A listener who skips needs the next song while the last one still loads, or after it took its worker with it, and
    # a new worker takes about two seconds to load and sign in. So one always waits, already in the account that plays,
    # within the limit on workers. It says nothing about signing in, so a song can be sent to it at any time.
    def _keep_one_waiting(self, account, request):
        starting = asyncio.create_task(self._start_waiting(account, request))
        self._starting.add(starting)
        starting.add_done_callback(self._starting.discard)

    async def _start_waiting(self, account, request):
        try:
            async with self._lock:
                if self._closed or len(self._workers) >= self._settings.max_concurrency or any(
                        not item.busy and item.process.returncode is None for item in self._workers):
                    return
                worker = await self._start("waiting")
                worker.account = account
                worker.process.stdin.write((json.dumps({"mode": "warm", "token": request["token"],
                    "storefront": request["storefront"]}) + "\n").encode())
        except (OSError, ValueError):
            pass

    # A listener who leaves has the request canceled again at every wait, so nothing a song does on its way out is sure to
    # finish. Its worker is given back in a task of its own, and only then is the place free: a worker still marked as
    # busy would be replaced by another one and stay for good.
    async def _give_back(self, worker, finished, broken, account, request):
        try:
            if not finished and (broken or not await worker.leave_song()):
                logger.info("Audio worker stopped during=%s", request.get("mode") or "song")
                async with self._lock:
                    if worker in self._workers:
                        self._workers.remove(worker)
                await worker.stop()
                self._keep_one_waiting(account, request)
        finally:
            worker.busy = False
            self._semaphore.release()

    async def _take(self, account):
        await self._semaphore.acquire()
        try:
            async with self._lock:
                if self._closed:
                    raise ProcessFailure("worker_unavailable")
                for dead in list(self._workers):
                    if not dead.busy and dead.process.returncode is not None:
                        await dead.stop()
                        self._workers.remove(dead)
                available = [item for item in self._workers if not item.busy]
                worker = next((item for item in available if item.account == account), None)
                worker = worker or (available[0] if available else await self._start("needed"))
                worker.busy, worker.account = True, account
                return worker
        except BaseException:
            self._semaphore.release()
            raise

    @asynccontextmanager
    async def open(self, request):
        account = hashlib.sha256(f"{request['token']}\n{request['storefront']}".encode()).hexdigest()
        worker = await self._take(account)
        complete = broken = False
        deadline = asyncio.get_running_loop().time() + self._settings.subprocess_timeout_seconds

        async def receive():
            nonlocal complete, broken
            try:
                kind, payload = await worker.frame(deadline)
            except ProcessFailure:
                broken = True
                raise
            if kind == b"F":
                # The worker says so itself and is ready for the next song.
                complete = True
                failure = {}
                try:
                    failure = json.loads(payload)
                    code = failure["code"]
                except (ValueError, KeyError, TypeError):
                    code = "worker_failed"
                allowed = {"account_mismatch", "account_unavailable", "audio_artifact_missing", "manifest_invalid",
                    "invalid_audio_fragment", "incompatible_audio_fragments", "segment_download_failed",
                    "decrypt_failed", "transcode_failed", "tagging_failed", "download_failed"}
                detail = failure.get("stderr", "") if isinstance(failure, dict) else ""
                stage = failure.get("stage") if isinstance(failure, dict) else None
                raise ProcessFailure(code if isinstance(code, str) and code in allowed else "worker_failed",
                    stderr=detail[-32768:] if isinstance(detail, str) else "",
                    stage=stage if isinstance(stage, str) and stage in {"transcode", "decrypt", "validate"} else None)
            return kind, payload

        async def chunks():
            nonlocal complete
            while True:
                kind, payload = await receive()
                if kind == b"E":
                    complete = True
                    return
                if kind != b"D" or not payload:
                    raise ProcessFailure("worker_failed")
                yield payload

        try:
            worker.process.stdin.write((json.dumps(request) + "\n").encode())
            await asyncio.wait_for(worker.process.stdin.drain(), max(0.001, deadline - asyncio.get_running_loop().time()))
            kind, payload = await receive()
            if kind != b"H":
                raise ProcessFailure("worker_failed")
            try:
                header = json.loads(payload)
            except ValueError:
                raise ProcessFailure("worker_failed") from None
            if request.get("mode") != "lyrics":
                self._keep_one_waiting(account, request)
            yield header, chunks()
        except asyncio.TimeoutError:
            raise ProcessFailure("process_timeout") from None
        except (BrokenPipeError, ConnectionResetError):
            raise ProcessFailure("worker_failed") from None
        finally:
            returning = asyncio.create_task(self._give_back(worker, complete, broken, account, request))
            self._returning.add(returning)
            returning.add_done_callback(self._returning.discard)
            await asyncio.shield(returning)

    async def close(self):
        await asyncio.gather(*self._starting, return_exceptions=True)
        async with self._lock:
            self._closed = True
            for worker in self._workers:
                await worker.stop()
            self._workers.clear()
        await asyncio.gather(*self._returning, return_exceptions=True)
