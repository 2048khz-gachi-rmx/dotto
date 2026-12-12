# Tasks

## 1. Media worker server

- [x] 1.1 Scaffold `media-worker/` with a Starlette/uvicorn ASGI control server
  (`server.py`), the yt-dlp/ffmpeg logic in `worker.py`, hash-pinned
  `requirements.txt`, and `GET /ping` with explicit-Length request handling. Verify
  `curl /ping` succeeds on the private port.
- [x] 1.2 Implement `POST /probe`: run yt-dlp `--simulate --dump-json` with the worker's common
  flags and return `{index, info_json}` entries. Verify a playlist probe returns one entry per
  item and writes nothing under `/work`.
- [x] 1.3 Implement `POST /download`: accept selected entries (info JSON + format), run yt-dlp
  `--load-info-json` per entry, return a job id and file manifest. Verify a two-entry job returns
  two files and `GET /jobs/{id}/files/{n}` streams each with a matching `Content-Length`.
- [x] 1.4 Implement `PUT /compress`: spool the body to `/work`, run the VP9/AV1 ffmpeg argv,
  return the encoded stream with original size, compressed size and extension headers. Verify a
  sample video encodes and a corrupt input returns an error status with no leftover files.
- [x] 1.5 Implement the URL fetch policy: resolve the host, reject non-http(s) schemes and
  loopback/private/link-local/CGNAT/metadata addresses before starting yt-dlp. Verify
  `http://postgres:5999/`, `http://169.254.169.254/` and `file:///etc/passwd` are rejected while
  a public URL passes.
- [x] 1.6 Add process supervision: process groups, per-request timeout, kill-group on timeout or
  client disconnect, argv-only invocation, and a concurrency semaphore. Verify a long download is
  killed at its timeout and leaves no child process, and that excess requests wait.
- [x] 1.7 Add job lifetime: `DELETE /jobs/{id}`, a retention reaper, and worker-generated job ids
  only. Verify a released job disappears immediately and an abandoned job disappears after the
  retention window.
- [x] 1.8 Add `media-worker/Dockerfile` (python3, static ffmpeg/ffprobe, yt-dlp, Deno if yt-dlp
  needs it; non-root, read-only rootfs assumptions, tmpfs `/work` and `/tmp`) and a short
  `media-worker/README.md`. Verify the image builds and `yt-dlp --version` / `ffmpeg -version`
  run inside it.

## 2. Worker test suite

- [x] 2.1 Add Python unit tests for the control server: ping, URL policy, probe parsing
  with a fake yt-dlp, job cleanup, compression error handling, and timeout kill. Verify
  `python3 -m unittest discover -s media-worker/tests` passes.
- [x] 2.2 Add a CI step (or document the command) that runs the worker tests. Verify the CI
  workflow runs them and fails on a deliberately broken assertion.

## 3. Deployment topology

- [x] 3.1 Add the `media-worker` compose service on a new `media` bridge (`br-media`, pinned
  name/subnet, `MEDIA_SUBNET`), with the bot as the only other member, `restart:
  unless-stopped`, a `/ping` healthcheck, read-only rootfs, dropped caps, non-root, tmpfs
  scratch, and the cookies/resources mount. Also add an always-on `media-firewall` service and
  make the worker wait for its healthcheck. Verify `docker compose config` resolves and the bot
  reaches the worker while the worker cannot reach `postgres` or `socket-protector`.
- [x] 3.2 Extend `.docker/sandbox-egress.sh` to guard multiple bridges (`SANDBOX_BRIDGES`), use
  `br-sandbox` for the sandbox profile and a default `media-firewall` for `br-media`, and keep
  intra-bridge traffic allowed. Verify `sandbox-egress --check` passes for both bridges and a
  worker `curl` to a private address fails.
- [x] 3.3 Add the `media-worker` target to `docker-bake.hcl`, the default build group, and the CI
  publish matrix. Verify `docker buildx bake -f docker-bake.hcl --print` lists it and CI builds
  the image.
