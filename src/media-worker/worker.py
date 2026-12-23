#!/usr/bin/env python3
"""Media worker logic: process supervision, yt-dlp jobs and ffmpeg encodes.

Nothing here speaks HTTP. `server.py` is the thin Starlette/uvicorn layer that
turns these coroutines into streaming requests.
"""

import asyncio
import contextlib
import ipaddress
import json
import os
import re
import secrets
import shutil
import signal
import socket
import sys
import threading
import time
from dataclasses import dataclass, field
from urllib.parse import urlparse

PORT = int(os.environ.get("PORT", "8080"))
WORK_ROOT = os.environ.get("MEDIA_WORK_ROOT", "/work")

YTDLP_BIN = os.environ.get("YTDLP_BIN", "yt-dlp")
FFMPEG_BIN = os.environ.get("FFMPEG_BIN", "ffmpeg")
FFPROBE_BIN = os.environ.get("FFPROBE_BIN", "ffprobe")
COOKIES_FILE = os.environ.get("MEDIA_COOKIES_FILE", "")

# Per-request limits.
MAX_PROBE_ENTRIES = int(os.environ.get("MEDIA_MAX_PROBE_ENTRIES", "50"))
MAX_DOWNLOAD_ENTRIES = int(os.environ.get("MEDIA_MAX_DOWNLOAD_ENTRIES", "20"))
MAX_PROBE_BYTES = int(os.environ.get("MEDIA_MAX_PROBE_BYTES", str(32 * 1024 * 1024)))
MAX_COMPRESS_BYTES = int(os.environ.get("MEDIA_MAX_COMPRESS_BYTES", str(512 * 1024 * 1024)))
MAX_IMAGE_BYTES = int(os.environ.get("MEDIA_MAX_IMAGE_BYTES", str(32 * 1024 * 1024)))
MAX_INFO_JSON_BYTES = int(os.environ.get("MEDIA_MAX_INFO_JSON_BYTES", str(8 * 1024 * 1024)))

# Containers the bot may pin when yt-dlp merges a video+audio pair. Anything else
# is rejected, and an absent value leaves yt-dlp's own (conservative) pick in place.
MERGE_OUTPUT_FORMATS = frozenset({"mp4", "webm", "mkv"})

DOWNLOAD_TIMEOUT = int(os.environ.get("MEDIA_DOWNLOAD_TIMEOUT_SECONDS", "900"))
COMPRESS_TIMEOUT = int(os.environ.get("MEDIA_COMPRESS_TIMEOUT_SECONDS", "900"))
IMAGE_TIMEOUT = int(os.environ.get("MEDIA_IMAGE_TIMEOUT_SECONDS", "120"))
# Counting frames decodes every one of them, so a long animation must not cost the whole budget.
FRAME_COUNT_TIMEOUT = int(os.environ.get("MEDIA_FRAME_COUNT_TIMEOUT_SECONDS", "10"))
JOB_TTL_SECONDS = int(os.environ.get("MEDIA_JOB_TTL_SECONDS", "600"))
SCRATCH_TTL_SECONDS = max(JOB_TTL_SECONDS, COMPRESS_TIMEOUT * 2 + 60)
MAX_CONCURRENT_PROCESSES = int(os.environ.get("MEDIA_MAX_CONCURRENT_PROCESSES", "3"))
DOWNLOAD_PARALLELISM = int(os.environ.get("MEDIA_DOWNLOAD_PARALLELISM", "3"))

# Request caps: uvicorn's limit_concurrency (set in server.py) rejects excess
# connections; long operations watch for a disconnect so abandoned work
# releases its process slot immediately.
MAX_CONCURRENT_REQUESTS = int(os.environ.get("MEDIA_MAX_CONCURRENT_REQUESTS", "64"))
HTTP_IDLE_TIMEOUT = int(os.environ.get("MEDIA_HTTP_IDLE_TIMEOUT_SECONDS", "60"))

