# Build definitions for every image this repo publishes.
#
# CI runs `docker/bake-action` against this file, which builds all targets
# concurrently in a single BuildKit (see .github/workflows/docker-image.yml).
# Locally, from the repo root (always pass -f: bake otherwise also tries to
# read the deployment docker-compose.yml, which fails without a .env):
#
#   docker buildx bake -f docker-bake.hcl --print   # resolve and show, build nothing
#   docker buildx bake -f docker-bake.hcl bot --set '*.output=type=docker'

variable "REGISTRY" {
  default = "ghcr.io/2048khz-gachi-rmx"
}

# Image tag for every target. CI sets this to `latest` for master builds and to
# `branch-<name>` for manually dispatched branch builds, so a feature branch can
# be deployed without ever overwriting `latest`. Both variables can also be
# overridden from the environment (bake reads env vars of the same name).
variable "TAG" {
  default = "latest"
}

# Shared attributes, not built on its own (only reachable via `inherits`).
target "defaults" {
  attest = ["type=provenance,disabled=true"]
}

group "default" {
  targets = ["bot", "media-worker", "sandbox", "sandbox-firewall", "sandboxd"]
}

# Shared runtime for media-worker and sandbox: Python 3.13 plus the non-free
# FFmpeg shared libraries. Not deployed on its own; both children inherit its
# layers through the named build context `base` (contexts = target:base), so
# those layers are stored once on disk instead of duplicated per image.
target "base" {
  inherits = ["defaults"]

  context = "src/base-image"
  tags    = ["${REGISTRY}/dotto-base:${TAG}"]
}

# The bot. Its Dockerfile builds in a separate SDK stage, so `mode=max` would
# export that whole stage - including `COPY . ./` and `dotnet publish`, which
# change on every commit - to the actions cache on every push. That cost ~90s
# per run and evicted the layers worth keeping, so cache only the final image.
target "bot" {
  inherits = ["defaults"]

  context    = "."
  dockerfile = "src/Dotto/Dockerfile"
  tags    = ["${REGISTRY}/dotto:${TAG}"]

  cache-from = ["type=gha,scope=bot"]
  cache-to   = ["type=gha,scope=bot,mode=min,ignore-error=true"]
}

# All yt-dlp / ffmpeg execution. Starlette/uvicorn ASGI server plus media tools
# from the shared `base` target; rebuilt when server.py, worker.py,
# requirements.txt or the Dockerfile changes.
target "media-worker" {
  inherits = ["defaults"]

  context  = "src/media-worker"
  contexts = { base = "target:base" }
  tags     = ["${REGISTRY}/dotto-media-worker:${TAG}"]

  cache-from = ["type=gha,scope=media-worker"]
  cache-to   = ["type=gha,scope=media-worker,mode=min,ignore-error=true"]
}

target "sandbox" {
  inherits = ["defaults"]

  context  = "src/sandbox-image"
  contexts = { base = "target:base" }
  tags     = ["${REGISTRY}/dotto-sandbox:${TAG}"]

  cache-from = ["type=gha,scope=sandbox"]
  cache-to   = ["type=gha,scope=sandbox,mode=min,ignore-error=true"]
}

# The two sidecars are a handful of RUN steps each and build in about a second,
# so they get no cache: uploading a cache entry costs more than rebuilding.
target "sandbox-firewall" {
  inherits = ["defaults"]

  context    = "deploy"
  dockerfile = "sandbox-egress/Dockerfile"
  tags       = ["${REGISTRY}/dotto-sandbox-firewall:${TAG}"]
}

target "sandboxd" {
  inherits = ["defaults"]

  context    = "src/sandboxd"
  dockerfile = "Dockerfile"
  tags       = ["${REGISTRY}/dotto-sandboxd:${TAG}"]

  cache-from = ["type=gha,scope=sandboxd"]
  cache-to   = ["type=gha,scope=sandboxd,mode=min,ignore-error=true"]
}
