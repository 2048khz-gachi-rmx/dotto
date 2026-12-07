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

# Shared attributes, not built on its own (only reachable via `inherits`).
target "defaults" {
  attest = ["type=provenance,disabled=true"]
}

group "default" {
  targets = ["bot", "sandbox", "sandbox-firewall", "socket-protector"]
}

# The bot. Its Dockerfile builds in a separate SDK stage, so `mode=max` would
# export that whole stage - including `COPY . ./` and `dotnet publish`, which
# change on every commit - to the actions cache on every push. That cost ~90s
# per run and evicted the layers worth keeping, so cache only the final image.
target "bot" {
  inherits = ["defaults"]

  context = "."
  tags    = ["${REGISTRY}/dotto:latest"]

  cache-from = ["type=gha,scope=bot"]
  cache-to   = ["type=gha,scope=bot,mode=min,ignore-error=true"]
}

target "sandbox" {
  inherits = ["defaults"]

  context = "Dotto.Ai/sandbox-image"
  tags    = ["${REGISTRY}/dotto-sandbox:latest"]

  cache-from = ["type=gha,scope=sandbox"]
  cache-to   = ["type=gha,scope=sandbox,mode=min,ignore-error=true"]
}

# The two sidecars are a handful of RUN steps each and build in about a second,
# so they get no cache: uploading a cache entry costs more than rebuilding.
target "sandbox-firewall" {
  inherits = ["defaults"]

  context    = ".docker"
  dockerfile = "sandbox-egress/Dockerfile"
  tags       = ["${REGISTRY}/dotto-sandbox-firewall:latest"]
}

target "socket-protector" {
  inherits = ["defaults"]

  context    = ".docker"
  dockerfile = "socket-protector/Dockerfile"
  tags       = ["${REGISTRY}/dotto-socket-protector:latest"]
}
