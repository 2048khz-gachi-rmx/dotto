import asyncio
import concurrent.futures
import http.client
import importlib.util
import os
import pathlib
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from unittest import mock

import uvicorn

ROOT = pathlib.Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
import worker  # noqa: E402 - server.py imports it by name

SPEC = importlib.util.spec_from_file_location("media_worker_server", ROOT / "server.py")
server = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(server)


class ServerTestBase(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="media-worker-test-")
        worker.WORK_ROOT = self.tmp
        with worker._JOBS_LOCK:
            worker._JOBS.clear()
        config = uvicorn.Config(server.app, host="127.0.0.1", port=0,
                                log_level="critical")
        self.uvicorn = uvicorn.Server(config)
        self.thread = threading.Thread(target=self.uvicorn.run, daemon=True)
        self.thread.start()
        for _ in range(200):
            if self.uvicorn.started:
                break
            time.sleep(0.02)
        self.assertTrue(self.uvicorn.started, "uvicorn did not start")
        self.port = self.uvicorn.servers[0].sockets[0].getsockname()[1]
        self.loop = worker._SLOTS_LOOP

    def tearDown(self):
        self.uvicorn.should_exit = True
        self.thread.join(timeout=5)
        self.assertFalse(self.thread.is_alive())
        with worker._JOBS_LOCK:
            worker._JOBS.clear()
        shutil.rmtree(self.tmp, ignore_errors=True)

    def on_loop(self, coro):
        """Run a coroutine on the server's event loop (semaphores are loop-bound)."""
        return asyncio.run_coroutine_threadsafe(coro, self.loop).result(timeout=10)

    @staticmethod
    async def release(semaphore):
        semaphore.release()

    def request(self, method, path, body=None, headers=None):
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=10)
        request_headers = dict(headers or {})
        connection.request(method, path, body=body, headers=request_headers)
        response = connection.getresponse()
        data = response.read()
        status = response.status
        # uvicorn sends lowercase header names.
        response_headers = {key.lower(): value for key, value in response.getheaders()}
        connection.close()
        return status, data, response_headers


class PingTests(ServerTestBase):
    def test_ping(self):
        status, data, _headers = self.request("GET", "/ping")
        self.assertEqual(status, 200)
        self.assertIn(b'"status"', data)


class UrlPolicyTests(unittest.TestCase):
    def test_search_queries_are_allowed(self):
        for query in (
            "ytsearch:funny cats",
            "scsearch:something",
            "ytsearch5:something",
            "ytsearchall:something",
            "scsearchall:something",
        ):
            self.assertIsNone(worker.validate_query(query), query)

    def test_unsupported_search_syntax_is_rejected(self):
        for query in ("ytsearchdate:cats", "ytsearch001:cats", "ytsearch0:cats"):
            self.assertIsNotNone(worker.validate_query(query), query)

    def test_unsupported_schemes_are_rejected(self):
        for query in ("file:///etc/passwd", "ftp://example.com/x", "data:text/plain,x"):
            self.assertIsNotNone(worker.validate_query(query), query)

    def test_empty_query_is_rejected(self):
        self.assertIsNotNone(worker.validate_query("   "))

    def test_malformed_urls_are_rejected_without_raising(self):
        for query in ("http://[::1", "https://example.com:99999/v", "https://example.com/\x00"):
            self.assertIsNotNone(worker.validate_query(query), query)

    def test_private_destinations_are_rejected(self):
        with mock.patch("socket.getaddrinfo", return_value=[
            (2, 1, 6, "", ("10.0.0.5", 5999)),
        ]):
            self.assertIsNotNone(worker.validate_query("http://postgres:5999/"))

        with mock.patch("socket.getaddrinfo", return_value=[
            (2, 1, 6, "", ("169.254.169.254", 80)),
        ]):
            self.assertIsNotNone(worker.validate_query("http://metadata/"))

        with mock.patch("socket.getaddrinfo", return_value=[
            (2, 1, 6, "", ("127.0.0.1", 8080)),
        ]):
            self.assertIsNotNone(worker.validate_query("http://localhost:8080/"))

    def test_public_destination_is_allowed(self):
        with mock.patch("socket.getaddrinfo", return_value=[
            (2, 1, 6, "", ("93.184.216.34", 443)),
        ]):
            self.assertIsNone(worker.validate_query("https://example.com/video"))


