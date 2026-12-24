# Development environment

Local infrastructure for developing Dotto.

## Starting

```bash
cd deploy
docker compose up -d
```

- **postgres** — listens on `localhost:5999`
- **base-image** — builds `dotto-base:latest` (Python + non-free FFmpeg), used by the media-worker and sandbox builds
- **media-worker** — builds `dotto-media-worker:latest`, listens on `localhost:8080`
- **sandbox-image** — builds `dotto-sandbox:latest` locally and exits

## Running the bot

The bot has no Docker client. All sandbox operations go through the `sandboxd`
sidecar (started by the dev compose, published on `127.0.0.1:8081`); point the
bot at it:

```bash
dotnet run --project src/Dotto/Dotto.Bot
```

`sandboxd` is the only service with the Docker socket (`/var/run/docker.sock`).

Configure the bot's worker client with user secrets (see the top-level `README.md`):

```bash
dotnet user-secrets set "MediaWorker:BaseUrl" "http://localhost:8080"
```

## Sandbox in development

Development uses runc: the dev compose sets `SANDBOX_USE_GVISOR=false` and
`SANDBOX_NETWORK=""` for sandboxd, so no `runsc` install is needed and
sandboxes use the default `docker0` bridge. The production `br-sandbox` egress
firewall does not apply; other host/LAN access is best-effort.

Postgres is loopback-only, so a dev sandbox cannot reach it through the host. Other host/LAN access is best-effort; use the production compose if you need the same egress guarantees.

Production runtime setup is in the repository `README.md`.

## Sidecar images

CI publishes `sandbox-firewall` and `sandboxd`. To build locally:

```sh
docker build -f deploy/sandbox-egress/Dockerfile \
  -t ghcr.io/2048khz-gachi-rmx/dotto-sandbox-firewall:latest deploy
docker build -t ghcr.io/2048khz-gachi-rmx/dotto-sandboxd:latest src/sandboxd
```
