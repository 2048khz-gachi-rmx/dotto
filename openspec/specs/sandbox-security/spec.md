# sandbox-security Specification

## Purpose
Hardens sandbox containers against breakout and privilege escalation, prevents credential leakage between bot and sandbox, confines file paths to the sandbox namespace, and keeps Docker API access out of the bot by routing lifecycle operations through the fixed-policy `sandboxd` sidecar.

## Requirements

### Requirement: Container Hardening
Every sandbox container SHALL be created with the following security settings:
- Read-only root filesystem
- All Linux capabilities dropped
- `no-new-privileges` security option enabled
- `/tmp` tmpfs (64MB); no `/work` tmpfs mount — `/work` is a session directory bound from host
  tmpfs, hardlink-forked from the source session on cross-user continuations, with per-caller
  unprivileged numeric UID execution and ownership-based isolation (see
  `sandbox-session-storage`)
- A hard process-count limit of 256 PIDs
- `dotto-sandbox=true` label applied
- `dotto-session-id={sessionId}` label applied
- `--rm` for auto-removal on stop
- No Docker socket mounted

#### Scenario: Hardened container created
- **WHEN** a sandbox container is created
- **THEN** it has `ReadonlyRootfs: true`, `CapDrop: ALL`, `SecurityOpt: ["no-new-privileges:true"]`, and a `PidsLimit` of 256

#### Scenario: No Docker socket mounted
- **WHEN** a sandbox container is created
- **THEN** the Docker socket is NOT mounted in the container

#### Scenario: Session work is per-caller and unprivileged
- **WHEN** a sandbox container is created for a caller
- **THEN** its `/work` bind source is that session's directory, the process runs as an unprivileged
  numeric UID derived from the caller id, and `HostConfig.Tmpfs` has `/tmp` only, with no `/work` key

#### Scenario: Forked files are owned by their original caller
- **WHEN** Bob forks Alice's work and attempts to write or chmod Alice's hardlinked file
- **THEN** the operation fails with a permission error while unlinking Bob's own hardlink succeeds
  and leaves Alice's file intact

#### Scenario: Owner writes in place
- **WHEN** Alice writes to her own hardlinked file after Bob forked it
- **THEN** the write succeeds and Bob's hardlink observes the updated content

### Requirement: Credential Isolation
The sandbox container SHALL NOT have access to the Discord bot token, the yt-dlp cookies file, database credentials, S3 access keys, LLM API keys, or any sandbox token. Its environment SHALL be empty: no control-plane token or socket path exists because there is no control plane inside the sandbox.

#### Scenario: No sandbox-owned environment variables
- **WHEN** a sandbox container is created
- **THEN** its environment contains no secrets (no `SANDBOX_TOKEN`, no `SANDBOX_SOCKET`)

#### Scenario: Bot secrets never enter the sandbox
- **WHEN** the bot configures a sandbox container
- **THEN** it does not pass the bot token, cookies path, connection string, or S3 credentials

### Requirement: No In-Sandbox Control Plane
Sandbox containers SHALL NOT run an HTTP control server. They SHALL be driven exclusively through `sandboxd` (Docker exec and file transfer) as the unprivileged image user, so commands and the control plane share no process, socket, or token. Optional `Ai:Sandbox:Token` SHALL authenticate the bot to `sandboxd` over the private network.

#### Scenario: No control process in the sandbox
- **WHEN** a sandbox container is inspected
- **THEN** PID 1 is `sleep infinity` and no HTTP listener or Python control server exists inside it

### Requirement: Docker Socket Containment
The bot SHALL NOT have access to the Docker socket or a Docker API client. Only the `sandboxd` sidecar SHALL hold `/var/run/docker.sock`, and it SHALL expose only a fixed typed API (`ensure`, `execute`, `file` get/put, `dispose`) with a hardcoded container template. Clients SHALL NOT be able to supply container configuration (image, binds, privileges, capabilities, network, runtime). Image pulls SHALL NOT be exposed; the sandbox image is pre-pulled by a separate compose service.

#### Scenario: Bot has no Docker access
- **WHEN** the deployment stack is inspected
- **THEN** the bot container has no Docker socket volume and no `DOCKER_HOST`, and only `sandboxd` mounts `/var/run/docker.sock`

### Requirement: Network Isolation
Sandbox containers SHALL be attached to the dedicated `sandbox` network, not the network carrying the bot's backend services. Inter-container communication on that network SHALL be disabled (`enable_icc=false`), so one sandbox cannot reach another. `sandboxd` SHALL live on a separate internal network and SHALL NOT be reachable from sandboxes, directly, through the bridge gateway, or through a published host port.