class ProbeTests(unittest.IsolatedAsyncioTestCase):
    async def test_probe_parses_json_lines(self):
        fake_stdout = b'{"title":"one"}\n{"title":"two"}\nnot json\n'
        with mock.patch.object(worker, "run_child", return_value=(0, fake_stdout, b"", False)):
            result = await worker.probe("ytsearch:cats", 5)
        self.assertEqual([entry["index"] for entry in result["entries"]], [1, 2])
        self.assertIn('"title":"two"', result["entries"][1]["info_json"])

    async def test_probe_truncates_entries_beyond_max(self):
        # `--max-downloads` normally caps this; the server must not depend on
        # yt-dlp's simulate branch for the cap, because a probe that exceeds
        # max_entries would make the subsequent /download fail with 413.
        fake_stdout = b'{"title":"one"}\n{"title":"two"}\n{"title":"three"}\n'
        with mock.patch.object(worker, "run_child", return_value=(0, fake_stdout, b"", False)):
            result = await worker.probe("ytsearch:cats", 2)
        self.assertEqual([entry["index"] for entry in result["entries"]], [1, 2])

    async def test_probe_without_entries_reports_failure(self):
        with mock.patch.object(worker, "run_child", return_value=(1, b"", b"boom", False)):
            with self.assertRaises(worker.MediaError) as raised:
                await worker.probe("https://example.com/x", 1)
        self.assertEqual(raised.exception.status, 502)
        self.assertIn("boom", raised.exception.details)


class ProbeEndpointTests(ServerTestBase):
    def test_probe_endpoint_rejects_internal_urls(self):
        status, data, _headers = self.request(
            "POST", "/probe",
            body=b'{"query":"file:///etc/passwd","max_entries":1}',
            headers={"Content-Type": "application/json"},
        )
        self.assertEqual(status, 400)
        self.assertIn(b"http", data)

    def test_probe_endpoint_returns_parsed_entries(self):
        fake_stdout = b'{"title":"one"}\n{"title":"two"}\n'
        with mock.patch.object(worker, "run_child", return_value=(0, fake_stdout, b"", False)):
            status, data, _headers = self.request(
                "POST", "/probe", body=b'{"query":"ytsearch:cats","max_entries":2}',
                headers={"Content-Type": "application/json"})
        self.assertEqual(status, 200)
        self.assertIn(b'"info_json"', data)


class JobTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="media-worker-jobs-")
        worker.WORK_ROOT = self.tmp
        with worker._JOBS_LOCK:
            worker._JOBS.clear()
        os.makedirs(worker._jobs_dir(), exist_ok=True)
        os.makedirs(worker._tmp_dir(), exist_ok=True)

    def tearDown(self):
        with worker._JOBS_LOCK:
            worker._JOBS.clear()
        shutil.rmtree(self.tmp, ignore_errors=True)

    async def _fake_download(self, job_dir, item, _cancel_event=None):
        path = os.path.join(job_dir, f"f_{item['index']}.mp4")
        with open(path, "wb") as sink:
            sink.write(b"media")
        return worker.JobFile(
            index=item["index"], path=path, size=5,
            extension="mp4", title="Title", format_id="18",
        )

    async def test_job_stream_manifest_and_delete(self):
        with mock.patch.object(worker, "_download_one", side_effect=self._fake_download):
            job = await worker.start_download("https://example.com/v", [
                {"index": 1, "info_json": '{"title":"Title"}', "format": "18"},
                {"index": 2, "info_json": '{"title":"Title"}', "format": "18"},
            ])
        self.assertEqual([file["index"] for file in job["files"]], [1, 2])
        self.assertEqual(worker.get_job_file(job["job_id"], 2).size, 5)
        self.assertTrue(os.path.isdir(os.path.join(worker._jobs_dir(), job["job_id"])))

        self.assertTrue(worker.delete_job(job["job_id"]))
        self.assertIsNone(worker.get_job_file(job["job_id"], 1))
        self.assertFalse(os.path.exists(os.path.join(worker._jobs_dir(), job["job_id"])))
        self.assertFalse(worker.delete_job(job["job_id"]))

    async def test_failed_download_cleans_up_the_job(self):
        async def fail(job_dir, item, _cancel_event=None):
            raise worker.MediaError(502, "yt-dlp exploded")

        with mock.patch.object(worker, "_download_one", side_effect=fail):
            with self.assertRaises(worker.MediaError) as raised:
                await worker.start_download("https://example.com/v", [
                    {"index": 1, "info_json": "{}", "format": "18"},
                ])
        self.assertEqual(raised.exception.message, "yt-dlp exploded")
        self.assertEqual(os.listdir(worker._jobs_dir()), [])

    async def test_download_pins_the_picked_container(self):
        job_dir = os.path.join(self.tmp, "pinned")
        os.makedirs(job_dir)
        captured = {}

        async def fake_run(argv, *_args, **_kwargs):
            captured["argv"] = argv
            path = os.path.join(job_dir, "dl_1_abc.mp4")
            with open(path, "wb") as sink:
                sink.write(b"media")
            return 0, path.encode() + b"\n", b"", False

        with mock.patch.object(worker, "run_child", side_effect=fake_run):
            file = await worker._download_one(job_dir, {
                "index": 1, "info_json": "{}", "format": "137+251",
                "merge_output_format": "mp4", "query": "https://example.com/v",
            })

        argv = captured["argv"]
        self.assertIn("--merge-output-format", argv)
        self.assertEqual(argv[argv.index("--merge-output-format") + 1], "mp4")
        # `--` ends option parsing, so the flag must come before it
        self.assertLess(argv.index("--merge-output-format"), argv.index("--"))
        self.assertEqual(file.extension, "mp4")

    async def test_download_leaves_the_container_to_ytdlp_by_default(self):
        job_dir = os.path.join(self.tmp, "default")
        os.makedirs(job_dir)
        captured = {}

        async def fake_run(argv, *_args, **_kwargs):
            captured["argv"] = argv
            path = os.path.join(job_dir, "dl_1_abc.mkv")
            with open(path, "wb") as sink:
                sink.write(b"media")
            return 0, path.encode() + b"\n", b"", False

        with mock.patch.object(worker, "run_child", side_effect=fake_run):
            await worker._download_one(job_dir, {
                "index": 1, "info_json": "{}", "format": "137+251",
                "query": "https://example.com/v",
            })

        self.assertNotIn("--merge-output-format", captured["argv"])

    async def test_merge_output_format_reaches_the_download(self):
        seen = {}

        async def fake(job_dir, item, _cancel_event=None):
            seen.update(item)
            return await self._fake_download(job_dir, item)

        with mock.patch.object(worker, "_download_one", side_effect=fake):
            await worker.start_download("https://example.com/v", [
                {"index": 1, "info_json": "{}", "format": "137+251",
                 "merge_output_format": "mp4"},
            ])

        self.assertEqual(seen["merge_output_format"], "mp4")

    async def test_start_download_rejects_an_unknown_container(self):
        with self.assertRaises(worker.MediaError) as raised:
            await worker.start_download("https://example.com/v", [
                {"index": 1, "info_json": "{}", "format": "18",
                 "merge_output_format": "avi"},
            ])
        self.assertEqual(raised.exception.status, 400)
        self.assertEqual(os.listdir(worker._jobs_dir()), [])

    async def test_expired_job_is_reaped(self):
        with mock.patch.object(worker, "_download_one", side_effect=self._fake_download):
            job = await worker.start_download("https://example.com/v", [
                {"index": 1, "info_json": "{}", "format": "18"},
            ])
        expired_at = time.monotonic() + worker.JOB_TTL_SECONDS + 1
        self.assertEqual(await worker.reap_jobs(expired_at), 1)
        self.assertIsNone(worker.get_job_file(job["job_id"], 1))

    def test_startup_clears_previous_jobs(self):
        leftover = os.path.join(worker._jobs_dir(), "old")
        os.makedirs(leftover)
        worker.clear_work_on_startup()
        self.assertFalse(os.path.exists(leftover))


