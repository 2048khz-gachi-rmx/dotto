# Sandbox Image

```bash
docker buildx bake -f docker-bake.hcl sandbox --set '*.output=type=docker'
```

The image has no control plane. `sandboxd` starts the container with
`sleep infinity` and drives it through Docker exec and file transfer as the
caller's unprivileged numeric UID/GID (the image's `dotto` user is only a local
fallback), with `HOME=/tmp`. `/usr/local/bin/dotto-exec <pgid-file> <command>` is the exec wrapper: it puts
the command in its own process group under a shell, recording the group leader
PID so sandboxd can kill the whole tree on timeout or cancellation. Timeouts are
enforced by sandboxd, not inside the container.

## Layout

- `/work` — persistent session work directory bind-mounted from host tmpfs (downloads, outputs);
  preserved across same-author continuations and hardlink-forked for other callers
- `/storage` — per-caller persistent storage (bind mount), quota enforced by sandboxd
- `/storage/.dotto/sessions` — session overviews, read-only inside the sandbox
- `/etc/resolv.conf`, `/etc/gai.conf` — static files bind-mounted by sandboxd
  (gVisor cannot reach Docker's 127.0.0.11 embedded DNS)
- PID 1 — `sleep infinity`; the read-only rootfs has no writable paths except
  `/work` and `/tmp`

## Limits (enforced by sandboxd)

- **Output:** stdout and stderr share 10,000 characters; stderr keeps at least
  half, and an overflowing stream keeps its tail with a truncation marker.
- **Quota:** each file charges `max(256 KiB, size)`. A `PUT` over quota returns
  `507`; a command that pushes `/storage` usage over quota (and increases it) is
  killed.
- **Timeouts:** `"short"` 5s, `"long"` 300s, unset/other 20s. Cancellation kills
  the process group.
- **Paths:** confined to `/work` and `/storage`, realpath-resolved inside the
  container before any transfer.

## Contents

`python:3.13-slim`, shared non-free ffmpeg/ffprobe from `src/base-image`, and a
Debian userland (`bash`, coreutils, grep/sed/awk, find, tar, curl, jq, wget,
git, file, less, tree, bc, ps, lsof, time, xxd, zip/unzip/xz/zstd, dig, ping,
nc, ip/ss, whois, openssl, python3 + pip). `ripgrep` is included because the
session overviews under `/storage/.dotto/sessions/` are meant to be searched.
Charting: pinned matplotlib (Agg), numpy, Pillow, DejaVu fonts;
`MPLCONFIGDIR=/tmp/matplotlib`.

No compilers, ImageMagick, media suites beyond ffmpeg, or sudo. Runs as an
unprivileged numeric user with a read-only root filesystem; files created by
another caller in a forked `/work` stay owned by that caller and are read-only
to the current caller.
