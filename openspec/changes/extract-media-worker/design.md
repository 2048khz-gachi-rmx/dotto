# Design

## Context

Today `YtdlDownloaderService` spawns `yt-dlp` as a child of the bot, and `FfmpegRunner` spawns
`ffmpeg`; both run in the bot's process tree, filesystem namespace and network namespace. The
bot image installs both tools (plus Deno for yt-dlp), and `docker-compose.yml` mounts
`./dotto_resources` into the bot for the cookies file. The AI sandbox already demonstrates the
containment pattern: a separate container with a private HTTP API, private network binding,
read-only rootfs, tmpfs scratch, and host iptables rules that allow only public egress
(`.docker/sandbox-egress.sh`). The worker uses a different HTTP stack (see Decisions), but the
isolation model is the same.

Two constraints shape the split:

- Format selection is ~350 lines of bot logic (`YtdlFormatPicker`) driven by Discord upload
  limits and embed compatibility, with existing tests. It must not be ported to the worker.
- `IDownloaderService` returns `IList<DownloadedMedia>` whose `Video` is a `Stream`, and
  `IVideoCompressorStrategy` takes a `Stream` and returns a `Stream`. The bot callers already
  consume forward-only streams, but `CompressCommandHandler` currently rewinds one.

## Goals / Non-Goals

**Goals:**
- Every yt-dlp and ffmpeg execution happens in one long-lived, contained worker container.
- Bot-side seams (`IDownloaderService`, `IVideoCompressorStrategy`) and caller behaviour stay
  intact; only transport changes.
- The bot image and process contain no media tooling, no cookies file, and no media temp files.
- The worker is unreachable from the AI sandbox and cannot reach bot backends.

**Non-Goals:**
- Moving Cobalt. It is an outbound HTTP call from the bot to a configured Cobalt server and
  never fetches the user URL from the bot.
- Fixing the unbounded-work gap in the gateway handlers (downloads and encodes run inline with
  no rate limit); the worker cap adds backpressure but does not replace a bot-side queue.
- Fixing pre-existing `YtdlFormatPicker` correctness issues (format-id nullability, unknown-codec
  eligibility, the Instagram override bypassing filters).
- Horizontal scaling of the worker. Jobs are replica-affine (see Risks).
- A general sandbox-style per-session worker; jobs are short-lived but the worker is shared.

## Decisions

### One long-lived worker container, not one container per job

A per-job container would need the bot to create containers (the bot already has a filtered
Docker socket for the AI sandbox), pay image start cost per download, and duplicate the sandbox
lifecycle code. A single long-lived worker keeps the Docker API out of this feature entirely and
lets concurrency be a worker setting. Isolation comes from the container boundary, read-only
rootfs, non-root user and egress filter, not from freshness.

*Alternative rejected:* per-job sandbox containers (stronger filesystem reset, but slower,
requires Docker API usage and lifecycle management).

### Starlette on uvicorn (ASGI)

The image needs Python for yt-dlp anyway. The HTTP layer is Starlette on uvicorn
(`media-worker/requirements.txt`: 7 hash-pinned pure-Python wheels, ~3.4 MB of downloads next
to yt-dlp, static ffmpeg and Deno). `media-worker/worker.py` holds the yt-dlp/ffmpeg logic so
`media-worker/server.py` is only routing, body limits and streaming; the Docker image copies
both.

*Why the threaded `http.server` was replaced:* `POST /download` materializes all N files (up
to 20) in `/work` before any GET, and a threaded server holds one thread on a blocking
`wfile.write(chunk)` per transfer. With 12 threads, opening every file of a job at once
starved the pool, so the bot had to open GETs lazily and refcount disposals to keep jobs alive.
ASGI streams N concurrent responses with per-response backpressure for ~20 MiB of buffers;
the bot opens all its streams up front instead. An ASGI admission middleware and an
`asyncio.Semaphore` for child processes replace the thread-pool caps, and an ASGI `receive`
disconnect watcher plus task cancellation replace the `select`-based socket watcher. Admission
always exempts `/ping`, so a saturated worker does not fail its Docker healthcheck and restart
with active jobs.

*Alternatives considered:* ASP.NET minimal API worker (heavier image, more code, no reuse);
FastAPI (adds pydantic validation and OpenAPI that byte-stream endpoints with hand-written
limits do not use); a stdlib asyncio server (stdlib has no HTTP/1.1 server, so it needs h11 or
a hand-rolled parser); the original stdlib `http.server` (see above).

*Known limitation:* unlike the sandbox control plane (one ephemeral instance per AI session),
this worker is a single long-lived service shared by every guild and potentially multiple bot
shards. 64 concurrent requests, 3 concurrent child processes and 3 GiB / 2 GiB tmpfs are real
ceilings. Scaling past them needs multiple worker replicas with sticky job routing (or shared
job storage); replicas are out of scope.