# How long a compression request waits for a free process slot before it is
# rejected as busy. Waiting keeps a burst inside the concurrency cap instead
# of failing immediately, while the bound stops waiters from piling up for the
# length of a whole encode.
COMPRESS_QUEUE_WAIT = int(os.environ.get("MEDIA_COMPRESS_QUEUE_WAIT_SECONDS", "60"))

CHUNK_SIZE = 1024 * 1024
MAX_ERROR_DETAILS = 4000
MAX_STDERR_TAIL = 16 * 1024
MAX_CHILD_STDOUT_BYTES = int(os.environ.get("MEDIA_MAX_CHILD_STDOUT_BYTES", str(4 * 1024 * 1024)))

# run_child() return code used when a child produced more stdout than allowed.
OUTPUT_OVERFLOW_RC = -2

# asyncio primitives are bound to one event loop. They are created in the
# lifespan startup (or lazily for tests that call the internals directly).
_PROCESS_SLOTS: asyncio.Semaphore | None = None
_SLOTS_LOOP: asyncio.AbstractEventLoop | None = None

# Compression scratch directories owned by an in-flight request.
_ACTIVE_SCRATCH: set[str] = set()
_ACTIVE_SCRATCH_LOCK = threading.Lock()

# yt-dlp search prefixes that are not URLs but are valid inputs. Keep the
# syntax in sync with yt-dlp's YoutubeSearchIE and SoundcloudSearchIE.
_SEARCH_PREFIX = re.compile(
    r"^(?:ytsearch|scsearch)(?:all|[1-9][0-9]*)?:", re.IGNORECASE)
_JOB_ID = re.compile(r"[A-Za-z0-9_-]+")

# Tuning defaults; the bot sends its configured values, these only keep a
# malformed request from producing a garbage encode.
_DEFAULT_CRF = {"vp9": 35, "av1": 38}
_DEFAULT_AUDIO_KBPS = 64


def log(message: str) -> None:
    sys.stderr.write(f"[media-worker] {message}\n")
    sys.stderr.flush()


def _jobs_dir() -> str:
    return os.path.join(WORK_ROOT, "jobs")


def _tmp_dir() -> str:
    return os.path.join(WORK_ROOT, "tmp")


def initialize() -> None:
    """Bind the process semaphore to the loop uvicorn is starting."""
    global _PROCESS_SLOTS, _SLOTS_LOOP
    _PROCESS_SLOTS = asyncio.Semaphore(max(1, MAX_CONCURRENT_PROCESSES))
    _SLOTS_LOOP = asyncio.get_running_loop()


def _process_slots() -> asyncio.Semaphore:
    """Return the process semaphore for the running loop."""
    global _PROCESS_SLOTS, _SLOTS_LOOP
    loop = asyncio.get_running_loop()
    if _PROCESS_SLOTS is None or _SLOTS_LOOP is not loop:
        _PROCESS_SLOTS = asyncio.Semaphore(max(1, MAX_CONCURRENT_PROCESSES))
        _SLOTS_LOOP = loop
    return _PROCESS_SLOTS


def _kill_group(pid: int) -> None:
    try:
        os.killpg(pid, signal.SIGKILL)
    except OSError:
        pass


def _tail(text: bytes, limit: int = MAX_STDERR_TAIL) -> str:
    return text[-limit:].decode("utf-8", errors="replace")


def _error_details(stderr: bytes) -> str:
    text = _tail(stderr).strip()
    return text[-MAX_ERROR_DETAILS:] if text else ""


class MediaError(Exception):
    def __init__(self, status: int, message: str, details: str = ""):
        super().__init__(message)
        self.status = status
        self.message = message
        self.details = details