class CompressionTests(unittest.IsolatedAsyncioTestCase):
    def test_method_argv(self):
        vp9 = worker._compression_args("vp9", "/in", "/out.webm", "/pass", 35, 64)
        self.assertEqual(len(vp9), 2)
        self.assertIn("libvpx-vp9", vp9[0])
        av1 = worker._compression_args("av1", "/in", "/out.mp4", "/pass", 38, 64)
        self.assertEqual(len(av1), 1)
        self.assertIn("libsvtav1", av1[0])

    def test_unknown_method_is_rejected(self):
        with self.assertRaises(worker.MediaError) as raised:
            worker._compression_args("h264", "/in", "/out", "/pass", 20, 64)
        self.assertEqual(raised.exception.status, 400)

    async def test_failed_encode_reports_details(self):
        with tempfile.TemporaryDirectory() as tmp:
            input_path = os.path.join(tmp, "input")
            open(input_path, "wb").close()
            with mock.patch.object(worker, "run_child", return_value=(1, b"", b"decode error", False)):
                with self.assertRaises(worker.MediaError) as raised:
                    await worker.run_compression(input_path, os.path.join(tmp, "out.webm"),
                                                 "vp9", 35, 64)
        self.assertEqual(raised.exception.status, 422)
        self.assertIn("decode error", raised.exception.details)

    async def test_timeout_kills_the_process_group(self):
        started = time.monotonic()
        rc, _stdout, _stderr, timed_out = await worker.run_child(
            [sys.executable, "-c", "import time; time.sleep(5)"], timeout=0.2)
        self.assertTrue(timed_out)
        self.assertNotEqual(rc, 0)
        self.assertLess(time.monotonic() - started, 5)

    async def test_stdout_overflow_kills_the_child(self):
        rc, stdout, _stderr, _timed_out = await worker.run_child(
            [sys.executable, "-c", "import sys; sys.stdout.write('x' * 100000)"],
            timeout=5, stdout_limit=1024)
        self.assertEqual(rc, worker.OUTPUT_OVERFLOW_RC)
        self.assertLessEqual(len(stdout), 1024)

    async def test_cancel_event_kills_the_process_group(self):
        cancel = asyncio.Event()
        cancel.set()
        started = time.monotonic()
        await worker.run_child(
            [sys.executable, "-c", "import time; time.sleep(5)"],
            timeout=5, cancel_event=cancel)
        self.assertLess(time.monotonic() - started, 5)

    async def test_cancelled_request_kills_the_process_group(self):
        started = time.monotonic()
        task = asyncio.create_task(worker.run_child(
            [sys.executable, "-c", "import time; time.sleep(5)"], timeout=30))
        await asyncio.sleep(0.3)
        task.cancel()
        with self.assertRaises(asyncio.CancelledError):
            await task
        self.assertLess(time.monotonic() - started, 5)


