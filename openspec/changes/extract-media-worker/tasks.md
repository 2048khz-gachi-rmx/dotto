# Tasks

## 1. Media worker server

- [ ] 1.1 Scaffold `media-worker/` with a stdlib-only Python control server: `GET /ping`, token
  header check (constant-time, 401 on mismatch, 503 when unconfigured), explicit-Length request
  handling. Verify `curl /ping` succeeds with the token and returns 401 without it.
- [ ] 1.2 Implement `POST /probe`: run yt-dlp `--simulate --dump-json` with the worker's common
  flags and return `{index, info_json}` entries. Verify a playlist probe returns one entry per
  item and writes nothing under `/work`.
- [ ] 1.3 Implement `POST /download`: accept selected entries (info JSON + format), run yt-dlp
  `--load-info-json` per entry, return a job id and file manifest. Verify a two-entry job returns
  two files and `GET /jobs/{id}/files/{n}` streams each with a matching `Content-Length`.
- [ ] 1.4 Implement `PUT /compress`: spool the body to `/work`, run the VP9/AV1 ffmpeg argv,
  return the encoded stream with original size, compressed size and extension headers. Verify a
  sample video encodes and a corrupt input returns an error status with no leftover files.
- [ ] 1.5 Implement the URL fetch policy: resolve the host, reject non-http(s) schemes and
  loopback/private/link-local/CGNAT/metadata addresses before starting yt-dlp. Verify
  `http://postgres:5999/`, `http://169.254.169.254/` and `file:///etc/passwd` are rejected while
  a public URL passes.
- [ ] 1.6 Add process supervision: process groups, per-request timeout, kill-group on timeout or
  client disconnect, argv-only invocation, and a concurrency semaphore. Verify a long download is
  killed at its timeout and leaves no child process, and that excess requests wait.
- [ ] 1.7 Add job lifetime: `DELETE /jobs/{id}`, a retention reaper, and worker-generated job ids
  only. Verify a released job disappears immediately and an abandoned job disappears after the
  retention window.
- [ ] 1.8 Add `media-worker/Dockerfile` (python3, static ffmpeg/ffprobe, yt-dlp, Deno if yt-dlp
  needs it; non-root, read-only rootfs assumptions, tmpfs `/work` and `/tmp`) and a short
  `media-worker/README.md`. Verify the image builds and `yt-dlp --version` / `ffmpeg -version`
  run inside it.

## 2. Worker test suite

- [ ] 2.1 Add Python unit tests for the control server: auth failures, URL policy, probe parsing
  with a fake yt-dlp, job cleanup, compression error handling, and timeout kill. Verify
  `python3 -m unittest discover -s media-worker/tests` passes.
- [ ] 2.2 Add a CI step (or document the command) that runs the worker tests. Verify the CI
  workflow runs them and fails on a deliberately broken assertion.

## 3. Deployment topology

- [ ] 3.1 Add the `media-worker` compose service on a new `media` bridge (`br-media`, pinned
  name/subnet, `MEDIA_SUBNET`), with the bot as the only other member, `restart:
  unless-stopped`, a `/ping` healthcheck, read-only rootfs, dropped caps, non-root, tmpfs
  scratch, and the cookies/resources mount. Verify `docker compose config` resolves and the bot
  reaches the worker while the worker cannot reach `postgres` or `socket-protector`.
- [ ] 3.2 Extend `.docker/sandbox-egress.sh` and its compose service to guard multiple bridges
  (`SANDBOX_BRIDGES`), add `br-media`, and keep intra-bridge traffic allowed. Verify
  `sandbox-egress --check` passes for both bridges and a worker `curl` to a private address fails.
- [ ] 3.3 Add the `media-worker` target to `docker-bake.hcl`, the default build group, and the CI
  publish matrix. Verify `docker buildx bake -f docker-bake.hcl --print` lists it and CI builds
  the image.
- [ ] 3.4 Add `MediaWorker__BaseUrl`, `MediaWorker__Token` and the worker-side tuning knobs to
  `.env.example` and the deployment docs. Verify a fresh copy of the example starts the stack.

## 4. Bot client library

- [ ] 4.1 Create `Dotto.MediaWorker` (settings, DTOs, token-authenticated `HttpClient` with
  `AllowAutoRedirect=false`, no proxy, and probe/download/file/compress/ping methods); add it to
  `Dotto.sln` and reference it from `Dotto.Downloader` and `Dotto.Ffmpeg`. Verify `dotnet build`
  succeeds.