- [x] 3.4 Add the worker-side tuning knobs to `.env.example` and document the bot-side
  client settings. `MediaWorker__BaseUrl` is not in `.env.example`: docker-compose.yml wires it
  (`http://media-worker:8080`) because it never varies per host, and startup validation fails
  closed when it is missing. Verify a fresh copy of the example starts the stack.

## 4. Bot client library

- [x] 4.1 Create `Dotto.MediaWorker` (settings, DTOs, `HttpClient` with
  `AllowAutoRedirect=false`, no proxy, and probe/download/file/compress methods); add it to
  `Dotto.sln` and reference it from `Dotto.Downloader` and `Dotto.Ffmpeg`. Verify `dotnet build`
  succeeds. (The worker's `/ping` stays in the API for the Docker healthcheck; the bot client
  never needed it, so no `PingAsync`.)
- [x] 4.2 Open each job file's GET eagerly when the manifest arrives, report `Length` from
  the manifest, and send `DELETE /jobs/{id}` after every opened stream is disposed. The ASGI
  worker serves them all concurrently. Verify a stub-server test observes all GETs before any
  read and exactly one DELETE on the last disposal.
- [x] 4.3 Add client tests with a stub `HttpMessageHandler`: non-2xx mapping to the
  existing error types, probe/download round-trip, compression headers and stream lifetime.
  Verify `dotnet test --filter MediaWorker` passes.
- [x] 4.4 Register and validate `MediaWorkerSettings` at startup (`BaseUrl` required,
  fail closed with no local fallback) and document the settings in `media-worker/README.md` or
  the deployment README. Verify startup fails fast on a missing URL and media calls report
  worker-unavailable when the URL is unreachable.

## 5. Downloader adapter

- [x] 5.1 Add `WorkerYtdlDownloaderService : IDownloaderService` in `Dotto.Downloader` using the
  client plus the existing `YtdlFormatPicker`: probe, pick formats, start the job, return
  `DownloadedMedia` with worker-backed streams. Register it under `DownloaderType.Ytdl` and
  leave Cobalt unchanged. Verify existing `YtdlFormatPickerTests` still pass and a stub-worker
  test returns the expected playlist.
- [x] 5.2 Map worker failures onto `ApplicationException`/`ServiceUnavailableException` so the
  existing fallback chain and error embeds behave as before. `MediaWorkerException` is mapped
  around probe and start-download (message plus worker details as the inner exception), while
  transport failures map to `ServiceUnavailableException`. Verified by the adapter and fallback
  tests; the original gap is recorded in 9.10.
- [x] 5.3 Remove the `YoutubeDLSharp` dependency and the yt-dlp settings that are now worker-side
  (`TempPath`, cookie path) from `Dotto.Downloader`, keeping `DownloaderSettings.Cobalt`. Verify
  `dotnet build` has no `YoutubeDLSharp` reference and configuration tests pass.

## 6. Compression adapter

- [x] 6.1 Add worker-backed `IVideoCompressorStrategy` implementations for VP9 and AV1 in
  `Dotto.Ffmpeg`, register them under the existing keyed methods, and map worker errors to a
  failed `CompressionResult`. Verify a stub-worker test produces the expected extension, sizes
  and failure message.
- [x] 6.2 Remove the `OutputStream.Position = 0` rewind in `CompressCommandHandler` and ensure
  the stream is attached forward-only. Verify a non-seekable stub stream compresses and
  attaches without throwing.
- [x] 6.3 Keep threshold behaviour (`NeverCompressRatio`, `AlwaysCompressRatio`,
  `MinimumSavingBytes`) and add/adjust tests for "discard" disposing the worker stream. Verify
  `dotnet test --filter Compress` passes.

## 7. Remove in-process media execution