### Probe then download, with format selection still in the bot

`POST /probe` runs yt-dlp `--simulate --dump-json` and returns each entry's raw info JSON.
`POST /download` receives the chosen entry index + info JSON + format string and runs yt-dlp
`--load-info-json` exactly like the current second invocation. This mirrors today's two-process
flow, keeps `YtdlFormatPicker` and its tests untouched, and avoids a Python reimplementation of
Discord-specific format policy.

*Alternative rejected:* worker-side format picking (duplicates the picker and its Discord
knowledge); have the worker download a fixed `best` format (loses upload-limit and embed
compatibility handling).

### Two-phase download jobs, one streaming request per file

`POST /download` returns a manifest (`job_id`, per-file index/size/extension/title/format
metadata) and leaves files in the worker's tmpfs. The bot then streams each file with
`GET /jobs/{id}/files/{n}`. The manifest is needed before consumption: the handler decides
Discord attachment vs S3 upload from the file size and builds the display name from the title,
and a playlist needs one entry per file. A single multipart response would force the bot to
parse a container format just to recover metadata.

*Alternatives rejected:* shared volume (reintroduces bot-side path trust, the exact class of bug
the sandbox review closed); tar/multipart stream (custom parser, no per-file decisions).

### Compression is one streaming `PUT`

Compression has no metadata/selection phase: one input, one output. `PUT /compress` takes the
raw input with `Content-Length` and returns the encoded bytes with size/extension headers. The
worker spools the input to tmpfs because two-pass VP9 must read it twice, then spools the output
so it can send a `Content-Length`. The bot streams the input from its source without buffering
it in memory; if the input length is unknown (non-seekable source), the client spools it to a
bot-owned temp file to learn the length, which is removed after the request. The encoded output
is never buffered by the bot.

### Bot adapters and the client library

A new `Dotto.MediaWorker` project holds `MediaWorkerSettings`, the HTTP client
(`ProbeAsync`, `StartDownloadAsync`, `OpenFileAsync`, `CompressAsync`) and the JSON DTOs.
`Dotto.Downloader` keeps Cobalt and gains `WorkerYtdlDownloaderService : IDownloaderService`
(client + `YtdlFormatPicker`); `Dotto.Ffmpeg` keeps `CompressionSettings` and gains worker-backed
`IVideoCompressorStrategy` implementations. Both infrastructure projects reference the client
library; neither references `Dotto.Application`, so layering is preserved.

*Alternatives rejected:* duplicate clients in both projects; put the client in
`Dotto.Common` (a shared HTTP dependency does not belong in the dependency-free utility project).

### Worker job lifetime: disposal count plus TTL

`DownloadedMedia.Video` is an eagerly opened, forward-only stream that reports `Length` from
the manifest. A per-job coordinator counts open streams; when all of them are disposed, the
bot sends `DELETE /jobs/{id}`. If any stream is never consumed (a handler returns early), the
worker's retention reaper (default 10 minutes) removes the job. This removes the need for
handlers to know about jobs, and existing stream leaks degrade to a bounded delay rather than
unbounded disk growth. The coordinator is just a counter now that streams open up front.

*Alternative rejected:* bot-supplied paths / shared volume; per-file DELETE (would delete
siblings still being uploaded).

### Fail closed, no local fallback

`MediaWorker:BaseUrl` is required when download or compression is
enabled. The bot validates it at startup and reports an explicit unavailable error at call
time if the worker cannot be reached. A config switch that silently falls back to in-process
execution would recreate the original risk and is deliberately not offered. Local development
runs the worker (`docker compose up media-worker` or `python3 media-worker/server.py`).

### Network layout

Add a `media` bridge (`br-media`, pinned name/subnet, configurable `MEDIA_SUBNET`). The bot joins
`dotto` and `media`; the worker joins only `media`. The worker is therefore off the network that
carries PostgreSQL, the socket proxy and the sandbox control plane. Intra-bridge communication
must stay enabled so the bot can reach the worker; the consequence is that the worker can also
reach the bot's `media`-network address, where the bot exposes no listener. The worker has no
application-level authentication because only the bot is attached to the bridge and no host port
is published; the network boundary is the control.

Extend `.docker/sandbox-egress.sh` to guard a set of bridges (`SANDBOX_BRIDGES`) and keep its
existing rules: drop private/loopback/link-local/CGNAT destinations on the bridge, drop NEW
connections from the bridge to the host, and return intra-bridge traffic first. The sandbox
compose profile guards `br-sandbox`; a separate always-on `media-firewall` service guards
`br-media`, because the worker starts without the sandbox profile and its SSRF boundary must not
depend on an optional service. `media-worker` waits for that firewall's healthcheck. The same
IPv4-only / IPv6-disabled caveat applies.