- [ ] 4.2 Implement the lazy file stream and per-job refcount that opens the file GET on first
  read, reports `Length` from the manifest, and sends `DELETE /jobs/{id}` after every file stream
  is disposed. Verify a stub-server test observes the GET only on read and exactly one DELETE on
  the last disposal.
- [ ] 4.3 Add client tests with a stub `HttpMessageHandler`: auth header, non-2xx mapping to the
  existing error types, probe/download round-trip, compression headers and stream lifetime.
  Verify `dotnet test --filter MediaWorker` passes.
- [ ] 4.4 Register and validate `MediaWorkerSettings` at startup (`BaseUrl`/`Token` required,
  fail closed with no local fallback) and document the settings in `media-worker/README.md` or
  the deployment README. Verify startup fails fast on a missing token and media calls report
  worker-unavailable when the URL is unreachable.

## 5. Downloader adapter

- [ ] 5.1 Add `WorkerYtdlDownloaderService : IDownloaderService` in `Dotto.Downloader` using the
  client plus the existing `YtdlFormatPicker`: probe, pick formats, start the job, return
  `DownloadedMedia` with worker-backed streams. Register it under `DownloaderType.Ytdl` and
  leave Cobalt unchanged. Verify existing `YtdlFormatPickerTests` still pass and a stub-worker
  test returns the expected playlist.
- [ ] 5.2 Map worker failures onto `ApplicationException`/`ServiceUnavailableException` so the
  existing fallback chain and error embeds behave as before. Verify `MediaDownloader` falls
  through to Cobalt when the worker fails and reports a downloadable error when both fail.
- [ ] 5.3 Remove the `YoutubeDLSharp` dependency and the yt-dlp settings that are now worker-side
  (`TempPath`, cookie path) from `Dotto.Downloader`, keeping `DownloaderSettings.Cobalt`. Verify
  `dotnet build` has no `YoutubeDLSharp` reference and configuration tests pass.

## 6. Compression adapter

- [ ] 6.1 Add worker-backed `IVideoCompressorStrategy` implementations for VP9 and AV1 in
  `Dotto.Ffmpeg`, register them under the existing keyed methods, and map worker errors to a
  failed `CompressionResult`. Verify a stub-worker test produces the expected extension, sizes
  and failure message.
- [ ] 6.2 Remove the `OutputStream.Position = 0` rewind in `CompressCommandHandler` and ensure
  the stream is attached forward-only. Verify a non-seekable stub stream compresses and
  attaches without throwing.
- [ ] 6.3 Keep threshold behaviour (`NeverCompressRatio`, `AlwaysCompressRatio`,
  `MinimumSavingBytes`) and add/adjust tests for "discard" disposing the worker stream. Verify
  `dotnet test --filter Compress` passes.

## 7. Remove in-process media execution

- [ ] 7.1 Delete `Dotto.Downloader/YtdlDownloader/`, `Dotto.Ffmpeg/Services/FfmpegRunner.cs`,
  both process strategies, and `FfmpegTempCleanupService`; remove their DI registrations and
  hosted service. Verify `rg "Process|yt-dlp|ffmpeg" Dotto.*` finds no execution path and
  `dotnet build` succeeds.
- [ ] 7.2 Remove yt-dlp, ffmpeg/ffprobe and Deno from the bot image and drop the bot's
  `./dotto_resources` mount (move it to the worker). Verify the bot image contains none of the
  three binaries and the bot starts without the mount.
- [ ] 7.3 Ensure `DownloadedMedia`/`CompressionResult` streams are disposed on success and error
  paths in the download and compress handlers so worker jobs are released. Verify a job is
  released after a successful command and after a forced upload failure.

## 8. Integration and documentation

- [ ] 8.1 Run the stack end-to-end: slash/text download, auto-download, compression, and the AI
  `DownloadMedia` tool. Verify each produces media through the worker and the worker's process
  tree shows the yt-dlp/ffmpeg children, while the bot's does not.
- [ ] 8.2 Verify containment from inside the worker: `postgres`, `socket-protector`, LAN,
  `169.254.169.254` and the Docker socket are unreachable; public hosts are reachable. Record
  the commands in `media-worker/README.md`.
- [ ] 8.3 Update the top-level `README.md` deployment section (worker service, required env,
  network/egress) and the `AGENTS.md` project table/bootstrap notes if the new project changes
  them. Verify the documented commands run as written.

## Workflow follow-up

- Archive the change after review and a green end-to-end run.
- Prompt the user to update the project's feature/architecture notes for the worker.
