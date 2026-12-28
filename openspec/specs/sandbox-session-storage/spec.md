# sandbox-session-storage Specification

## Purpose
Persists each session's `/work` directory on a host tmpfs keyed by author id and session id, forks
prior work into a new session's directory with hardlinks instead of copying data, isolates callers
with per-caller UIDs and ownership-based isolation, and bounds storage through age and size
pruning.

## Requirements

### Requirement: Session work directory is keyed by author and session id

sandboxd SHALL store each session's `/work` under the session storage base in a directory keyed by
the `(authorId, sessionId)` tuple of that session's stored history and bind-mount it at `/work`
instead of a per-container tmpfs. A same-author continuation reuses that directory; a different
author's continuation gets a new directory for the new key. `/storage` SHALL remain per-caller.
Container teardown SHALL leave work intact; only pruning removes it.

#### Scenario: Work survives container teardown

- **WHEN** an invocation writes files under `/work`, finishes, and a same-author continuation starts
- **THEN** the earlier files are present under `/work` in the later container

#### Scenario: Distinct authors with the same six-character id

- **WHEN** two authors happen to use the same six-character session id
- **THEN** their `/work` directories are distinct because the author id is part of the key

#### Scenario: Container disposal preserves work

- **WHEN** the bot disposes the sandbox or the reaper stops an orphaned container
- **THEN** the session work directory and its contents remain

### Requirement: Session backing is temporary host storage

The session storage base SHALL reside on tmpfs provided by the deployment, so session work
directories survive sandboxd and container restarts but are lost on machine restart. The storage
base path SHALL be configurable on sandboxd, defaulting to `/dev/shm/dotto-sessions`.

#### Scenario: Machine restart clears sessions

- **WHEN** the machine hosting sandboxd restarts
- **THEN** prior session work directories are gone and new sessions start with empty work
  directories

#### Scenario: Configured storage base

- **WHEN** sandboxd runs with `SANDBOX_SESSION_BASE` set
- **THEN** session directories are created and mounted from that path

### Requirement: Cross-user continuation forks a hardlink tree

When `ensure` is given `ForkFromSessionId`, sandboxd SHALL populate the target `work/` with real
directories owned by the new caller and hardlinks to the source's regular files, without copying
bytes or following symlinks. Symlinks, special files and the wipe marker SHALL NOT be copied.

#### Scenario: Bob forks Alice's edited image

- **WHEN** Bob continues Alice's answer and Alice had written `/work/edit.png`
- **THEN** Bob's `/work/edit.png` is a hardlink to Alice's file, readable by Bob, with no data copy

#### Scenario: Nested directories are usable

- **WHEN** Alice's `/work/downloads/video.mp4` is forked into Bob's workspace
- **THEN** Bob's `downloads/` is a real writable directory containing a hardlink to the video, so
  Bob can add or replace files inside it

#### Scenario: Local override leaves the source intact

- **WHEN** Bob unlinks or replaces `/work/edit.png` in his workspace
- **THEN** Alice's `/work/edit.png` link and content remain unchanged

#### Scenario: Symlinks are not followed

- **WHEN** the source workspace contains a symlink pointing outside its root
- **THEN** the fork does not follow or copy it and never touches outside content

#### Scenario: Wiped source forks an empty workspace

- **WHEN** Bob forks from a source whose `/work` contains only the pressure wipe marker
- **THEN** Bob's `/work` starts empty without the marker

### Requirement: Per-caller UIDs and ownership-based isolation

Each container SHALL run as an unprivileged numeric UID derived from the caller. Forked directories
SHALL be owned by the new caller's UID; hardlinked regular files SHALL retain their original owner
and mode. A file's owner SHALL be able to write it in place even when other sessions hold hardlinks
to it, propagating the edit. A different UID SHALL NOT write or chmod that file, but SHALL be able
to unlink its own link from its own writable directories. No link-count restriction SHALL apply.

#### Scenario: Bob cannot mutate Alice's file

- **WHEN** Bob forks Alice's chain and attempts to write or chmod Alice's hardlinked `edit.png`
- **THEN** the operation fails with a permission error, while unlinking Bob's own link succeeds and
  leaves Alice's link intact

#### Scenario: Alice edits her own file in place

- **WHEN** Alice continues after Bob forked her `edit.png` and writes to her own link
- **THEN** the write succeeds and Bob's hardlink sees the updated content

#### Scenario: Bob overrides locally

- **WHEN** Bob unlinks his `edit.png` link and writes a new file at that path
- **THEN** Bob's workspace has his own version while Alice's file is unchanged

#### Scenario: Symlinks are not followed

- **WHEN** a workspace contains a symlink pointing outside its root
- **THEN** sandboxd walks do not follow it and never touch the target

### Requirement: Stale sessions are deleted after 24 hours

A session SHALL be stale when its creation time exceeds the configured max age (default 24 hours).
Creation time SHALL be set once in a marker outside `/work` and SHALL NOT move with content changes
or continuations. Stale session directories SHALL be deleted on sandboxd startup and at each
periodic sweep (default interval one hour).

#### Scenario: Startup sweep deletes an old session

- **WHEN** sandboxd starts and a session was created more than 24 hours earlier
- **THEN** that session's work directory is deleted

#### Scenario: Timer sweep deletes an old session

- **WHEN** a session crosses 24 hours of age while sandboxd is running
- **THEN** the next periodic sweep deletes its work directory

#### Scenario: Recent session is kept

- **WHEN** a session was created less than 24 hours earlier
- **THEN** the sweep leaves its work directory intact

#### Scenario: Continued session is still old