- [x] 7.1 Delete `Dotto.Downloader/YtdlDownloader/`, `Dotto.Ffmpeg/Services/FfmpegRunner.cs`,
  both process strategies, and `FfmpegTempCleanupService`; remove their DI registrations and
  hosted service. Verify `rg "Process|yt-dlp|ffmpeg" Dotto.*` finds no execution path and
  `dotnet build` succeeds.
- [x] 7.2 Remove yt-dlp, ffmpeg/ffprobe and Deno from the bot image and drop the bot's
  `./dotto_resources` mount (move it to the worker). Verify the bot image contains none of the
  three binaries and the bot starts without the mount.
- [x] 7.3 Ensure `DownloadedMedia`/`CompressionResult` streams are disposed on success and error
  paths in the download and compress handlers so worker jobs are released. Verify a job is
  released after a successful command and after a forced upload failure.

## 8. Integration and documentation

- [ ] 8.1 Run the stack end-to-end: slash/text download, auto-download, compression, and the AI
  `DownloadMedia` tool. Verify each produces media through the worker and the worker's process
  tree shows the yt-dlp/ffmpeg children, while the bot's does not.
- [x] 8.2 Verify containment from inside the worker: `postgres`, `socket-protector`, LAN,
  `169.254.169.254` and the Docker socket are unreachable; public hosts are reachable. Record
  the commands in `media-worker/README.md`.
- [x] 8.3 Update the top-level `README.md` deployment section (worker service, required env,
  network/egress) and the `AGENTS.md` project table/bootstrap notes if the new project changes
  them. Verify the documented commands run as written.

## 9. Senior review hardening

- [x] 9.1 Make `br-media` egress filtering an always-on `media-firewall` service and make the
  worker wait for its healthcheck, instead of hiding it behind the sandbox profile.
- [x] 9.2 Bound child stdout/stderr in the worker, kill the process group on overflow, and keep
  only a stderr tail instead of buffering all output in memory.
- [x] 9.3 Bound HTTP concurrency and body-read idle time, and reserve a process slot before
  spooling a compression body. The thread/queue caps were replaced by the ASGI admission
  middleware in 10.1 and refined in 11.2.
- [x] 9.4 Watch for client disconnect during long operations, kill the request's process group,
  and apply one overall deadline to multi-pass compression.
- [x] 9.5 Never reap an active compression scratch directory and use a scratch TTL longer than
  the maximum operation duration.
- [x] 9.6 Restore cookies/TikTok extractor arguments on the download invocation, and cap the
  bot's playlist selection at the worker's 20-entry default.
- [x] 9.7 Close the connection on early PUT rejections; validate malformed headers/JSON/entries
  and open job files under the job lock.
- [x] 9.8 Fix bot-side compression cleanup (response/request/spool disposal), keep caller-owned
  input streams undisposed, add idle read timeouts, and make job refcounting safe for repeated
  file opens.
- [x] 9.9 Pin base images and the yt-dlp artifact with a checksum.
- [x] 9.10 Map `MediaWorkerException` → `ApplicationException` (message + worker details as
  inner exception) around probe and start-download in `WorkerYtdlDownloaderService`, so
  `MediaDownloader` records the error and falls through to Cobalt. Verified by adapter tests
  (`Worker_probe_failure_maps_to_application_exception_with_details`, etc.).
- [x] 9.11 Tag `dotto-media-worker` with `${TAG}` in `docker-bake.hcl` and use
  `${IMAGE_TAG:-latest}` for `media-worker`/`media-firewall` in `docker-compose.yml`, so PR and
  branch builds (`pr-<n>`/`branch-<name>`) never overwrite the production `:latest` images.
  Verified with `docker buildx bake --print` (TAG default latest) and `docker compose config`.
