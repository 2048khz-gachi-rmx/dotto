# sandboxd

The only process in the deployment allowed to talk to the Docker daemon. It exposes a fixed, typed
API to the bot and owns the whole sandbox container lifecycle so the bot never holds a Docker API
client.

It listens on TCP (`:8080` by default). In deployment it sits on the internal `docker_socket`
network, reachable only by the bot; in development it publishes `127.0.0.1:8081`. It is the only
process with `/var/run/docker.sock`, and it survives restarts without losing the ability to reap
orphaned containers (they carry the `dotto-sandbox` label).

## API

| Method | Path | Purpose |
| --- | --- | --- |
| `POST` | `/sessions/{sessionId}/ensure` | Create/start the container (body: `{"callerId": "123"}`); idempotent |
| `POST` | `/sessions/{sessionId}/execute` | Run a shell command with timeout tier; cancellation kills the process group |
| `GET`  | `/sessions/{sessionId}/file?path=...` | Stream a file out |
| `PUT`  | `/sessions/{sessionId}/file?path=...&dedupe=1` | Stream a file in |
| `DELETE` | `/sessions/{sessionId}` | Stop and remove the container (kill after 5s) |

Session IDs are validated as `[A-Za-z0-9_.-]{1,64}`. File paths are confined to `/work` and
`/storage` and realpath-resolved inside the container before any transfer.

Commands run through `/usr/local/bin/dotto-exec` inside the sandbox image, which puts the
command in its own process group with a hard timeout. Cancelling the HTTP request kills the
process group. Output is capped at 10,000 characters (tail kept, stderr keeps at least half).
The `/storage` quota is enforced by sandboxd polling the caller's host storage directory; a
command that grows it over quota (and increases it) is killed, and `PUT /file` returns 507.

## Configuration

Environment variables:

| Variable | Default | Meaning |
| --- | --- | --- |
| `SANDBOXD_LISTEN` | `:8080` | Listen address (TCP) |
| `SANDBOXD_TOKEN` | unset | Optional shared secret checked against `X-Sandboxd-Token` |
| `SANDBOX_IMAGE` | `dotto-sandbox:latest` | Image tag for per-session containers |
| `SANDBOX_NETWORK` | `sandbox` | Docker network (empty in development) |
| `SANDBOX_USE_GVISOR` | `true` | `false` selects the daemon default runtime |
| `SANDBOX_STORAGE_BASE` | `/var/lib/dotto-sandbox` | Host storage root, bound as `/storage` |
| `SANDBOX_DNS_SERVERS` | `1.1.1.1,8.8.8.8` | Resolvers inside the sandbox |
| `SANDBOX_CPU_COUNT` | `1` | CPU quota |
| `SANDBOX_MEMORY_MB` | `1536` | Memory (== swap, no swap) |
| `SANDBOX_WORK_TMPFS_MB` | `1024` | /work tmpfs size |
| `SANDBOX_STORAGE_QUOTA_MB` | `200` | /storage quota (min 256 KiB charge per file) |
| `SANDBOX_START_TIMEOUT` | `30s` | Readiness timeout |
| `SANDBOX_WALL_CLOCK_TIMEOUT` | `15m` | Reaper timeout for orphan containers |
| `SANDBOX_PIDS_LIMIT` | `256` | Process count limit |
| `DOCKER_HOST` | `unix:///var/run/docker.sock` | Docker daemon address |

The compose service pins the same settings through the environment instead of appsettings, so the
container-template policy lives in one place (this process), not in the bot.