### URL policy is defense in depth, not the boundary

The worker rejects non-http(s) schemes and hosts that resolve to non-public addresses before
starting yt-dlp. yt-dlp follows redirects internally, so a rebinding or redirect trick can pass
the application check; the iptables rules are the actual containment and drop those connections
at L3. The application check exists to fail fast and keep obvious internal probes out of yt-dlp
logs and extractor code paths.

### Worker process supervision

Each child runs as a process group (`asyncio.create_subprocess_exec` with
`start_new_session=True`); timeout, client disconnect or task cancellation kills the group
(`os.killpg`) so yt-dlp/ffmpeg children cannot outlive the request. stdout/stderr are pumped
concurrently with bounded buffers, and an `asyncio.Semaphore` caps concurrent children. Entries
within a job run in an `asyncio.TaskGroup`, which cancels siblings on the first failure.
Downloads and encodes use argv arrays (no shell), with `--` before the URL and no interpolation
of query text into an argument string. Scratch lives under `/work` (tmpfs) and is removed by
the job reaper.

## Risks / Trade-offs

- **Single worker outage takes downloads and compression down** → `restart: unless-stopped`, a
  healthcheck on `/ping`, explicit fail-closed errors, and no silent local fallback. Replicas are
  not free: a file GET must hit the replica that owns the job, so scaling needs shared job
  storage or sticky routing. Out of scope; keep one instance.
- **tmpfs pages count against the container memory cgroup** → set worker memory above the
  `/work` tmpfs size (the sandbox needed the same fix). Defaults: 2 GiB tmpfs, 3 GiB memory;
  both configurable.
- **A worker compromise still exposes the cookies file** → the worker has no bot token, DB, S3
  or LLM credentials, and egress is public-internet only. Use a low-value account for cookies,
  and mount the resources directory only into the worker.
- **DNS rebinding/redirects bypass the app-level URL check** → L3 egress filter is the control;
  keep IPv6 disabled and do not add private routes to the media bridge.
- **Long jobs occupy worker slots** → per-child timeout, a process semaphore and an ASGI
  admission cap (503 busy past the cap, with `/ping` exempt) convert the bot's current unbounded
  fan-out into visible backpressure; a per-send idle timeout also prevents a client that stops
  reading from holding a request or scratch directory forever. A multi-entry download job is bounded by
  `ceil(N / parallelism) × per-child timeout` rather than a single per-job deadline, and the
  bot's `RequestTimeout` caps the whole `/download` request (an over-long job surfaces as a
  worker-unavailable error rather than hanging). Excess compression requests wait for a free
  slot for a bounded time (`MEDIA_COMPRESS_QUEUE_WAIT_SECONDS`, default 60 s) before failing
  with a busy error; bot-side queueing remains out of scope.
- **Compression input length may be unknown** → the bot streams attachments with
  `ResponseHeadersRead`, so the worker client sees a non-seekable stream. If a stream has no
  length, the bot spools to a bot-owned temp file to learn the length; it still runs no process.
  The temp file is removed after the request.
- **Probe payload size** → info JSON for a large playlist can be large; cap `max_entries` and
  the probe response body, and keep the existing per-entry handling.
- **Compression output is non-seekable** → `CompressCommandHandler` currently calls
  `OutputStream.Position = 0`; that line must be removed. `Content-Length` from the worker gives
  `AttachmentProperties` the size it needs.

## Migration Plan

1. Land the worker image, server, compose service and egress rules alongside the current bot.
   The worker is idle and the bot is unchanged; verify `/ping` and egress from
   inside the worker.
2. Add `Dotto.MediaWorker` and the adapters, switch the DI registrations, add
   `MediaWorker:BaseUrl`. Deploy the new bot image. The old image still contains the
   in-process tools, so rollback is a redeploy of the previous tag with the worker stopped.
3. After validation, remove yt-dlp/ffmpeg/Deno from the bot image, delete the in-process
   runners and the bot's `dotto_resources` mount, and move that mount to the worker.

The database schema is unchanged. `.env` gains worker settings; because
`MediaWorker:BaseUrl` is validated at startup, a bot started without it refuses to
start rather than running without media capabilities (fail closed).

## Open Questions

- Default concurrency, tmpfs size and memory limit should be tuned against real workloads after
  the first deployment; the values above are starting points only.
- Whether Cobalt should later move behind the same worker API (deferred; the contract is
  extractor-agnostic).
