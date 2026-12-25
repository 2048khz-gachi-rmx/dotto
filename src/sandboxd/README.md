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
| `POST` | `/sessions/{sessionId}/ensure` | Create/start the container (body: `{"callerId": "123", "forkFromSessionId": "456-abc123"}`; `forkFromSessionId` optional); idempotent |
| `POST` | `/sessions/{sessionId}/execute` | Run a shell command with timeout tier; cancellation kills the process group |
| `GET`  | `/sessions/{sessionId}/file?path=...` | Stream a file out |
| `PUT`  | `/sessions/{sessionId}/file?path=...&dedupe=1` | Stream a file in |
| `DELETE` | `/sessions/{sessionId}` | Stop and remove the container (kill after 5s) |

Session IDs are validated as `[A-Za-z0-9_.-]{1,64}`; the bot uses the composite
`{ownerId}-{sessionId}` key. File paths are confined to `/work` and `/storage` and
realpath-resolved inside the container before any transfer.

Each session's `/work` is a persistent bind-mounted directory under `SANDBOX_SESSION_BASE`
(`{base}/{sessionId}/work`), not a per-container tmpfs. A same-author continuation reuses the
directory; a cross-user continuation passes `forkFromSessionId` and gets a hardlink tree of the
source's regular files in real directories owned by the new caller's UID (symlinks, special files
and the wipe marker are skipped; no bytes are copied). Each container runs as a numeric UID
assigned sequentially from `100000` and stored root-only in `{base}/.callers.json`; `/storage`
remains per-caller. Container disposal and reaping leave `/work` intact.

Creation time is recorded once in `{base}/{sessionId}/.created` outside `work/`. Sessions older
than `SANDBOX_SESSION_MAX_AGE` are deleted at startup and on the sweep interval. Before a container
starts, total session usage (regular files' `st_blocks * 512`, hardlinked inodes counted once) is
measured; if it exceeds `threshold * (1 - percent/100)`, the largest sessions (ties by session key)
are wiped to a single zero-byte, read-only file named
`FILES WIPED BY SANDBOX DAEMON DUE TO FILESIZE CONSTRAINTS`. Active sessions may be wiped, and a
failed wipe aborts pruning with a logged error. Forking and pruning run under one lifecycle mutex
with ensure/dispose/reaping; a fork from an active source returns HTTP 409, and a fork into an
existing target `work/` conflicts (an aborted start removes its unstarted target root).

### gVisor verification

With `SANDBOX_USE_GVISOR=true`, confirm numeric-UID execution and hardlink behavior after deploying
(the same smoke test run against the dev compose uses runc):

```sh
# 1. Start the stack with gVisor and create two sessions for different callers via the bot or the
#    sandboxd API, posting forkFromSessionId for the second. Inspect a running sandbox container:
docker ps --filter label=dotto-sandbox=true --format '{{.ID}}'
cid=$(docker ps -q --filter label=dotto-sandbox=true | head -1)
docker inspect "$cid" --format 'User={{.Config.User}} Tmpfs={{json .HostConfig.Tmpfs}}'
#    Expect User=<uid>:<uid> (100000+), Tmpfs only {"/tmp":"size=64M"}, and /work bound from
#    /dev/shm/dotto-sessions/<owner>-<session>/work.

# 2. In the first session's container write /work/edit.png; in the forked session verify:
#    cat /work/edit.png succeeds, echo x >> /work/edit.png and chmod fails with Permission denied,
#    rm /work/edit.png succeeds locally, and the source session's file is unchanged.
#    In the source session, an in-place write to edit.png is visible through the fork's hardlink.
#    The same checks are automated in Go: go test ./... in src/sandboxd.
```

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
| `SANDBOX_STORAGE_QUOTA_MB` | `200` | /storage quota (min 256 KiB charge per file) |
| `SANDBOX_SESSION_BASE` | `/dev/shm/dotto-sessions` | Host tmpfs directory for persistent session `/work` |
| `SANDBOX_SESSION_THRESHOLD_MB` | `2048` | Target maximum total session storage, MiB |
| `SANDBOX_SESSION_PER_SESSION_PERCENT` | `25` | Headroom percent; pressure boundary is `threshold * (1 - p/100)` |
| `SANDBOX_SESSION_MAX_AGE` | `24h` | Delete sessions older than this by creation marker |
| `SANDBOX_SESSION_SWEEP_INTERVAL` | `1h` | Periodic stale-session sweep interval |
| `SANDBOX_START_TIMEOUT` | `30s` | Readiness timeout |
| `SANDBOX_WALL_CLOCK_TIMEOUT` | `15m` | Reaper timeout for orphan containers |
| `SANDBOX_PIDS_LIMIT` | `256` | Process count limit |
| `DOCKER_HOST` | `unix:///var/run/docker.sock` | Docker daemon address |

Invalid session settings (empty base, non-positive threshold/age/interval, percentage outside
0..100, or unparseable values) fail startup naming the offending environment variable.

The compose service pins the same settings through the environment instead of appsettings, so the
container-template policy lives in one place (this process), not in the bot. sandboxd needs
`cap_add: [CHOWN, DAC_OVERRIDE, FOWNER]` to create/chmod/prune entries owned by other UIDs, and the
host tmpfs directory must be bind-mounted at the identical path into sandboxd. Size the host tmpfs
for at least the configured threshold (2 GiB by default) plus dirent/inode headroom; raise
sandboxd's memory limit from 64 MiB (the compose files use 512 MiB) because hardlink-forking a
large tree reads directory entries in memory. Fork cost is proportional to the number of source
entries, not bytes; the daemon logs the entry count and duration. `dotto-sandbox` sets
`ENV HOME=/tmp` so tools run correctly under any numeric caller UID.