async def run_child(argv: list[str], timeout: int, stdin_data: bytes | None = None, *,
                    stdout_limit: int = MAX_CHILD_STDOUT_BYTES,
                    cancel_event: asyncio.Event | None = None,
                    slot_held: bool = False):
    """Run one child in its own process group and always reap it.

    stdout is collected up to ``stdout_limit``; exceeding it kills the group and
    returns ``OUTPUT_OVERFLOW_RC``. stderr is kept only as a bounded tail.
    ``cancel_event`` kills the group when the HTTP client disconnects, and
    cancellation of this coroutine does the same.
    Returns (returncode, stdout, stderr, timed_out).
    """
    acquired = False
    if not slot_held:
        await _process_slots().acquire()
        acquired = True

    process = None
    pumps: list[asyncio.Task] = []
    try:
        try:
            process = await asyncio.create_subprocess_exec(
                *argv,
                stdin=asyncio.subprocess.PIPE if stdin_data is not None else asyncio.subprocess.DEVNULL,
                stdout=asyncio.subprocess.PIPE,
                stderr=asyncio.subprocess.PIPE,
                start_new_session=True,
            )
        except OSError as error:
            return -1, b"", str(error).encode("utf-8", errors="replace"), False

        pid = process.pid
        out = bytearray()
        err_tail = bytearray()
        overflowed = False

        async def pump_stdout() -> None:
            nonlocal overflowed
            assert process is not None and process.stdout is not None
            while True:
                chunk = await process.stdout.read(65536)
                if not chunk:
                    return
                if len(out) + len(chunk) > stdout_limit:
                    overflowed = True
                    _kill_group(pid)
                    return
                out.extend(chunk)

        async def pump_stderr() -> None:
            assert process is not None and process.stderr is not None
            while True:
                chunk = await process.stderr.read(65536)
                if not chunk:
                    return
                err_tail.extend(chunk)
                if len(err_tail) > MAX_STDERR_TAIL:
                    del err_tail[:len(err_tail) - MAX_STDERR_TAIL]

        async def feed_stdin() -> None:
            assert process is not None and process.stdin is not None
            try:
                process.stdin.write(stdin_data)
                await process.stdin.drain()
            except OSError:
                pass
            finally:
                process.stdin.close()

        pumps = [
            asyncio.create_task(pump_stdout()),
            asyncio.create_task(pump_stderr()),
        ]
        if stdin_data is not None:
            pumps.append(asyncio.create_task(feed_stdin()))

        if cancel_event is not None and cancel_event.is_set():
            _kill_group(pid)

        # Wait for the child, a disconnect, or the deadline - whichever first.
        wait_task = asyncio.create_task(process.wait())
        cancel_task = (asyncio.create_task(cancel_event.wait())
                       if cancel_event is not None else None)
        waiting = {wait_task} | ({cancel_task} if cancel_task else set())
        timed_out = False
        done, _ = await asyncio.wait(waiting, timeout=timeout,
                                     return_when=asyncio.FIRST_COMPLETED)
        if cancel_task is not None and cancel_task in done:
            _kill_group(pid)
        elif wait_task not in done:
            timed_out = True
            _kill_group(pid)
        if cancel_task is not None:
            cancel_task.cancel()

        try:
            async with asyncio.timeout(5):
                await asyncio.gather(wait_task, *pumps, return_exceptions=True)
        except TimeoutError:
            _kill_group(pid)
            await wait_task

        if overflowed:
            return OUTPUT_OVERFLOW_RC, bytes(out), bytes(err_tail), False
        return process.returncode, bytes(out), bytes(err_tail), timed_out
    finally:
        if process is not None and process.returncode is None:
            # Covers request cancellation/disconnect while the child runs.
            _kill_group(process.pid)
            with contextlib.suppress(Exception):
                await process.wait()
        for pump in pumps:
            pump.cancel()
        if acquired:
            _process_slots().release()


# --------------------------------------------------------------------------
# Input policy
# --------------------------------------------------------------------------