class JobFileEndpointTests(ServerTestBase):
    def _make_job(self, job_id, count=1, file_size=None):
        job_dir = os.path.join(worker._jobs_dir(), job_id)
        os.makedirs(job_dir)
        files = []
        for index in range(1, count + 1):
            path = os.path.join(job_dir, f"f_{index}.mp4")
            data = (f"12345-{index}".encode() if file_size is None
                    else b"x" * file_size)
            with open(path, "wb") as sink:
                sink.write(data)
            files.append(worker.JobFile(index=index, path=path, size=len(data),
                                        extension="mp4", title="t", format_id="18"))
        with worker._JOBS_LOCK:
            worker._JOBS[job_id] = worker.Job(job_id=job_id, path=job_dir, files=files)

    def test_file_streams_with_content_length(self):
        self._make_job("job123")

        status, data, headers = self.request("GET", "/jobs/job123/files/1")
        self.assertEqual(status, 200)
        self.assertEqual(data, b"12345-1")
        self.assertEqual(headers["content-length"], "7")

        status, _data, _headers = self.request("GET", "/jobs/job123/files/2")
        self.assertEqual(status, 404)

    def test_missing_job_is_404(self):
        status, _data, _headers = self.request("GET", "/jobs/nope/files/1")
        self.assertEqual(status, 404)

    def test_many_files_can_be_streamed_concurrently(self):
        # The old threaded server only had 12 workers: opening every file of a
        # job at once starved the pool. ASGI streams them all concurrently.
        count = 24
        self._make_job("many", count)
        with concurrent.futures.ThreadPoolExecutor(max_workers=count) as pool:
            results = list(pool.map(
                lambda index: self.request("GET", f"/jobs/many/files/{index}"),
                range(1, count + 1)))
        for index, (status, data, headers) in enumerate(results, start=1):
            self.assertEqual(status, 200, index)
            self.assertEqual(data, f"12345-{index}".encode())
            self.assertEqual(headers["content-length"], str(len(data)))

    def test_stalled_file_stream_times_out_and_releases_the_request(self):
        real_timeout = worker.HTTP_IDLE_TIMEOUT
        worker.HTTP_IDLE_TIMEOUT = 1
        self._make_job("stalled", file_size=16 * 1024 * 1024)
        client = socket.create_connection(("127.0.0.1", self.port), timeout=10)
        try:
            client.sendall(
                b"GET /jobs/stalled/files/1 HTTP/1.1\r\nHost: localhost\r\n\r\n")
            for _ in range(200):
                if server.app.active == 1:
                    break
                time.sleep(0.02)
            self.assertEqual(server.app.active, 1)
            # Do not read the response: the server's transport eventually
            # applies backpressure and the per-send deadline must close it.
            for _ in range(200):
                if server.app.active == 0:
                    break
                time.sleep(0.02)
            self.assertEqual(server.app.active, 0)
        finally:
            client.close()
            worker.HTTP_IDLE_TIMEOUT = real_timeout

    def test_delete_job_is_204_without_content_length(self):
        self._make_job("job-del")

        status, _data, headers = self.request("DELETE", "/jobs/job-del")

        self.assertEqual(status, 204)
        # RFC 7230: a 204 has no body, so it must not carry Content-Length.
        self.assertNotIn("content-length", headers)
        with worker._JOBS_LOCK:
            self.assertNotIn("job-del", worker._JOBS)
        self.assertFalse(os.path.exists(os.path.join(worker._jobs_dir(), "job-del")))

    def test_request_admission_cap_returns_busy_but_ping_stays_healthy(self):
        server.app.limit = 1
        stalled = socket.create_connection(("127.0.0.1", self.port), timeout=10)
        try:
            # Hold one request in its body read. Unlike a completed /ping, this
            # keeps an admission slot occupied while we make more requests.
            stalled.sendall(
                b"PUT /compress?method=vp9 HTTP/1.1\r\n"
                b"Host: localhost\r\nContent-Length: 100\r\n\r\nx")
            time.sleep(0.1)

            status, _data, _headers = self.request("GET", "/ping")
            self.assertEqual(status, 200)

            status, data, headers = self.request(
                "POST", "/probe", body=b'{"query":"ytsearch:cats"}')
            self.assertEqual(status, 503)
            self.assertIn(b"busy", data)
            self.assertEqual(headers["connection"], "close")
        finally:
            stalled.close()
            server.app.limit = worker.MAX_CONCURRENT_REQUESTS