#### Scenario: Sandbox cannot reach backend services
- **WHEN** a sandbox container is created in production
- **THEN** it is attached only to the `sandbox` network and cannot reach PostgreSQL

#### Scenario: Sandbox cannot reach the Docker proxy
- **WHEN** a sandbox container is created
- **THEN** it has no route to sandboxd, including via the bridge gateway

#### Scenario: Sandboxes cannot reach each other
- **WHEN** two sandbox containers run on the `sandbox` network
- **THEN** neither can open a connection to the other, because inter-container communication is off

### Requirement: Egress Containment
Sandboxes SHALL have outbound internet access (curl, package-free searches) but SHALL NOT reach the host, the LAN, link-local/metadata addresses, CGNAT ranges, sandboxd, or other containers' published ports.

#### Scenario: Internet egress still works
- **WHEN** a sandbox fetches a public URL
- **THEN** the request succeeds

#### Scenario: LAN and metadata endpoints are blocked
- **WHEN** a sandbox connects to a LAN address or a link-local address
- **THEN** the connection is dropped

#### Scenario: Published host ports are blocked
- **WHEN** a sandbox connects to the bridge gateway on a port published by another container
- **THEN** the connection is dropped

### Requirement: Egress Filter Installation
The `sandbox` network SHALL pin a stable bridge name (`br-sandbox`) and explicit subnet so host rules can target it. A host-side filter SHALL drop non-public destinations and NEW host-bound connections on that bridge; same-bridge traffic SHALL be excluded because `br_netfilter` routes it through `FORWARD`. The filter SHALL be shipped as a compose sidecar (`egress-firewall`, host network + `NET_ADMIN`, image from `deploy/sandbox-egress/`) that applies the rules at startup and removes them on shutdown, so the stack is self-contained and survives restarts. PostgreSQL SHALL be published on `127.0.0.1` only. The rules are IPv4-only, so the sandbox network SHALL keep IPv6 disabled; enabling it removes the containment.

#### Scenario: Bot can still reach the sandbox API
- **WHEN** the bot calls the sandbox API over the shared bridge
- **THEN** the request succeeds despite the egress filter

#### Scenario: Egress filter is owned by the stack
- **WHEN** the compose stack is started
- **THEN** the `egress-firewall` sidecar applies the rules without any host unit or manual step

#### Scenario: Filter is re-applied on restart
- **WHEN** the `egress-firewall` container restarts
- **THEN** it re-applies the rules before exiting or idling

#### Scenario: Missing egress filter degrades safely
- **WHEN** the sidecar is not running
- **THEN** PostgreSQL remains unreachable because it is only published on loopback

### Requirement: Path Confinement
All sandbox file paths SHALL be confined to `/work` and `/storage`. The sandbox server SHALL resolve paths with `realpath` so symlinks cannot escape. For writes the *parent* directory is resolved, because the target file may not exist yet; a pre-existing symlink as the final path component is therefore not followed-but-also-not-resolved, which is acceptable because anything it could point at outside the allowed roots is either on the read-only rootfs or in the `64MB` `/tmp` tmpfs. The bot SHALL NOT resolve a sandbox-authored path in its own filesystem namespace.

The host-facing `UploadFile` tool SHALL reject paths that do not start with `/work/` or `/storage/`, and SHALL reject any path containing `..`. `DownloadMedia` SHALL let the server generate and deduplicate filenames rather than trusting a bot-computed path.

#### Scenario: Upload tool rejects path traversal
- **WHEN** the LLM calls `UploadFile` with a path containing `..`
- **THEN** the tool returns an error without uploading

#### Scenario: Symlink cannot escape the sandbox roots
- **WHEN** a file operation targets a symlink pointing outside `/work` and `/storage`
- **THEN** the sandbox server rejects the request

### Requirement: Bot-Owned Temp Files
Files that the handler must hold after the container stops SHALL be copied into a bot-owned temporary file at a bot-chosen path. The name SHALL be a bot-generated random GUID salted with the sandbox-supplied *extension* (which is validated as an extension only, never used as a path); the sandbox never supplies the path or the base name.

#### Scenario: Discord attachment uses a bot-generated temp name
- **WHEN** the handler buffers a sandbox file for Discord delivery
- **THEN** the temporary file is `dotto-ai-{guid}{extension}`, with the GUID generated by the bot and the extension taken from the sandbox file name
- **AND** no directory component from the sandbox path is used
