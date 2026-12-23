# media-worker

Out-of-process media service for Dotto. It owns every `yt-dlp` extraction and
`ffmpeg` encode so the bot never parses attacker-controlled media in its own
process. The bot talks to it over a private-bridge HTTP API (no host ports, no
application-level auth); it has no Docker socket, no bot secrets and
internet-only egress.

The HTTP layer is Starlette on uvicorn (ASGI): `server.py` holds routing, body
limits and streaming, `worker.py` holds the yt-dlp/ffmpeg jobs and process
supervision. The image installs the 7 hash-pinned wheels in `requirements.txt`.
ASGI means all of a job's file streams can be open at once without a thread per
stream, so the bot opens them eagerly.

See `openspec/specs/media-worker/spec.md` (after archive) for the behavioral
contract.

## API

There is no application-level authentication: the worker publishes no host ports,
listens only on the private `media` bridge, and only the bot joins that bridge.

| Method | Path | Purpose |
| --- | --- | --- |
| `GET` | `/ping` | health check (`{"status":"ok"}`) |
| `POST` | `/probe` | `{query, max_entries}` → `{entries:[{index, info_json}]}` |
| `POST` | `/download` | `{query, entries:[{index, info_json, format, merge_output_format?}]}` → `{job_id, files:[...]}` |
| `GET` | `/jobs/{job_id}/files/{index}` | stream a downloaded file with `Content-Length` |
| `DELETE` | `/jobs/{job_id}` | release a job and delete its files |
| `PUT` | `/compress?method=vp9&crf=35&audio_bitrate_kbps=64` | raw input bytes → encoded bytes with `X-Original-Size`, `X-Compressed-Size`, `X-Extension` |

`POST /download` only downloads the formats the bot selected; format policy
stays in the bot (`YtdlFormatPicker`) because it encodes Discord upload and
embed rules. The optional `merge_output_format` (`mp4`/`webm`/`mkv`) is passed
straight through to yt-dlp so the picker can pin the container; omit it to let
yt-dlp choose (its own fallback is MKV).

## Environment

| Variable | Default | Meaning |
| --- | --- | --- |
| `PORT` | `8080` | listen port |
| `MEDIA_WORK_ROOT` | `/work` | scratch root (tmpfs in deployment) |
| `MEDIA_COOKIES_FILE` | *(empty)* | Netscape cookies file passed to yt-dlp |
| `MEDIA_MAX_PROBE_ENTRIES` | `50` | cap on `/probe` entries |
| `MEDIA_MAX_DOWNLOAD_ENTRIES` | `20` | cap on one `/download` job |
| `MEDIA_MAX_PROBE_BYTES` | `32 MiB` | cap on probe JSON |
| `MEDIA_MAX_INFO_JSON_BYTES` | `8 MiB` | cap on one info JSON payload |
| `MEDIA_MAX_COMPRESS_BYTES` | `512 MiB` | cap on one compression input |
| `MEDIA_DOWNLOAD_TIMEOUT_SECONDS` | `900` | per yt-dlp invocation |
| `MEDIA_COMPRESS_TIMEOUT_SECONDS` | `900` | total deadline for a compression request (upload + all passes) |
| `MEDIA_JOB_TTL_SECONDS` | `600` | unreleased job retention |
| `MEDIA_MAX_CONCURRENT_PROCESSES` | `3` | yt-dlp/ffmpeg processes at once; also bounds compression spools |
| `MEDIA_COMPRESS_QUEUE_WAIT_SECONDS` | `60` | how long a saturated worker waits for a free compression slot before returning 503 busy |
| `MEDIA_DOWNLOAD_PARALLELISM` | `3` | entries fetched concurrently inside a job |
| `MEDIA_MAX_CONCURRENT_REQUESTS` | `64` | cap on concurrent HTTP requests (ASGI admission middleware, 503 busy past the cap; `/ping` is exempt) |
| `MEDIA_HTTP_IDLE_TIMEOUT_SECONDS` | `60` | body-read and response-write idle timeout, plus uvicorn keep-alive |
| `MEDIA_MAX_CHILD_STDOUT_BYTES` | `4 MiB` | per-child stdout cap (exceeding it kills the child) |
| `YTDLP_BIN` / `FFMPEG_BIN` | `yt-dlp` / `ffmpeg` | binary overrides (tests) |

## Running locally

```bash
# in the repo root
python3 -m venv .venv
.venv/bin/pip install --require-hashes -r src/media-worker/requirements.txt
.venv/bin/python src/media-worker/server.py
```

Then, for the bot:

```bash
MediaWorker__BaseUrl=http://127.0.0.1:8080
```

In the deployment compose the service is reachable as `http://media-worker:8080`
on the `media` bridge. It waits for the always-on `media-firewall` service, which
applies the internet-only egress rules to that bridge before the worker starts.

## Tests

```bash
python3 -m venv .venv
.venv/bin/pip install --require-hashes -r src/media-worker/requirements.txt
.venv/bin/python -m unittest discover -s src/media-worker/tests -v
```

The tests start a real uvicorn server on a loopback port, use fake
`yt-dlp`/`ffmpeg` binaries and never touch the network.

## Containment checks

Run these from inside the worker (or `docker compose exec media-worker ...`).
All of the first group must fail; the last must succeed.

```bash
curl -m 3 http://postgres:5999/ || echo blocked
curl -m 3 http://socket-protector:2375/version || echo blocked
curl -m 3 http://169.254.169.254/ || echo blocked
curl -m 3 http://192.168.0.1/ || echo blocked
ls /var/run/docker.sock 2>/dev/null || echo "no docker socket"
curl -m 5 https://example.com/ >/dev/null && echo "public egress ok"
```