class CompressEndpointTests(ServerTestBase):
    def test_compression_streams_output_and_sizes(self):
        async def fake_compress(input_path, output_path, method, crf, audio_kbps, **_kwargs):
            self.assertEqual(method, "vp9")
            self.assertEqual(crf, 40)
            with open(output_path, "wb") as sink:
                sink.write(b"encoded")
            return None

        with mock.patch.object(worker, "run_compression", side_effect=fake_compress):
            status, data, headers = self.request(
                "PUT", "/compress?method=vp9&crf=40&audio_bitrate_kbps=64",
                body=b"inputbytes",
                headers={"Content-Type": "application/octet-stream"},
            )

        self.assertEqual(status, 200)
        self.assertEqual(data, b"encoded")
        self.assertEqual(headers["x-original-size"], "10")
        self.assertEqual(headers["x-compressed-size"], "7")
        self.assertEqual(headers["x-extension"], "webm")

    def test_unknown_method_is_rejected_before_reading_the_body(self):
        status, _data, _headers = self.request(
            "PUT", "/compress?method=h264", body=b"x")
        self.assertEqual(status, 400)

    @staticmethod
    async def fake_compress(input_path, output_path, method, crf, audio_kbps, **_kwargs):
        with open(output_path, "wb") as sink:
            sink.write(b"encoded")
        return None

    def _swap_slots(self, capacity=1):
        real = worker._PROCESS_SLOTS
        worker._PROCESS_SLOTS = asyncio.Semaphore(capacity)
        return real

    def test_saturated_worker_rejects_compression_as_busy(self):
        real_slots = self._swap_slots(capacity=1)
        real_wait = worker.COMPRESS_QUEUE_WAIT
        worker.COMPRESS_QUEUE_WAIT = 0
        self.on_loop(worker._PROCESS_SLOTS.acquire())
        try:
            status, data, _headers = self.request(
                "PUT", "/compress?method=vp9", body=b"x")
            self.assertEqual(status, 503)
            self.assertIn(b"busy", data)
        finally:
            self.on_loop(self.release(worker._PROCESS_SLOTS))
            worker.COMPRESS_QUEUE_WAIT = real_wait
            worker._PROCESS_SLOTS = real_slots

    def test_saturated_worker_waits_for_a_freed_slot(self):
        real_slots = self._swap_slots(capacity=1)
        real_wait = worker.COMPRESS_QUEUE_WAIT
        worker.COMPRESS_QUEUE_WAIT = 10
        sem = worker._PROCESS_SLOTS
        self.on_loop(sem.acquire())

        def release_soon():
            time.sleep(0.3)
            self.on_loop(self.release(sem))

        releaser = threading.Thread(target=release_soon)
        releaser.start()

        try:
            with mock.patch.object(worker, "run_compression", side_effect=self.fake_compress):
                status, data, _headers = self.request(
                    "PUT", "/compress?method=vp9",
                    body=b"inputbytes",
                    headers={"Content-Type": "application/octet-stream"})
            self.assertEqual(status, 200)
            self.assertEqual(data, b"encoded")
        finally:
            releaser.join(timeout=5)
            worker.COMPRESS_QUEUE_WAIT = real_wait
            worker._PROCESS_SLOTS = real_slots

    def test_compression_cleans_up_scratch_after_streaming(self):
        with mock.patch.object(worker, "run_compression", side_effect=self.fake_compress):
            status, _data, _headers = self.request(
                "PUT", "/compress?method=av1", body=b"inputbytes")
        self.assertEqual(status, 200)
        # Cleanup runs as the response finishes, just after the last body
        # chunk reaches the client.
        for _ in range(100):
            if not os.listdir(worker._tmp_dir()):
                break
            time.sleep(0.02)
        self.assertEqual(os.listdir(worker._tmp_dir()), [])
        with worker._ACTIVE_SCRATCH_LOCK:
            self.assertEqual(worker._ACTIVE_SCRATCH, set())


