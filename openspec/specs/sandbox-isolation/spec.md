# sandbox-isolation Specification

## Purpose
Defines how the host reaches a sandbox (transport, authentication, socket lifecycle) and what a sandbox cannot reach (peers, host, LAN) while retaining public internet egress.

## Requirements

### Requirement: No control channel inside the sandbox

Sandbox containers SHALL NOT listen on any socket or publish any port. The bot SHALL reach the sandbox only through `sandboxd`, which runs commands via Docker exec and transfers files via the Docker API. `sandboxd` SHALL sit on the internal `docker_socket` network reachable by the bot, never by sandboxes.

#### Scenario: Sandbox has no listener

- **WHEN** a sandbox container is inspected
- **THEN** it exposes no ports and no control socket exists in its filesystem

#### Scenario: sandboxd is not reachable from the sandbox

- **WHEN** a sandbox tries to reach `sandboxd`
- **THEN** the connection fails: the sandbox is only on the `sandbox` network, which `sandboxd` is not attached to

### Requirement: Sibling sandboxes cannot reach each other

The sandbox network SHALL have inter-container communication disabled, and neither the bot nor `sandboxd` SHALL be attached to that network. Sandboxes SHALL NOT be able to open connections to another sandbox or to the bot over the sandbox bridge.

#### Scenario: Sandbox-to-sandbox connection

- **WHEN** one sandbox attempts a TCP connection to another sandbox's bridge address
- **THEN** the connection is blocked

#### Scenario: Bot and sandboxd are not on the sandbox bridge

- **WHEN** the production stack is inspected
- **THEN** neither the bot nor `sandboxd` is attached to the `sandbox` network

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
