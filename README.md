## Dotto
botto on dotnet.
what, you don't know what botto is?

## Features

Core:
- Download videos from other services (Youtube, Instagram, etc...) via [`yt-dlp`](https://github.com/yt-dlp/yt-dlp) (or [Cobalt](https://github.com/imputnet/cobalt)), be it via text commands, slash commands or automatically
  - Prioritizes embeddable formats (H265 -> VP9 -> ...)
  - Prioritizes filesizes within the upload limits
- Recompress video attachments via ffmpeg to AV1/VP9 + opus, then reupload them
- Set custom flags per-channel
  - **Reupload**: should the bot scan messages for certain URLs, download videos from them and re-upload them in chat?
  - **Recompression**: should the bot scan messages for attachments, then recompress and repost them via ffmpeg?
- The bot owner can override configuration values (env vars/`appsettings.json`) at runtime via `/config` (or `.config`)

Optional:
- S3 overflow storage: reupload videos to S3 to bypass Discord's filesize limit
- Cobalt downloader: mostly used for Instagram URLs

## Features (AI)

- AI assistant (`/ai` or `.ai`): plain chat against any OpenAI-compatible endpoint; reply to a delivered AI answer in Discord to continue that conversation in a new message
- MCP servers: operator-defined via `Ai:Mcp:Servers`, or per-user through `/mcp add|remove|list|test`
- AI sandbox: lets the assistant run downloads, ffmpeg and uploads in short-lived Linux containers with gVisor as an optional hardening step. I'm not claiming 100% security; public access at your own risk.

## Deployment

Requirements: Docker Engine and Compose v2.20 or newer on a rootful Linux host. The deployment relies on host networking, `NET_ADMIN` and host bridge names for the egress firewall, so rootless Docker or Docker Desktop don't behave like the documented setup.

1. Download the deployment compose and the env template:
```sh
curl -O https://raw.githubusercontent.com/2048khz-gachi-rmx/dotto/master/docker-compose.yml
curl -O https://raw.githubusercontent.com/2048khz-gachi-rmx/dotto/master/.env.example
cp .env.example .env
```

2. Edit the `.env` file: put your Discord token and change the PostgreSQL password. The
   remaining values are optional.

3. `docker compose up -d` — or, if you want the AI sandbox as well, run
   `docker compose --profile sandbox up -d` instead.

Without the profile this starts the bot, Postgres, the media worker, and its
always-on egress firewall, and nothing else. With `--profile sandbox` it also
starts `sandboxd` and pre-pulls the sandbox image; without it, sandbox tool calls
fail with "sandbox failed to start". Use the same `--profile sandbox` flag for
every compose command — `pull`, `down`, upgrades — because profile services are
invisible without it. The other optional features below are enabled through
`.env`.

<details>
<summary><strong>Media worker</strong></summary>

All media extraction and transcoding runs in a separate container, so the bot process never
spawns yt-dlp or ffmpeg. `docker-compose.yml` wires the bot to it over a private `media`
bridge (`br-media`, subnet `${MEDIA_SUBNET:-10.214.0.0/24}`); the worker is not attached to
the Postgres or Docker-socket networks.

Requirements:

- Optional: `./dotto_resources` is mounted read-write at `/app/resources` in the worker, which
  reads `ytdlp-cookies.txt` from it.
- Both `br-media` and `br-sandbox` are guarded by the always-on `egress-firewall`
  service (part of the default stack), which blocks private, loopback, link-local
  and metadata destinations. If you run the firewall outside compose instead,
  cover both bridges: `SANDBOX_BRIDGES="br-sandbox br-media"`.

Worker tuning (defaults shown):

```env
# MEDIA_MAX_CONCURRENT_PROCESSES=3
# MEDIA_MAX_CONCURRENT_REQUESTS=64
# MEDIA_JOB_TTL_SECONDS=600
# MEDIA_COMPRESS_TIMEOUT_SECONDS=900
# MEDIA_SUBNET=10.214.0.0/24
```

If the worker is unreachable, download and compression commands fail with a
service-unavailable error; there is no local fallback. See `src/media-worker/README.md` for the
HTTP API, environment variables, and containment checks.

</details>

### Optional: S3 overflow storage

Set the `Minio__*` values in `.env` (they are commented out in the example):

```env
Minio__BaseUrl='https://your_url'
Minio__AccessKey=''
Minio__SecretKey=''
Minio__BucketName=''
Minio__Region=''
```

This allows uploading media that doesn't fit into Discord's per-file limit
into your S3 storage. Without these, uploads that don't fit will be rejected.

### Optional: Cobalt

Cobalt is used first for Instagram URLs, then yt-dlp is tried:

```env
Downloader__Cobalt__BaseUrl='https://your_cobalt_instance'
Downloader__Cobalt__ApiKey='your_cobalt_api_key'
```

This is mostly to avoid yt-dlp sucking ass at getting reels.
If it works for you: great, don't bother with this.

### Optional: AI assistant

`/ai` and `.ai` use any OpenAI-compatible API. Reply to any delivered AI answer in Discord to
continue that conversation in a new message: the same author reuses their transcript id and
`/work`, while another author gets a new transcript id and a hardlink-forked copy of `/work`.
`ForkSession` remains scoped to the author's stored history only (it restores the conversation,
not the earlier session's `/work`). Set:

```env
Ai__BaseUrl='https://openrouter.ai/api/v1'
Ai__ApiKey='YOUR_API_KEY'
Ai__AssistantModel='your-model'
```

By itself, it needs no sandbox, Docker socket or gVisor. The assistant can chat and use
database-backed tools only. To stop it from advertising sandbox-backed tools
(downloads, shell, ffmpeg), add:

```env
Ai__Sandbox__Enabled='false'
```

If you leave the sandbox enabled without starting it, the assistant still
answers; tool calls fail with a clear "sandbox failed to start" message.

<details>
<summary><strong>Optional: AI sandbox</strong></summary>

The sandbox gives the assistant shell, download and ffmpeg tools that run in
short-lived containers. It is an optional feature that adds two compose services:
`sandboxd` (the only process with the Docker socket; the bot talks to it through a
typed API and has no Docker client itself) and a one-shot sandbox image pre-pull.
The sandbox bridge shares the always-on `egress-firewall` service. Start it by
adding `--profile sandbox` to the compose command from step 3 (and to `down` and
upgrades, since `docker compose down` does not stop profile services).

Keep `Ai__Sandbox__Enabled` at its default (`true`).

Choose the sandbox runtime:

**runc (simplest):** uses the Docker daemon's default runtime, with weaker isolation than gVisor.
Set `SANDBOX_USE_GVISOR=false` in `.env`.

**gVisor (stronger isolation, default):** install it once on the Docker host
and restart Docker. Leave `SANDBOX_USE_GVISOR` at its default (`true`). After changing gVisor or
sandbox images, verify numeric-UID execution and hardlinked `/work` fork behavior with the smoke
test described in `src/sandboxd/README.md`.

```bash
ARCH=$(uname -m)    # x86_64 or aarch64
VERSION=20261109.0
BASE=https://storage.googleapis.com/gvisor/releases/release/${VERSION}/${ARCH}

curl -fsSLO ${BASE}/gvisor.tar.bz2
curl -fsSLO ${BASE}/gvisor.tar.bz2.sha512
sha512sum -c gvisor.tar.bz2.sha512
sudo tar -xjf gvisor.tar.bz2 -C /usr/local/bin
sudo runsc install -- --host-uds=create
sudo systemctl restart docker
```

Verify with `docker info --format '{{json .Runtimes}}' | grep -o runsc`.
If gVisor is selected but `runsc` is missing, sandboxd logs a warning at startup
and sandbox tool calls fail until you install it or switch `SANDBOX_USE_GVISOR` to `false`.

#### Session work storage

Each AI session's `/work` persists across same-author continuations in a host tmpfs directory
(default `/dev/shm/dotto-sessions`) instead of a per-container tmpfs. In production this requires a
host tmpfs mount at the identical path in the `sandboxd` service
(`/dev/shm/dotto-sessions:/dev/shm/dotto-sessions` is in `docker-compose.yml`), `SANDBOX_SESSION_BASE`
set to that path, and `cap_add: [CHOWN, DAC_OVERRIDE, FOWNER]` on `sandboxd` so it can chown/prune
entries owned by per-caller UIDs. Size the host tmpfs for at least the 2 GiB session threshold plus
directory-entry/inode headroom (the daemon logs a startup warning if free space is below the
threshold). Reply to an AI answer in Discord to continue that conversation: a different author
gets a hardlink-forked copy of `/work` under their own UID, while `/storage` stays per-caller.
Sessions older than 24 hours are pruned, and size pressure wipes the largest sessions to a marker
file before a container starts. `sandboxd` uses 512 MiB of memory in compose to accommodate
hardlink-forking large trees; the fork cost is proportional to entry count, not copied bytes.

#### Recreating the sandbox network

`enable_icc`, the bridge name and the subnet are network creation-time options.
After changing any of them, recreate the network once:

```sh
# down removes the network; the next up recreates it with the new options
docker compose --profile sandbox down
docker compose --profile sandbox up -d
```

</details>

<details>
<summary><strong>Developing</strong></summary>

Want to set up the project locally?
You'll find a Docker Compose file with auxiliary services (PostgreSQL and a
locally built sandbox image) ready to go in the `deploy/` folder.
You'll probably also want to set up user secrets:
```sh
cd src/Dotto/Dotto.Bot # need to be in the project to set user secrets

dotnet user-secrets set "Discord:Token" "YOURTOKENHERE"

# Optionally, set up MinIO credentials if you have an S3 server:
dotnet user-secrets set "Minio:BaseUrl" "YOUR_S3_URL"
dotnet user-secrets set "Minio:BucketName" "YOUR_BUCKET_NAME"
dotnet user-secrets set "Minio:Region" "YOUR_S3_REGION"
dotnet user-secrets set "Minio:AccessKey" "YOUR_ACCESS_KEY"
dotnet user-secrets set "Minio:SecretKey" "YOUR_SECRET_KEY"

# Required: media worker (all yt-dlp and ffmpeg execution happens there)
dotnet user-secrets set "MediaWorker:BaseUrl" "http://localhost:8080"

# Optional, set up Cobalt credentials to use for certain URLs (currently: only instagram)
dotnet user-secrets set "Downloader:Cobalt:BaseUrl" "YOUR_COBALT_URL"
dotnet user-secrets set "Downloader:Cobalt:ApiKey" "YOUR_COBALT_KEY"

# Optional: AI settings — model, API key, base URL
dotnet user-secrets set "Ai:BaseUrl" "https://openrouter.ai/api/v1"
dotnet user-secrets set "Ai:ApiKey" "YOUR_API_KEY"
dotnet user-secrets set "Ai:AssistantModel" "deepseek/deepseek-v4-flash-0731" # You're absolutely right—

# Optional per-assistant overrides (falls back to top-level Ai values)
# dotnet user-secrets set "Ai:ChatAssistant:BaseUrl" "https://api.neuralwatt.com/v1"
# dotnet user-secrets set "Ai:ChatAssistant:ApiKey" "YOUR_OTHER_API_KEY"
# dotnet user-secrets set "Ai:ChatAssistant:Model" "mechaepstein"
# dotnet user-secrets set "Ai:ChatAssistant:ReasoningEffort" "Medium"
# dotnet user-secrets set "Ai:ChatAssistant:HistoryContextSize" "50"

# Optional: AI sandbox settings (sandbox containers for LLM tool execution)
# Host directory for per-user persistent storage (/storage in the sandbox). The
# Docker daemon resolves it on the host, so mount the same absolute path into the
# bot container. Defaults: /var/lib/dotto-sandbox (Linux),
# %TEMP%\dotto-sandbox-storage (Windows).
dotnet user-secrets set "Ai:Sandbox:StorageBasePath" "%TEMP%\dotto-sandbox-storage"
```

</details>
