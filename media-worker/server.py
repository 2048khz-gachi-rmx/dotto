#!/usr/bin/env python3
"""Starlette/uvicorn HTTP layer for the media worker.

Job files and encode results are streamed as async responses, so opening every
file of a job at once does not pin a thread per stream. The yt-dlp/ffmpeg logic
lives in `worker.py`. See openspec/changes/extract-media-worker/design.md.
"""

import asyncio
import contextlib
import json
import os
import time
import uuid

import anyio
import uvicorn
from starlette.applications import Starlette
from starlette.requests import ClientDisconnect, Request
from starlette.responses import JSONResponse, Response, StreamingResponse
from starlette.routing import Route

import worker

# --------------------------------------------------------------------------
# HTTP
# --------------------------------------------------------------------------

def _error_response(error: worker.MediaError) -> JSONResponse:
    body = {"error": error.message}
    if error.details:
        body["details"] = error.details
    return JSONResponse(body, status_code=error.status)


async def _file_chunks(handle):
    """Yield a file in bounded chunks; file I/O stays off the event loop."""
    while True:
        chunk = await asyncio.to_thread(handle.read, worker.CHUNK_SIZE)
        if not chunk:
            return
        yield chunk


class _CompressionCleanup:
    """Frees the process slot and scratch exactly once, however a request ends."""

    def __init__(self, work_dir: str):
        self.work_dir = work_dir
        self.done = False

    async def __call__(self) -> None:
        if self.done:
            return
        self.done = True
        with worker._ACTIVE_SCRATCH_LOCK:
            worker._ACTIVE_SCRATCH.discard(self.work_dir)
        await asyncio.to_thread(worker._remove_tree, self.work_dir)
        worker._process_slots().release()


class _OwnedStreamingResponse(StreamingResponse):
    """Closes the file on any outcome, including a cancelled/disconnected stream."""

    def __init__(self, handle, cleanup=None, **kwargs):
        super().__init__(_file_chunks(handle), **kwargs)
        self._handle = handle
        self._cleanup = cleanup

    async def __call__(self, scope, receive, send) -> None:
        async def send_with_idle_timeout(message) -> None:
            # uvicorn applies backpressure while the client stops reading, but
            # its keep-alive timeout does not cover an active response. Without
            # this deadline a stalled download could hold a request (and a
            # compression slot/scratch directory) forever.
            async with asyncio.timeout(worker.HTTP_IDLE_TIMEOUT):
                await send(message)

        try:
            await super().__call__(scope, receive, send_with_idle_timeout)
        finally:
            await asyncio.to_thread(self._handle.close)
            if self._cleanup is not None:
                await self._cleanup()


@contextlib.asynccontextmanager
async def disconnect_watch(request: Request):
    """Set an event when the client goes away while a child process runs.

    ASGI's ``receive`` reports a disconnect even while the handler is busy;
    uvicorn's ``send`` silently drops bytes afterwards, so long work must watch
    explicitly. Only start this after the request body has been consumed -
    otherwise it competes with the body reader for ``receive``.
    """
    cancel = asyncio.Event()

    async def watch() -> None:
        while True:
            message = await request.receive()
            if message["type"] == "http.disconnect":
                cancel.set()
                return

    task = asyncio.create_task(watch())
    try:
        yield cancel
    finally:
        task.cancel()
        with contextlib.suppress(asyncio.CancelledError):
            await task


async def _read_json(request: Request) -> dict:
    limit = worker.MAX_INFO_JSON_BYTES * worker.MAX_DOWNLOAD_ENTRIES
    declared = request.headers.get("content-length")
    if declared is not None:
        try:
            length = int(declared)
        except ValueError as error:
            raise worker.MediaError(400, "invalid Content-Length") from error
        if length > limit:
            raise worker.MediaError(413, "request body is too large")

    body = bytearray()
    try:
        async with asyncio.timeout(worker.HTTP_IDLE_TIMEOUT):
            async for chunk in request.stream():
                body += chunk
                if len(body) > limit:
                    raise worker.MediaError(413, "request body is too large")
    except TimeoutError as error:
        raise worker.MediaError(408, "request body timed out") from error
    except ClientDisconnect as error:
        raise worker.MediaError(400, "client closed the connection before sending the declared body") from error

    try:
        payload = json.loads(bytes(body)) if body else {}
    except (json.JSONDecodeError, UnicodeDecodeError) as error:
        raise worker.MediaError(400, "invalid json") from error
    if not isinstance(payload, dict):
        raise worker.MediaError(400, "json body must be an object")
    return payload


