# Static, scratch-based sidecar: the only process allowed to talk to the Docker socket.
FROM golang:1.24-bookworm AS build
WORKDIR /src
COPY go.mod ./
COPY . .
ENV CGO_ENABLED=0 GOOS=linux
RUN go build -trimpath -ldflags='-s -w' -o /out/sandboxd ./cmd/sandboxd

FROM scratch
COPY --from=build /out/sandboxd /sandboxd
# Runs as root (still no capabilities via compose cap_drop: ALL): it must open the
# root:docker 0660 Docker socket and provision the root-owned storage bind mount.
EXPOSE 8080
ENTRYPOINT ["/sandboxd"]