def validate_query(query: str) -> str | None:
    """Return an error message when the query is not allowed, else None."""
    query = (query or "").strip()
    if not query:
        return "query is required"
    if "\x00" in query:
        return "query contains a null byte"

    if _SEARCH_PREFIX.match(query):
        return None

    try:
        parsed = urlparse(query)
        if parsed.scheme not in ("http", "https"):
            return "only http and https URLs (or yt-dlp search queries) are allowed"

        host = parsed.hostname
        if not host:
            return "URL has no host"
        port = parsed.port or (443 if parsed.scheme == "https" else 80)
    except ValueError as error:
        return f"invalid URL: {error}"

    try:
        addresses = socket.getaddrinfo(host, port, proto=socket.IPPROTO_TCP)
    except socket.gaierror:
        # Let yt-dlp report the resolution failure; it is not a policy bypass.
        return None

    for address in addresses:
        ip = ipaddress.ip_address(address[4][0])
        if not ip.is_global:
            return f"destination {ip} is not a public address"

    return None


def _tiktok_extractor_args(query: str) -> list[str]:
    try:
        host = urlparse(query).hostname or ""
    except ValueError:
        host = ""
    if "tiktok" not in host:
        return []
    return ["--extractor-args",
            "tiktok:api_hostname=api16-normal-c-useast1a.tiktokv.com;app_info=7355728856979392262"]


def _common_ytdlp_args(query: str) -> list[str]:
    args = ["--quiet", "--no-warnings", "--no-progress"]
    if COOKIES_FILE and os.path.isfile(COOKIES_FILE):
        args += ["--cookies", COOKIES_FILE]
    args += _tiktok_extractor_args(query)
    return args


# --------------------------------------------------------------------------
# Probe
# --------------------------------------------------------------------------

def _parse_probe_entries(stdout: bytes) -> list[dict]:
    entries = []
    for line in stdout.splitlines():
        line = line.strip()
        if not line.startswith(b"{"):
            continue
        try:
            info = json.loads(line)
        except (json.JSONDecodeError, UnicodeDecodeError):
            continue
        if not isinstance(info, dict):
            continue
        entries.append({"index": len(entries) + 1, "info_json": line.decode("utf-8", errors="replace")})
    return entries


async def probe(query: str, max_entries: int,
                cancel_event: asyncio.Event | None = None) -> dict:
    max_entries = _parse_int(max_entries, 10, 1, MAX_PROBE_ENTRIES)
    argv = [
        YTDLP_BIN,
        *_common_ytdlp_args(query),
        "--simulate",
        "--dump-json",
        "--compat-options", "manifest-filesize-approx",
        "--max-downloads", str(max_entries),
        "--restrict-filenames",
        "--", query,
    ]
    rc, stdout, stderr, timed_out = await run_child(
        argv, DOWNLOAD_TIMEOUT, stdout_limit=MAX_PROBE_BYTES, cancel_event=cancel_event)
    if rc == OUTPUT_OVERFLOW_RC:
        raise MediaError(413, "probe output is too large", "")
    if timed_out:
        raise MediaError(504, f"probe timed out after {DOWNLOAD_TIMEOUT}s", _error_details(stderr))

    entries = _parse_probe_entries(stdout)
    # Defensive: `--max-downloads` is expected to cap the output, but do not
    # depend on yt-dlp's simulate branch for it - a probe that returns more
    # entries than requested would make the later /download exceed
    # MAX_DOWNLOAD_ENTRIES and fail with 413.
    entries = entries[:max_entries]
    if not entries and rc != 0:
        raise MediaError(502, f"yt-dlp exited with code {rc}", _error_details(stderr))
    if not entries:
        raise MediaError(502, "yt-dlp returned no entries", _error_details(stderr))

    return {"entries": entries}


# --------------------------------------------------------------------------
# Jobs
# --------------------------------------------------------------------------

@dataclass
class JobFile:
    index: int
    path: str
    size: int
    extension: str
    title: str | None
    format_id: str | None


@dataclass
class Job:
    job_id: str
    path: str
    created: float = field(default_factory=time.monotonic)
    files: list[JobFile] = field(default_factory=list)


_JOBS: dict[str, Job] = {}
_JOBS_LOCK = threading.Lock()


def _media_error_of(error: BaseException) -> MediaError | None:
    if isinstance(error, MediaError):
        return error
    if isinstance(error, BaseExceptionGroup):
        return next((item for item in error.exceptions if isinstance(item, MediaError)), None)
    return None