- [x] 9.12 Truncate `/probe` entries to `max_entries` in the server (do not depend on
  yt-dlp's simulate branch for the cap), and send a conforming 204 (no `Content-Length`) for
  `DELETE /jobs/{id}`. Verified by `test_probe_truncates_entries_beyond_max` and
  `test_delete_job_is_204_without_content_length`.
- [x] 9.13 Compression backpressure: the worker now waits for a free process slot for
  `MEDIA_COMPRESS_QUEUE_WAIT_SECONDS` (default 60) before answering 503 busy, instead of
  rejecting after 1 s; the bot streams the input attachment to the worker
  (`HttpCompletionOption.ResponseHeadersRead`, no in-memory buffering) and surfaces
  `CompressionResult.ErrorMessage` in the reply instead of posting an empty `-# ()`; added the
  discard-disposes-stream test and the busy/wait worker tests. Fixed the stream dispose race
  (that lazy stream is gone as of 10.3) and gave `ResponseOwningStream` a real `Length` from
  the worker's compressed-size header.

## 10. ASGI worker migration

- [x] 10.1 Replace `http.server`/`ThreadingHTTPServer` with Starlette on uvicorn; cap
  concurrent requests with an ASGI admission middleware (503 busy) instead of thread/queue caps.
  Verified by the 503 admission test and `test_many_files_can_be_streamed_concurrently` (24
  simultaneous file streams from one job). The healthcheck exemption was added in 11.2.
- [x] 10.2 Pin the 7 pure-Python wheels in `media-worker/requirements.txt` with sha256 hashes,
  install them with `--require-hashes` in the Dockerfile and in the CI worker-test step
  (`setup-python` 3.13).
  Verified by a clean venv install and `python3 -m unittest discover -s media-worker/tests`.
- [x] 10.3 Convert process supervision to asyncio: `create_subprocess_exec`, bounded async
  stdout/stderr pumps, `asyncio.Semaphore` process slots, `TaskGroup` job entries, kill-group on
  timeout/disconnect/cancellation, ASGI `receive` disconnect watcher during long work, and an
  asyncio reaper. Verified by timeout, overflow, cancel-event and cancellation tests.
- [x] 10.4 Split `server.py` into the ~330-line HTTP layer and `worker.py` (yt-dlp/ffmpeg jobs
  and limits); copy both into the image. Verified the image build inputs and that all tests
  still import and patch the right module.
- [x] 10.5 Drop the bot-side lazy-open stream: `OpenFileAsync` opens all job GETs up front and
  `WorkerDownloadJob` counts disposals. Verified by `Download_files_open_eagerly_...` and
  `Opening_the_same_file_twice_waits_for_both_streams`.
- [x] 10.6 Update the README, `.env.example`, top-level README, bake comment, proposal, design
  and spec for the ASGI stack, `MEDIA_MAX_CONCURRENT_REQUESTS` and eager streams. Verified
  `openspec validate extract-media-worker` passes.

## 11. Final review fixes

- [x] 11.1 Send `/download` selections as the worker's flat `{index, info_json, format}` wire
  objects instead of serializing the nested public selection record. Added an exact JSON-shape
  assertion; the old substring assertion passed despite the broken contract.
- [x] 11.2 Exempt `/ping` from the ASGI admission cap. uvicorn's built-in cap counted the
  healthcheck, so saturation could mark the worker unhealthy and restart it with active jobs.
  Verified with one stalled upload: `/ping` stays 200 while another request gets 503.
- [x] 11.3 Add a per-send idle timeout to streaming responses. uvicorn's keep-alive timeout does
  not cover an active response, so a client that stopped reading could hold a compression slot
  and scratch directory forever. Verified with a stalled 16 MiB file response.
- [x] 11.4 Surface all-failed compression results in message-command and auto-compress replies;
  they previously replaced the diagnostic with "no media found" or sent nothing. Keep the old
  whole-attachment timeout after switching to `ResponseHeadersRead`.
- [x] 11.5 Make job release best-effort so a cleanup failure cannot hide the original stream
  error, return 400 rather than 500 for malformed URLs/null bytes, and align the search-prefix
  check with yt-dlp (`all` supported; obsolete/leading-zero forms rejected).

## Workflow follow-up

- Archive the change after review and a green end-to-end run.
- Prompt the user to update the project's feature/architecture notes for the worker.