class ImageArgumentsTests(unittest.TestCase):
    def test_scale_filter_only_shrinks(self):
        args = worker._scale_filter(1024)
        self.assertIn("min(iw,1024)", args)
        self.assertIn("force_original_aspect_ratio=decrease", args)


@unittest.skipUnless(shutil.which(worker.FFMPEG_BIN) and shutil.which(worker.FFPROBE_BIN),
                     "needs a real ffmpeg/ffprobe")
class ImageFfmpegTests(unittest.TestCase):
    """The filters and flags themselves, run for real. CI has no ffmpeg, so these skip there."""

    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="media-worker-image-")
        self.addCleanup(shutil.rmtree, self.tmp, True)

    def _generate(self, name, source, **kwargs):
        path = os.path.join(self.tmp, name)
        argv = [worker.FFMPEG_BIN, "-v", "error", "-y", "-f", "lavfi", "-i", source]
        for key, value in kwargs.items():
            argv += [f"-{key}", str(value)]
        argv.append(path)
        subprocess.run(argv, check=True)
        return path

    def test_probe_reports_animation_and_frames(self):
        first, second = 1, 2
        gif = self._generate("anim.gif", "testsrc=size=48x32:rate=5", t=first)

        width, height, frames = asyncio.run(
            worker.probe_image(gif, time.monotonic() + worker.IMAGE_TIMEOUT))

        self.assertEqual((width, height), (48, 32))
        self.assertGreater(frames, 2, "an animated GIF must report more than one frame")

    def test_normalize_scales_down_to_the_box(self):
        png = self._generate("big.png", "testsrc=size=1200x900:rate=1", frames=1)
        output = os.path.join(self.tmp, "out.png")

        asyncio.run(worker.run_image_normalize(png, output, 512, "png"))

        width, height, _frames = asyncio.run(
            worker.probe_image(output, time.monotonic() + worker.IMAGE_TIMEOUT))
        self.assertEqual(width, 512)
        self.assertEqual(height, 384)

    def test_normalize_takes_only_the_first_frame_of_an_animation(self):
        gif = self._generate("anim.gif", "testsrc=size=64x64:rate=5", t=1)
        output = os.path.join(self.tmp, "frame.png")

        asyncio.run(worker.run_image_normalize(gif, output, 2048, "png"))

        _w, _h, frames = asyncio.run(
            worker.probe_image(output, time.monotonic() + worker.IMAGE_TIMEOUT))
        self.assertEqual(frames, 1)

    def test_normalize_never_upscales(self):
        small = self._generate("small.png", "testsrc=size=40x30:rate=1", frames=1)
        output = os.path.join(self.tmp, "small-out.png")

        asyncio.run(worker.run_image_normalize(small, output, 2048, "png"))

        width, height, _frames = asyncio.run(
            worker.probe_image(output, time.monotonic() + worker.IMAGE_TIMEOUT))
        self.assertEqual((width, height), (40, 30))


def _png(width: int, height: int) -> bytes:
    """A PNG at the given header dimensions and one colour; the handler only needs real bytes."""
    import struct
    import zlib

    def chunk(tag: bytes, payload: bytes) -> bytes:
        return (struct.pack(">I", len(payload)) + tag + payload
                + struct.pack(">I", zlib.crc32(tag + payload) & 0xFFFFFFFF))

    ihdr = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    raw = b"".join(b"\x00" + b"\x00\x00\x00\x00" * width for _ in range(height))
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr)
            + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b""))