async def _validated_query(request: Request) -> tuple[str, dict]:
    body = await _read_json(request)
    query = body.get("query") or ""
    if not isinstance(query, str):
        raise worker.MediaError(400, "query must be a string")
    # DNS resolution is blocking; keep it off the event loop.
    policy_error = await asyncio.to_thread(worker.validate_query, query)
    if policy_error:
        raise worker.MediaError(400, policy_error)
    return query, body


async def ping(_request: Request) -> Response:
    return JSONResponse({"status": "ok"})


async def probe_endpoint(request: Request) -> Response:
    query, body = await _validated_query(request)
    async with disconnect_watch(request) as cancel:
        result = await worker.probe(query, body.get("max_entries", 10), cancel)
    return JSONResponse(result)


async def download_endpoint(request: Request) -> Response:
    query, body = await _validated_query(request)
    async with disconnect_watch(request) as cancel:
        result = await worker.start_download(query, body.get("entries") or [], cancel)
    return JSONResponse(result)


async def job_file_endpoint(request: Request) -> Response:
    job_id = request.path_params["job_id"]
    if not worker._JOB_ID.fullmatch(job_id):
        raise worker.MediaError(404, "not found")
    opened = worker.open_job_file(job_id, request.path_params["index"])
    if opened is None:
        raise worker.MediaError(404, "not found")
    file, source = opened
    return _OwnedStreamingResponse(
        source,
        media_type="application/octet-stream",
        headers={"Content-Length": str(file.size)},
    )


async def delete_job_endpoint(request: Request) -> Response:
    job_id = request.path_params["job_id"]
    if worker._JOB_ID.fullmatch(job_id):
        await asyncio.to_thread(worker.delete_job, job_id)
    return Response(status_code=204)


async def compress_endpoint(request: Request) -> Response:
    method = (request.query_params.get("method") or "").lower()
    if method not in worker._DEFAULT_CRF:
        raise worker.MediaError(400, f"unsupported compression method: {method}")

    declared = request.headers.get("content-length")
    if declared is None:
        raise worker.MediaError(411, "Content-Length is required")
    try:
        length = int(declared)
    except ValueError as error:
        raise worker.MediaError(400, "invalid Content-Length") from error
    if length <= 0:
        raise worker.MediaError(411, "Content-Length is required")
    if length > worker.MAX_COMPRESS_BYTES:
        raise worker.MediaError(413, "input exceeds the compression limit")

    crf = worker._parse_int(request.query_params.get("crf"), worker._DEFAULT_CRF[method], 0, 63)
    audio_kbps = worker._parse_int(request.query_params.get("audio_bitrate_kbps"),
                                   worker._DEFAULT_AUDIO_KBPS, 8, 512)

    # Reserve a process slot before spooling the body. At most
    # MAX_CONCURRENT_PROCESSES inputs can then occupy /work at once; a
    # saturated worker is waited on (bounded) before giving up.
    try:
        await asyncio.wait_for(
            worker._process_slots().acquire(), timeout=max(0.01, worker.COMPRESS_QUEUE_WAIT))
    except TimeoutError:
        return _error_response(worker.MediaError(503, "media worker is busy"))

    work_dir = os.path.join(worker._tmp_dir(), f"compress_{uuid.uuid4().hex}")
    input_path = os.path.join(work_dir, "input")
    extension = "webm" if method == "vp9" else "mp4"
    output_path = os.path.join(work_dir, f"output.{extension}")
    cleanup = _CompressionCleanup(work_dir)
    with worker._ACTIVE_SCRATCH_LOCK:
        worker._ACTIVE_SCRATCH.add(work_dir)

    deadline = time.monotonic() + worker.COMPRESS_TIMEOUT
    handed_off = False
    try:
        os.makedirs(work_dir, exist_ok=True)
        received = 0
        stream = request.stream().__aiter__()
        async with await anyio.open_file(input_path, "wb") as sink:
            while received < length:
                if time.monotonic() > deadline:
                    raise worker.MediaError(408, "compression upload exceeded the request deadline")
                try:
                    async with asyncio.timeout(worker.HTTP_IDLE_TIMEOUT):
                        chunk = await stream.__anext__()
                except TimeoutError as error:
                    raise worker.MediaError(408, "compression upload stalled") from error
                except (StopAsyncIteration, ClientDisconnect) as error:
                    raise worker.MediaError(
                        400, "client closed the connection before sending the declared body") from error
                received += len(chunk)
                if received > length:
                    raise worker.MediaError(400, "body exceeds the declared Content-Length")
                await sink.write(chunk)

        async with disconnect_watch(request) as cancel:
            await worker.run_compression(input_path, output_path, method, crf, audio_kbps,
                                         cancel_event=cancel, slot_held=True, deadline=deadline)

        original_size = os.path.getsize(input_path)
        compressed_size = os.path.getsize(output_path)
        response = _OwnedStreamingResponse(
            open(output_path, "rb"),
            cleanup,
            media_type="application/octet-stream",
            headers={
                "Content-Length": str(compressed_size),
                "X-Original-Size": str(original_size),
                "X-Compressed-Size": str(compressed_size),
                "X-Extension": extension,
            },
        )
        handed_off = True
        return response
    except worker.MediaError as error:
        return _error_response(error)
    except asyncio.CancelledError:
        raise
    except Exception as error:  # noqa: BLE001 - always answer instead of dropping the socket
        worker.log(f"unhandled compression error: {error!r}")
        return _error_response(worker.MediaError(500, "internal error"))
    finally:
        if not handed_off:
            await cleanup()