def _safe_extension(path: str) -> str:
    extension = os.path.splitext(path)[1].lstrip(".").lower()
    return extension if re.fullmatch(r"[a-z0-9]{1,8}", extension or "") else "bin"


async def _download_one(job_dir: str, item: dict,
                        cancel_event: asyncio.Event | None = None) -> JobFile:
    index = int(item["index"])
    info_json = item.get("info_json") or ""
    fmt = item.get("format") or ""
    merge_output_format = item.get("merge_output_format") or ""
    query = item.get("query") or ""
    if len(info_json.encode("utf-8")) > MAX_INFO_JSON_BYTES:
        raise MediaError(413, f"entry {index} metadata is too large")

    template = os.path.join(job_dir, f"dl_{index}_%(id)s.%(ext)s")
    argv = [
        YTDLP_BIN,
        *_common_ytdlp_args(query),
        "--load-info-json", "-",
        "--print", "after_move:filepath",
        "--format", fmt,
        # pin the container when the bot's picker has an opinion; before `--`, or it is a bare positional
        *(("--merge-output-format", merge_output_format) if merge_output_format else ()),
        "--playlist-items", str(index),
        "--max-downloads", "1",
        "--restrict-filenames",
        "--output", template,
        "--", query,
    ]
    rc, stdout, stderr, timed_out = await run_child(
        argv, DOWNLOAD_TIMEOUT, stdin_data=info_json.encode("utf-8"),
        stdout_limit=MAX_CHILD_STDOUT_BYTES, cancel_event=cancel_event)
    if rc == OUTPUT_OVERFLOW_RC:
        raise MediaError(502, "yt-dlp output exceeded the allowed size", _error_details(stderr))
    if timed_out:
        raise MediaError(504, f"download timed out after {DOWNLOAD_TIMEOUT}s", _error_details(stderr))

    # 101 means one or more downloads were aborted by --max-downloads (acceptable).
    if rc not in (0, 101):
        raise MediaError(502, f"yt-dlp exited with code {rc}", _error_details(stderr))

    job_root = os.path.realpath(job_dir)
    produced = None
    for line in reversed(stdout.decode("utf-8", errors="replace").splitlines()):
        candidate = line.strip()
        if not candidate:
            continue
        resolved = os.path.realpath(candidate)
        if resolved == job_root or resolved.startswith(job_root + os.sep):
            if os.path.isfile(resolved):
                produced = resolved
                break
    if produced is None:
        raise MediaError(502, "yt-dlp did not report a downloaded file", _error_details(stderr))

    extension = _safe_extension(produced)
    target = os.path.join(job_dir, f"f_{index}.{extension}")
    os.replace(produced, target)

    title = None
    format_id = None
    try:
        info = json.loads(info_json) if info_json else {}
        if isinstance(info, dict):
            title = info.get("title")
            format_id = info.get("format_id")
    except (json.JSONDecodeError, TypeError):
        pass

    return JobFile(
        index=index,
        path=target,
        size=os.path.getsize(target),
        extension=extension,
        title=title,
        format_id=format_id,
    )


