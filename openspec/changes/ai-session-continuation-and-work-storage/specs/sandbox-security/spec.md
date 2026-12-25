# Spec Delta

## MODIFIED Requirements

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
