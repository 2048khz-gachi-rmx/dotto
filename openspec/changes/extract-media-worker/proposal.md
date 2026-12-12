# Proposal

## Why

The bot currently runs `yt-dlp` and `ffmpeg` as child processes of the bot itself, against
attacker-controlled URLs and media. Both parse complex, untrusted input (yt-dlp extractors,
container demuxers, codec parsers); a memory-safety or extractor bug in either is remote code
execution in the process that holds the Discord token, the database password, the S3 keys and
the Docker API route. The downloader also runs in the bot's network namespace, so a
prompt-injected URL can reach `postgres`, `socket-protector` or the LAN.

The existing AI sandbox already establishes the pattern this change needs: a separate container,
a private HTTP API, no Docker route, and internet-only egress. Media work should get
the same treatment, and the bot image should stop shipping yt-dlp, ffmpeg and Deno at all.

## What Changes

- Add a long-lived `media-worker` container that owns **all** process execution for media:
  yt-dlp extraction/download and ffmpeg compression. It exposes a streaming HTTP API
  (`/ping`, `/probe`, `/download`, `/jobs/{id}/files/{n}`, `DELETE /jobs/{id}`, `/compress`) on a
  private bridge with no host ports and no application-level auth (the bridge is the boundary:
  only the bot joins it).
- Change the bot-side downloader and compressor implementations from "spawn a process" to
  "call the worker and stream bytes". The existing `IDownloaderService` /
  `IVideoCompressorStrategy` seams stay, so command handlers and the fallback chain are unchanged.
- **BREAKING (deployment):** a bot configured without `MediaWorker:BaseUrl` can no longer
  download or compress in-process. It fails closed with an actionable error instead of falling
  back to local yt-dlp/ffmpeg.
- Move the yt-dlp cookies file mount from the bot to the worker; the bot no longer needs
  `dotto_resources`.
- Remove yt-dlp, ffmpeg, ffprobe and Deno from the bot image; publish a `media-worker` image
  (bake target + compose service) that contains them plus a Starlette/uvicorn ASGI control
  server (hash-pinned Python wheels).
- Keep the remote Cobalt backend in the bot for now: it is already an out-of-process HTTP call
  that never fetches the user URL from the bot, so it carries none of this risk. The worker API
  is extractor-agnostic so Cobalt or other backends can move there later without a contract change.
- Delete the in-bot process runners (`YtdlDownloaderService`, `FfmpegRunner`, the per-strategy
  temp-file dance, `FfmpegTempCleanupService`) and their settings that only make sense in-process.

## Capabilities

### New Capabilities

- `media-worker`: the out-of-process media service — HTTP job contract (probe, download jobs with
  metadata + file streaming, job release, compression streams), no-auth private-bridge boundary,
  container hardening, internet-only egress, resource and concurrency bounds, job lifetime/cleanup,
  and the guarantee that the bot never executes yt-dlp/ffmpeg or reads worker-authored paths.
- `media-compression`: user-visible compression behavior (VP9/AV1 selection, thresholds,
  streamed result and failure semantics) now that compression is a worker job rather than a
  local process. No product spec currently covers this behavior.

### Modified Capabilities

- `media-download`: downloading is delegated to the worker. Download priority, size limits,
  audio-only handling, filename handling and error reporting stay; the requirement that the bot
  itself runs yt-dlp is removed, and worker-unavailable failures become explicit.

## Impact

- **Code:** `Dotto.Downloader` (remove `YtdlDownloader/`, add worker client; keep Cobalt),
  `Dotto.Ffmpeg` (replace `FfmpegRunner` and strategies with worker-backed strategy, drop the
  cleanup hosted service), `Dotto.Application` (error mapping/lifetime), `Dotto.Discord`
  (stream ownership in download/compress handlers), `Dotto.Bot` (options validation/startup).
- **New:** `media-worker/` (server.py + worker.py + requirements.txt + Dockerfile), `MediaWorker` settings/compose service,
  write access to the sandbox egress filter for a `media` bridge.
- **Deployment:** `docker-compose.yml` gains the worker on a dedicated `media` network (bot is a
  member, worker cannot reach `dotto` or `docker_socket`); `.env.example` gains worker URL;
  `docker-bake.hcl` and the CI build group gain the image. The bot image loses yt-dlp/ffmpeg/Deno.
- **Config:** new `MediaWorker:BaseUrl` (fail closed when unset);
  `Downloader:CookieFile`, `Downloader:TempPath` and compression temp settings become
  worker-side settings.
- **Tests:** worker HTTP client tests against a stub server, worker server unit tests (URL
  policy, job cleanup, timeouts, concurrent streams, busy/wait behavior), and removal/rewrite
  of the process-runner tests.
