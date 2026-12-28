# Spec Delta

## MODIFIED Requirements

### Requirement: Lazy Per-Session Container Creation
The sandbox SHALL NOT create the container at invocation time. Instead, the container SHALL be
created lazily on first use of a container operation (`EnsureStartedAsync`). The container name
SHALL be `sandbox-{sessionId}-{randomSuffix}`, where `sessionId` is the composite
`{ownerId}-{sixCharSessionId}` of the run and the random suffix avoids collisions between
concurrent runs.

#### Scenario: Container NOT created on invocation
- **WHEN** `ChatAssistant.Invoke()` is called
- **THEN** no Docker container is created yet

#### Scenario: Container created on first tool use
- **WHEN** the LLM calls a container-backed tool
- **THEN** a new Docker container is created with a `sandbox-{ownerId}-{sixCharSessionId}-{randomSuffix}` name and the image configured on sandboxd (`SANDBOX_IMAGE`)

#### Scenario: Subsequent tool calls reuse same container
- **WHEN** a container-backed tool is called a second time
- **THEN** the existing container is reused (no second container created)

### Requirement: Configurable Resource Limits
The container SHALL be created with resource limits from `SandboxOptions`:
- CPU: `SandboxOptions.CpuCount`
- Memory: `SandboxOptions.MemoryMb` (swap is disabled by setting it equal to memory)
- Process count: a hard limit of 256 PIDs
- `/tmp` tmpfs: 64MB

`/work` is no longer a per-container tmpfs and SHALL NOT be subject to the container's
`WorkTmpfsMb` limit; it SHALL be the session work directory mounted by `sandbox-session-storage`.

#### Scenario: Resource limits applied
- **WHEN** a sandbox container is created
- **THEN** its CPU, memory and pids limits match the configured values and `/tmp` is a 64MB tmpfs

#### Scenario: Work is not a container tmpfs
- **WHEN** a sandbox container is created
- **THEN** `/work` is a bind-mounted persistent session directory (not a POSIX sticky bit); no
  `/work` tmpfs entry exists in the container's host configuration

## REMOVED Requirements

### Requirement: Ephemeral Work Directory
**Reason**: `/work` now persists across continuations of the same reply chain on host tmpfs; the
per-container ephemeral tmpfs is replaced by session storage keyed by author id and session id.

**Migration**: Use `sandbox-session-storage` for `/work` persistence, hardlink fork, ownership-based
isolation, bind mounting and pruning; remove `SANDBOX_WORK_TMPFS_MB` and configure the session
storage base on a host tmpfs path.
