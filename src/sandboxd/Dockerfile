# Static, scratch-based sidecar: the only process allowed to talk to the Docker socket.
FROM golang:1.24-bookworm AS build
WORKDIR /src
COPY go.mod ./
COPY . .
ENV CGO_ENABLED=0 GOOS=linux
RUN go build -trimpath -ldflags='-s -w' -o /out/sandboxd ./cmd/sandboxd

FROM scratch
COPY --from=build /out/sandboxd /sandboxd
USER 65534:65534
EXPOSE 8080
ENTRYPOINT ["/sandboxd"]