async def start_download(query: str, items: list[dict],
                         cancel_event: asyncio.Event | None = None) -> dict:
    if not isinstance(items, list) or not items:
        raise MediaError(400, "entries are required")
    if len(items) > MAX_DOWNLOAD_ENTRIES:
        raise MediaError(413, f"at most {MAX_DOWNLOAD_ENTRIES} entries are allowed")

    prepared = []
    for item in items:
        if not isinstance(item, dict):
            raise MediaError(400, "each entry must be an object")
        try:
            index = int(item["index"])
        except (KeyError, TypeError, ValueError) as error:
            raise MediaError(400, "each entry needs an integer index") from error
        if index < 1:
            raise MediaError(400, "entry index must be positive")
        info_json = item.get("info_json") or ""
        fmt = item.get("format") or ""
        if not isinstance(info_json, str) or not isinstance(fmt, str):
            raise MediaError(400, "entry metadata and format must be strings")
        merge_output_format = item.get("merge_output_format")
        if merge_output_format in (None, ""):
            merge_output_format = None
        elif not isinstance(merge_output_format, str) or merge_output_format not in MERGE_OUTPUT_FORMATS:
            raise MediaError(
                400, f"merge_output_format must be one of: {', '.join(sorted(MERGE_OUTPUT_FORMATS))}")
        prepared.append({
            "index": index,
            "info_json": info_json,
            "format": fmt,
            "merge_output_format": merge_output_format,
            "query": query,
        })

    job_id = secrets.token_hex(16)
    job_dir = os.path.join(_jobs_dir(), job_id)
    os.makedirs(job_dir, exist_ok=True)

    # Per-job parallelism; _PROCESS_SLOTS caps the global number of children.
    parallelism = asyncio.Semaphore(max(1, min(DOWNLOAD_PARALLELISM, len(prepared))))

    async def limited(item: dict) -> JobFile:
        async with parallelism:
            return await _download_one(job_dir, item, cancel_event)

    try:
        async with asyncio.TaskGroup() as tasks:
            running = [tasks.create_task(limited(item)) for item in prepared]
        files = [task.result() for task in running]
    except BaseException as error:
        # TaskGroup cancels the siblings on the first failure, so no child can
        # keep writing into a job directory we are about to delete.
        await asyncio.to_thread(_remove_tree, job_dir)
        media = _media_error_of(error)
        if media is not None:
            raise media from None
        if isinstance(error, asyncio.CancelledError):
            raise
        raise MediaError(502, f"download failed: {error}") from error

    files.sort(key=lambda file: file.index)
    job = Job(job_id=job_id, path=job_dir, files=files)
    with _JOBS_LOCK:
        _JOBS[job_id] = job

    return {
        "job_id": job_id,
        "files": [
            {
                "index": file.index,
                "size": file.size,
                "extension": file.extension,
                "title": file.title,
                "format_id": file.format_id,
            }
            for file in files
        ],
    }


def get_job_file(job_id: str, index: int) -> JobFile | None:
    with _JOBS_LOCK:
        job = _JOBS.get(job_id)
        if job is None:
            return None
        for file in job.files:
            if file.index == index:
                return file
    return None


def open_job_file(job_id: str, index: int) -> tuple[JobFile, object] | None:
    """Open a manifest file while holding the job lock.

    Prevents a concurrent DELETE/reaper from removing the path between the
    existence check and the open, which would truncate the response.
    """
    with _JOBS_LOCK:
        job = _JOBS.get(job_id)
        if job is None:
            return None
        for file in job.files:
            if file.index != index:
                continue
            try:
                handle = open(file.path, "rb")
            except OSError:
                return None
            return file, handle
    return None


def delete_job(job_id: str) -> bool:
    with _JOBS_LOCK:
        job = _JOBS.pop(job_id, None)
    if job is None:
        return False
    _remove_tree(job.path)
    return True


def _remove_tree(path: str) -> None:
    try:
        shutil.rmtree(path, ignore_errors=True)
    except OSError:
        pass


def _reap_jobs_sync(now: float) -> int:
    with _JOBS_LOCK:
        expired = [job_id for job_id, job in _JOBS.items() if now - job.created > JOB_TTL_SECONDS]
        jobs = [_JOBS.pop(job_id) for job_id in expired]

    for job in jobs:
        _remove_tree(job.path)

    # Leftover encode scratch from a crashed request. Active directories are
    # never reaped, and the TTL is longer than the maximum operation duration.
    tmp = _tmp_dir()
    if os.path.isdir(tmp):
        for name in os.listdir(tmp):
            path = os.path.join(tmp, name)
            with _ACTIVE_SCRATCH_LOCK:
                if path in _ACTIVE_SCRATCH:
                    continue
            try:
                if now - os.path.getmtime(path) > SCRATCH_TTL_SECONDS:
                    _remove_tree(path)
            except OSError:
                pass
    return len(jobs)