- **WHEN** an existing session older than 24 hours is continued and sees container activity
- **THEN** its age is still measured from original creation, so pruning treats it as stale

#### Scenario: Unlinking shared data keeps other links

- **WHEN** a stale session is deleted while another session holds hardlinks to its files
- **THEN** only the stale session's links are removed and the other session's files remain intact

#### Scenario: Sweep failure does not stop the daemon

- **WHEN** one stale session directory cannot be removed
- **THEN** the failure is logged and other sessions and sandbox operations continue

### Requirement: Size pressure wipes largest sessions before sandbox start

Before creating a container, sandboxd SHALL sum `st_blocks * 512` of regular files across all
session work dirs, counting each `(dev, ino)` once and not following symlinks. If total exceeds
`threshold * (1 - perSessionPercent / 100)`, it SHALL repeatedly wipe the largest session (ties by
session key) until at or below the boundary, terminating on repeated wipe errors; active sessions
MAY be wiped.

#### Scenario: Below threshold is untouched

- **WHEN** total session size is at or below `threshold * (1 - perSessionPercent / 100)`
- **THEN** no session contents are wiped before the container starts

#### Scenario: Pressure wipes the largest session

- **WHEN** total session size exceeds the boundary and one session is the largest
- **THEN** that session's contents are deleted and its `/work` contains only the marker file

#### Scenario: Pressure wipes repeatedly until under the boundary

- **WHEN** wiping the largest session still leaves the total above the boundary
- **THEN** the next largest session is wiped as well, repeating until the total is at or below the
  boundary

#### Scenario: Shared hardlinks are counted once

- **WHEN** Alice and Bob's sessions hold hardlinks to the same 100 MiB file
- **THEN** size calculation counts those bytes once, not twice

#### Scenario: Equal-size largest sessions

- **WHEN** two or more sessions tie for largest
- **THEN** the one with the lexicographically smallest session key is wiped first

#### Scenario: Active session may be wiped

- **WHEN** a running session holds the largest `/work` and total size exceeds the boundary
- **THEN** its contents are wiped and the running container observes the removed files

#### Scenario: Size accounting does not escape session storage

- **WHEN** a session work directory contains symlinks pointing outside the session storage base
- **THEN** size calculation does not follow them and does not measure or delete outside content

#### Scenario: Concurrent sandbox starts serialize pruning

- **WHEN** two sessions are ensured at the same time and pressure pruning is needed
- **THEN** pruning and forking run without races that corrupt or double-wipe directories

#### Scenario: Wipe failure does not wedge the daemon

- **WHEN** removing a largest session's contents fails repeatedly
- **THEN** pruning aborts or skips that session with a logged error rather than looping forever

### Requirement: Wiped sessions contain only the constraint marker

Wiping SHALL remove every file and subdirectory in that session's `/work`, including hidden
entries, and leave a single zero-byte, read-only file named
`FILES WIPED BY SANDBOX DAEMON DUE TO FILESIZE CONSTRAINTS` owned by the daemon. The session
directory SHALL remain usable for continuation.

#### Scenario: Marker name is exact

- **WHEN** a session is wiped due to size pressure
- **THEN** its `/work` contains exactly the zero-byte file
  `FILES WIPED BY SANDBOX DAEMON DUE TO FILESIZE CONSTRAINTS` and no other entries

#### Scenario: Wiped session remains continuable

- **WHEN** a session whose contents were wiped is later continued
- **THEN** `/work` starts with the marker file and the session still runs

### Requirement: Fork consistency and busy checks

sandboxd SHALL serialise container ensure, disposal, reaping, forking and pruning under one
lifecycle mutex, and SHALL refuse with HTTP 409 busy a fork whose `ForkFromSessionId` is an active
session. A missing source `work/` SHALL fork an empty workspace; an existing target `work/` SHALL
conflict, and aborted starts SHALL remove unstarted roots.

#### Scenario: Fork from an active source

- **WHEN** a different caller ensures with `ForkFromSessionId` while that source session is active
- **THEN** sandboxd returns 409 busy and the source container is left running

#### Scenario: Sequential cross-user continuation

- **WHEN** Alice's container is disposed and Bob ensures with `ForkFromSessionId` for Alice
- **THEN** Bob's directory is created from Alice's final state with Bob's caller `/storage`

#### Scenario: Source work was pruned

- **WHEN** Bob forks from an answer older than 24 hours whose source directory was deleted
- **THEN** Bob's `/work` starts empty and the run proceeds normally

#### Scenario: Retry after an aborted start

- **WHEN** an `ensure` with `ForkFromSessionId` fails before starting the container
- **THEN** its unstarted target root is removed so a retry forks cleanly

### Requirement: Session storage configuration and validation

sandboxd SHALL support configuration for session storage base, target maximum threshold size,
per-session percentage, maximum age and sweep interval, with defaults of
`/dev/shm/dotto-sessions`, 2048 MiB, 25 percent, 24 hours and one hour respectively. Invalid
session settings SHALL fail startup with a clear error rather than silently clamping or panicking.

#### Scenario: Defaults apply

- **WHEN** sandboxd starts without session storage environment settings
- **THEN** it uses the default base, 2048 MiB threshold, 25 percent, 24 hour max age and hourly
  sweep

#### Scenario: Operator overrides values

- **WHEN** sandboxd is configured with different threshold, percentage, age, interval and base
- **THEN** pressure boundary, stale pruning and storage location use those values

#### Scenario: Invalid values fail fast

- **WHEN** threshold or age or interval is non-positive, percentage is outside `0..100`, base is
  empty, or a numeric value is unparseable
- **THEN** sandboxd exits at startup naming the offending setting