class ImageNormalizeEndpointTests(ServerTestBase):
    @staticmethod
    def fake_normalize(input_path, output_path, max_dimension, fmt, **_kwargs):
        with open(output_path, "wb") as sink:
            sink.write(b"still")

    def test_streams_the_normalized_image_with_animation_headers(self):
        calls = {}

        async def fake_probe(input_path, deadline, slot_held=False):
            calls["probed"] = True
            return 64, 32, 12

        with mock.patch.object(worker, "probe_image", side_effect=fake_probe), \
                mock.patch.object(worker, "run_image_normalize", side_effect=self.fake_normalize):
            status, data, headers = self.request(
                "PUT", "/image/normalize?max_dimension=800&format=png&animated=1",
                body=_png(4, 2),
                headers={"Content-Type": "application/octet-stream"})

        self.assertEqual(status, 200)
        self.assertEqual(data, b"still")
        self.assertTrue(calls["probed"])
        self.assertEqual(headers["x-animated"], "1")
        self.assertEqual(headers["x-frames"], "12")
        self.assertEqual(headers["x-width"], "64")
        self.assertEqual(headers["x-height"], "32")
        self.assertEqual(headers["x-extension"], "png")

    def test_animated_flag_survives_a_failed_frame_count(self):
        async def fake_probe(input_path, deadline, slot_held=False):
            return 64, 64, 0

        with mock.patch.object(worker, "probe_image", side_effect=fake_probe), \
                mock.patch.object(worker, "run_image_normalize", side_effect=self.fake_normalize):
            status, _data, headers = self.request(
                "PUT", "/image/normalize?animated=1", body=b"input")

        self.assertEqual(status, 200)
        self.assertEqual(headers["x-animated"], "1")
        self.assertEqual(headers["x-frames"], "")

    def test_still_image_reports_not_animated(self):
        async def fake_probe(input_path, deadline, slot_held=False):
            return 10, 10, 1

        with mock.patch.object(worker, "probe_image", side_effect=fake_probe), \
                mock.patch.object(worker, "run_image_normalize", side_effect=self.fake_normalize):
            status, _data, headers = self.request(
                "PUT", "/image/normalize?format=jpeg", body=_png(2, 2))

        self.assertEqual(status, 200)
        self.assertEqual(headers["x-animated"], "0")
        self.assertEqual(headers["x-extension"], "jpg")

    def test_missing_content_length_is_rejected(self):
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=30)
        try:
            connection.putrequest("PUT", "/image/normalize")
            connection.putheader("Transfer-Encoding", "chunked")
            connection.endheaders()
            response = connection.getresponse()
            self.assertEqual(response.status, 411)
            response.read()
        finally:
            connection.close()

    def test_oversized_body_is_rejected_before_spooling(self):
        real = worker.MAX_IMAGE_BYTES
        worker.MAX_IMAGE_BYTES = 4
        try:
            status, data, _headers = self.request(
                "PUT", "/image/normalize", body=b"waytoolarge")
        finally:
            worker.MAX_IMAGE_BYTES = real

        self.assertEqual(status, 413)
        self.assertIn(b"image limit", data)

    def test_unknown_format_is_rejected(self):
        status, _data, _headers = self.request(
            "PUT", "/image/normalize?format=webp", body=b"x")
        self.assertEqual(status, 400)

    def test_scratch_is_cleaned_up_after_streaming(self):
        async def fake_probe(input_path, deadline, slot_held=False):
            return 1, 1, 1

        with mock.patch.object(worker, "probe_image", side_effect=fake_probe), \
                mock.patch.object(worker, "run_image_normalize", side_effect=self.fake_normalize):
            status, _data, _headers = self.request("PUT", "/image/normalize", body=b"input")

        self.assertEqual(status, 200)
        for _ in range(100):
            if not os.listdir(worker._tmp_dir()):
                break
            time.sleep(0.02)
        self.assertEqual(os.listdir(worker._tmp_dir()), [])
        with worker._ACTIVE_SCRATCH_LOCK:
            self.assertEqual(worker._ACTIVE_SCRATCH, set())


if __name__ == "__main__":
    unittest.main()