async def reap_jobs(now: float | None = None) -> int:
    return await asyncio.to_thread(_reap_jobs_sync, time.monotonic() if now is None else now)


def clear_work_on_startup() -> None:
    """Jobs only live in memory, so nothing from a previous run is usable."""
    for directory in (_jobs_dir(), _tmp_dir()):
        if os.path.isdir(directory):
            for name in os.listdir(directory):
                _remove_tree(os.path.join(directory, name))
        else:
            os.makedirs(directory, exist_ok=True)


# --------------------------------------------------------------------------
# Compression
# --------------------------------------------------------------------------

def _compression_args(method: str, input_path: str, output_path: str, passlog: str,
                      crf: int, audio_kbps: int) -> list[list[str]]:
    if method == "vp9":
        pass1 = [
            FFMPEG_BIN, "-nostdin", "-i", input_path,
            "-c:v", "libvpx-vp9", "-b:v", "0", "-row-mt", "1",
            "-crf", str(crf), "-passlogfile", passlog,
            "-pass", "1", "-an", "-f", "null", "-",
        ]
        pass2 = [
            FFMPEG_BIN, "-nostdin", "-i", input_path,
            "-c:v", "libvpx-vp9", "-b:v", "0", "-row-mt", "1",
            "-crf", str(crf), "-passlogfile", passlog,
            "-pass", "2", "-c:a", "libopus", "-b:a", f"{audio_kbps}k",
            "-speed", "2", "-f", "webm", output_path,
        ]
        return [pass1, pass2]

    if method == "av1":
        return [[
            FFMPEG_BIN, "-nostdin", "-i", input_path,
            "-c:v", "libsvtav1", "-c:a", "libopus", "-b:a", f"{audio_kbps}k",
            "-crf", str(crf), "-g", "180",
            "-svtav1-params",
            "fast-decode=2:tune=0:enable-overlays=1:film-grain=0:lookahead=120:scd=1",
            "-preset", "4", "-vf", "mpdecimate",
            "-movflags", "+faststart", "-pix_fmt", "yuv420p10le",
            output_path,
        ]]

    raise MediaError(400, f"unsupported compression method: {method}")


async def run_compression(input_path: str, output_path: str, method: str, crf: int,
                          audio_kbps: int, cancel_event: asyncio.Event | None = None,
                          slot_held: bool = False, deadline: float | None = None) -> None:
    passlog = os.path.join(os.path.dirname(input_path), "ffmpeg_pass")
    # One deadline covers the upload and every pass; VP9's two passes must not
    # each get a full timeout, or a request can occupy a slot for twice as long.
    deadline = deadline if deadline is not None else time.monotonic() + COMPRESS_TIMEOUT
    for argv in _compression_args(method, input_path, output_path, passlog, crf, audio_kbps):
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise MediaError(504, f"ffmpeg exceeded the {COMPRESS_TIMEOUT}s compression deadline")
        rc, _stdout, stderr, timed_out = await run_child(
            argv, int(remaining), cancel_event=cancel_event, slot_held=slot_held)
        if rc == OUTPUT_OVERFLOW_RC:
            raise MediaError(422, "ffmpeg output exceeded the allowed size", _error_details(stderr))
        if timed_out:
            raise MediaError(504, f"ffmpeg exceeded the {COMPRESS_TIMEOUT}s compression deadline",
                             _error_details(stderr))
        if rc != 0:
            raise MediaError(422, f"ffmpeg exited with code {rc}", _error_details(stderr))


# --------------------------------------------------------------------------
# Image normalization
# --------------------------------------------------------------------------

