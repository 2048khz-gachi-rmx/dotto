# Spec Delta

## ADDED Requirements

### Requirement: Downloads live in the session work directory

Files downloaded by `DownloadMedia` SHALL be stored under `/work/downloads/` in the chain's
persistent session work directory rather than a per-container ephemeral directory, so a
continuation of the same reply chain can read and edit earlier downloads. Those files SHALL be
subject to the hardlink-forked per-caller permissions and pruning rules of
`sandbox-session-storage`.

#### Scenario: Download survives continuation

- **WHEN** the assistant downloads a video into `/work/downloads/video.mp4` and a later
  continuation of the same reply chain starts
- **THEN** `/work/downloads/video.mp4` is readable in the later container

#### Scenario: Other callers cannot delete downloads

- **WHEN** a different user forks the chain into their own workspace and runs a destructive command
  in `/work`
- **THEN** the earlier user's downloaded files remain intact
