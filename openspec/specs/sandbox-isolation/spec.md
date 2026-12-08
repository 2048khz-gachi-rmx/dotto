# sandbox-isolation Specification

## Purpose
Defines how the host reaches a sandbox (transport, authentication, socket lifecycle) and what a sandbox cannot reach (peers, host, LAN) while retaining public internet egress.

## Requirements

### Requirement: Production control channel uses a per-session Unix socket

When sandboxes run on a named Docker network, the sandbox API SHALL listen on a Unix-domain socket inside a per-session directory that is bind-mounted into the sandbox, and the container SHALL NOT publish a TCP port. When no network name is configured (development), the API MAY use a loopback-published TCP port.

#### Scenario: Production transport

- **WHEN** a sandbox starts with a configured network name
- **THEN** the container publishes no host port, a socket exists at the session's socket path, and the bot reaches `/ping` through that path

#### Scenario: Development transport

- **WHEN** no network name is configured
- **THEN** the API is published on `127.0.0.1` only and no Unix socket is required

### Requirement: Every control request is authenticated

Every request on either transport SHALL carry the per-container token in `X-Sandbox-Token`. A missing or invalid token SHALL return HTTP 401 and close the connection; the Unix socket SHALL NOT be treated as an authentication substitute. A server whose own `SANDBOX_TOKEN` is unset SHALL answer every request `503` and close the connection rather than serve unauthenticated, and a verb outside the four endpoints SHALL be answered `501` before authentication is considered.

#### Scenario: Missing token over the socket

- **WHEN** a request arrives without a token
- **THEN** the server responds 401 with `Connection: close` and does not process the request body

#### Scenario: Valid token over the socket

- **WHEN** a request carries the container's token
- **THEN** the request is processed normally

#### Scenario: Server started without a token

- **WHEN** the container has no `SANDBOX_TOKEN` and a request arrives
- **THEN** the server answers 503, closes the connection, and processes nothing

### Requirement: Socket lifecycle is per-session and self-cleaning

Each sandbox session SHALL use a unique socket path. The server SHALL unlink a stale socket file before binding, and the host SHALL remove the session's socket directory when the container is disposed.

#### Scenario: Stale socket file

- **WHEN** the server starts and the socket path already exists as a leftover file
- **THEN** it removes the file and binds successfully

#### Scenario: Teardown

- **WHEN** the sandbox container is stopped or the session ends
- **THEN** the session's socket directory no longer exists and a later session gets a fresh path

### Requirement: Sibling sandboxes cannot reach each other

The sandbox network SHALL have inter-container communication disabled, and the bot SHALL NOT be attached to that network. Sandboxes SHALL NOT be able to open connections to another sandbox's API or to the bot over the sandbox bridge.

#### Scenario: Sandbox-to-sandbox connection

- **WHEN** one sandbox attempts a TCP connection to another sandbox's bridge address
- **THEN** the connection is blocked

#### Scenario: Bot is not on the sandbox bridge

- **WHEN** the production stack is inspected
- **THEN** the bot container's networks do not include the sandbox network

### Requirement: Internet-only egress

Sandboxes SHALL be able to reach public internet destinations but SHALL NOT reach the following
destinations, which the host-side filter drops for the sandbox bridge: `0.0.0.0/8`, `10.0.0.0/8`,
`100.64.0.0/10`, `127.0.0.0/8`, `169.254.0.0/16`, `172.16.0.0/12`, `192.0.0.0/24`,
`192.168.0.0/16`, `224.0.0.0/4` and `240.0.0.0/4`. Domain names SHALL continue to resolve through
the configured resolvers.

#### Scenario: Public destination

- **WHEN** a sandbox requests a public HTTPS URL
- **THEN** the request succeeds

#### Scenario: Host or LAN destination

- **WHEN** a sandbox requests a private-range address, a host loopback port, or a sibling container's published port
- **THEN** the connection is dropped

#### Known gaps: `198.18.0.0/15` (benchmarking), the documentation ranges `192.0.2.0/24`,
`198.51.100.0/24`, `203.0.113.0/24`, `192.88.99.0/24`, and ports published on a public host IP (the
rules key on the pre-DNAT destination and `INPUT` from the bridge, while DNATed published ports
traverse `FORWARD`) are not filtered today. Closing them is a change to `.docker/sandbox-egress.sh`,
not to this contract.