async def image_normalize_endpoint(request: Request) -> Response:
    """Scale a still image to fit a box, or take the first frame of an animation.

    The bot sends the original bytes; the worker owns every decode. The response is the encoded
    image, with the animation state and frame count as headers so the bot can tell the model what
    it is looking at.
    """
    declared = request.headers.get("content-length")
    if declared is None:
        raise worker.MediaError(411, "Content-Length is required")
    try:
        length = int(declared)
    except ValueError as error:
        raise worker.MediaError(400, "invalid Content-Length") from error
    if length <= 0:
        raise worker.MediaError(411, "Content-Length is required")
    if length > worker.MAX_IMAGE_BYTES:
        raise worker.MediaError(413, "input exceeds the image limit")

    max_dimension = worker._parse_int(request.query_params.get("max_dimension"), 2048, 16, 8192)
    fmt = (request.query_params.get("format") or "png").lower()
    if fmt not in ("png", "jpeg"):
        raise worker.MediaError(400, f"unsupported image format: {fmt}")

    # The bot walked the container header itself, which is what decides this; ffprobe's frame
    # count only fills in the number the model is told.
    animated = (request.query_params.get("animated") or "") in ("1", "true")

    try:
        await asyncio.wait_for(
            worker._process_slots().acquire(), timeout=max(0.01, worker.COMPRESS_QUEUE_WAIT))
    except TimeoutError:
        return _error_response(worker.MediaError(503, "media worker is busy"))

    work_dir = os.path.join(worker._tmp_dir(), f"image_{uuid.uuid4().hex}")
    input_path = os.path.join(work_dir, "input")
    extension = "png" if fmt == "png" else "jpg"
    output_path = os.path.join(work_dir, f"output.{extension}")
    cleanup = _CompressionCleanup(work_dir)
    with worker._ACTIVE_SCRATCH_LOCK:
        worker._ACTIVE_SCRATCH.add(work_dir)

    deadline = time.monotonic() + worker.IMAGE_TIMEOUT
    handed_off = False
    try:
        os.makedirs(work_dir, exist_ok=True)
        received = 0
        stream = request.stream().__aiter__()
        async with await anyio.open_file(input_path, "wb") as sink:
            while received < length:
                if time.monotonic() > deadline:
                    raise worker.MediaError(408, "image upload exceeded the request deadline")
                try:
                    async with asyncio.timeout(worker.HTTP_IDLE_TIMEOUT):
                        chunk = await stream.__anext__()
                except TimeoutError as error:
                    raise worker.MediaError(408, "image upload stalled") from error
                except (StopAsyncIteration, ClientDisconnect) as error:
                    raise worker.MediaError(
                        400, "client closed the connection before sending the declared body") from error
                received += len(chunk)
                if received > length:
                    raise worker.MediaError(400, "body exceeds the declared Content-Length")
                await sink.write(chunk)

        async with disconnect_watch(request) as cancel:
            width, height, frames = await worker.probe_image(input_path, deadline, slot_held=True)
            await worker.run_image_normalize(input_path, output_path, max_dimension, fmt,
                                             cancel_event=cancel, slot_held=True, deadline=deadline)

        output_size = os.path.getsize(output_path)
        response = _OwnedStreamingResponse(
            open(output_path, "rb"),
            cleanup,
            media_type=f"image/{fmt}",
            headers={
                "Content-Length": str(output_size),
                "X-Output-Size": str(output_size),
                "X-Output-Format": fmt,
                "X-Extension": extension,
                "X-Width": str(width),
                "X-Height": str(height),
                "X-Animated": "1" if animated or frames > 1 else "0",
                # Empty when the count did not finish: the bot then says "animated" without a number.
                "X-Frames": str(frames) if frames > 0 else "",
            },
        )
        handed_off = True
        return response
    except worker.MediaError as error:
        return _error_response(error)
    except asyncio.CancelledError:
        raise
    except Exception as error:  # noqa: BLE001 - always answer instead of dropping the socket
        worker.log(f"unhandled image error: {error!r}")
        return _error_response(worker.MediaError(500, "internal error"))
    finally:
        if not handed_off:
            await cleanup()