async def probe_image(input_path: str, deadline: float, slot_held: bool = False) -> tuple[int, int, int]:
    """(width, height, frame_count) from ffprobe; a frame count of 0 means "did not finish".

    The caller already knows whether the file is animated from its own header walk; this count
    only feeds the sentence the model reads, so it is best effort and bounded rather than a reason
    to fail a request.
    """
    argv = [
        FFPROBE_BIN, "-v", "error", "-select_streams", "v:0",
        "-show_entries", "stream=width,height", "-of", "json",
        input_path,
    ]
    rc, stdout, stderr, timed_out = await run_child(argv, int(max(1, deadline - time.monotonic())),
                                                  slot_held=slot_held)
    if timed_out:
        raise MediaError(504, "ffprobe exceeded the image deadline", _error_details(stderr))
    if rc != 0:
        raise MediaError(422, f"ffprobe exited with code {rc}", _error_details(stderr))

    try:
        stream = json.loads(stdout)["streams"][0]
        width = int(stream["width"])
        height = int(stream["height"])
    except (ValueError, KeyError, IndexError, TypeError) as error:
        raise MediaError(422, "ffprobe reported no usable image stream") from error

    count_argv = [
        FFPROBE_BIN, "-v", "error", "-select_streams", "v:0", "-count_frames",
        "-show_entries", "stream=nb_read_frames", "-of", "json",
        input_path,
    ]
    count_deadline = min(deadline, time.monotonic() + FRAME_COUNT_TIMEOUT)
    rc, stdout, _stderr, timed_out = await run_child(
        count_argv, int(max(1, count_deadline - time.monotonic())), slot_held=slot_held)

    frames = 0
    if rc == 0 and not timed_out:
        try:
            frames = int(json.loads(stdout)["streams"][0].get("nb_read_frames") or 0)
        except (ValueError, KeyError, IndexError, TypeError):
            frames = 0

    return width, height, frames


def _scale_filter(max_dimension: int) -> str:
    """Fit inside a max_dimension square without upscaling or changing the aspect ratio."""
    return (f"scale=w='min(iw,{max_dimension})':h='min(ih,{max_dimension})'"
            ":force_original_aspect_ratio=decrease")


async def run_image_normalize(input_path: str, output_path: str, max_dimension: int, fmt: str,
                             cancel_event: asyncio.Event | None = None, slot_held: bool = False,
                             deadline: float | None = None) -> None:
    """Scale a still image to fit ``max_dimension`` and encode it as ``fmt``.

    ``-frames:v 1`` is what turns an animation into its first frame. The filter only ever
    shrinks: an image already inside the box keeps its pixels.
    """
    if fmt not in ("png", "jpeg"):
        raise MediaError(400, f"unsupported image format: {fmt}")

    deadline = deadline if deadline is not None else time.monotonic() + IMAGE_TIMEOUT
    pix_fmt = "rgba" if fmt == "png" else "yuvj420p"
    argv = [
        FFMPEG_BIN, "-nostdin", "-v", "error", "-y", "-i", input_path,
        "-map_metadata", "-1", "-frames:v", "1", "-vf", _scale_filter(max_dimension),
        "-pix_fmt", pix_fmt,
    ]
    if fmt == "jpeg":
        argv += ["-q:v", "3"]
    argv.append(output_path)

    remaining = deadline - time.monotonic()
    if remaining <= 0:
        raise MediaError(504, f"ffmpeg exceeded the {IMAGE_TIMEOUT}s image deadline")

    rc, _stdout, stderr, timed_out = await run_child(
        argv, int(remaining), cancel_event=cancel_event, slot_held=slot_held)
    if rc == OUTPUT_OVERFLOW_RC:
        raise MediaError(422, "ffmpeg output exceeded the allowed size", _error_details(stderr))
    if timed_out:
        raise MediaError(504, f"ffmpeg exceeded the {IMAGE_TIMEOUT}s image deadline",
                         _error_details(stderr))
    if rc != 0:
        raise MediaError(422, f"ffmpeg exited with code {rc}", _error_details(stderr))


def _parse_int(value, default: int, minimum: int, maximum: int) -> int:
    try:
        parsed = int(value)
    except (TypeError, ValueError):
        return default
    return max(minimum, min(parsed, maximum))


async def _reaper_loop() -> None:
    while True:
        await asyncio.sleep(30)
        try:
            await reap_jobs()
        except Exception as error:  # noqa: BLE001 - a reaper failure must not stop the loop
            log(f"reaper error: {error!r}")