async def media_error_handler(_request: Request, error: worker.MediaError) -> Response:
    return _error_response(error)


async def internal_error_handler(_request: Request, _error: Exception) -> Response:
    return _error_response(worker.MediaError(500, "internal error"))


@contextlib.asynccontextmanager
async def lifespan(_app: Starlette):
    worker.initialize()
    await asyncio.to_thread(worker.clear_work_on_startup)
    reaper = asyncio.create_task(worker._reaper_loop())
    worker.log(f"listening on 0.0.0.0:{worker.PORT} (uvicorn)")
    try:
        yield
    finally:
        reaper.cancel()
        with contextlib.suppress(asyncio.CancelledError):
            await reaper


class AdmissionMiddleware:
    """Cap active requests without letting a busy worker fail its healthcheck."""

    def __init__(self, app, limit: int):
        self.app = app
        self.limit = max(1, limit)
        self.active = 0

    async def __call__(self, scope, receive, send) -> None:
        if scope["type"] != "http" or scope["path"] == "/ping":
            await self.app(scope, receive, send)
            return

        if self.active >= self.limit:
            response = JSONResponse(
                {"error": "media worker is busy"},
                status_code=503,
                headers={"Connection": "close"},
            )
            await response(scope, receive, send)
            return

        self.active += 1
        try:
            await self.app(scope, receive, send)
        finally:
            self.active -= 1


app = Starlette(
    routes=[
        Route("/ping", ping, methods=["GET"]),
        Route("/probe", probe_endpoint, methods=["POST"]),
        Route("/download", download_endpoint, methods=["POST"]),
        Route("/compress", compress_endpoint, methods=["PUT"]),
        Route("/image/normalize", image_normalize_endpoint, methods=["PUT"]),
        Route("/jobs/{job_id}/files/{index:int}", job_file_endpoint, methods=["GET"]),
        Route("/jobs/{job_id}", delete_job_endpoint, methods=["DELETE"]),
    ],
    lifespan=lifespan,
    exception_handlers={
        worker.MediaError: media_error_handler,
        Exception: internal_error_handler,
    },
)

# uvicorn's built-in limit_concurrency also counts /ping. At the cap its
# healthcheck would fail and Docker would restart a worker with active jobs.
# Keep the same explicit cap here, but always admit the healthcheck.
app = AdmissionMiddleware(app, worker.MAX_CONCURRENT_REQUESTS)


def main() -> None:
    uvicorn.run(
        app,
        host="0.0.0.0",
        port=worker.PORT,
        log_level="info",
        timeout_keep_alive=worker.HTTP_IDLE_TIMEOUT,
    )


if __name__ == "__main__":
    main()
