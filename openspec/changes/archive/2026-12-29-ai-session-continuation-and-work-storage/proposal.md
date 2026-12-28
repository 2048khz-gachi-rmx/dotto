# Proposal

## Why

Replying to an AI answer in Discord currently starts an unrelated run or is consumed only as
steering; there is no way to continue the same conversation from the message itself, and the
session's `/work` is destroyed as soon as the container stops. Users have to fork manually or
re-explain context, and multi-step work in `/work` cannot carry across turns. Persisting `/work`
on tmpfs between continuations makes sessions useful as short-lived workspaces while keeping
memory bounded through pruning.

## What Changes

- **Discord reply continuations**: a human reply to a delivered AI answer starts a new assistant
  run in a new message, automatically continuing that answer's conversation. Detection uses a
  stored mapping from posted AI message IDs to the answer's `(authorId, 6-char sessionId)` key;
  any human reply to a delivered answer qualifies, from any user with access to the channel.
- **Per-author transcript identity**: a same-author continuation reuses its transcript key,
  restores its stored conversation, appends the new turn, and overwrites that history row and
  overview in place. A different-author continuation restores the source conversation as context
  but mints a new six-character transcript id owned by the replier (checked against that user's
  sessions, as today), leaving the original author's history, overview and `ForkSession` target
  untouched. No new UUID scheme is introduced.
- **Hardlink-forked `/work`**: each session work directory is keyed by its own
  `(authorId, sessionId)` tuple, mirroring the stored history primary key. Same-author
  continuations reuse the same directory. A different-author continuation creates a new directory
  for the new transcript key and **hardlinks the source's regular files and directory structure**
  into it (no data copy, no CoW filesystem, no mounts). Each container runs as the caller's numeric
  UID: a file's owner can always write it in place, even if other sessions hold hardlinks to it
  (propagating the edit), while other UIDs cannot write or chmod it and instead unlink their own
  link to create a local override. `/storage` remains per-caller.
- **Ongoing-run handling**: a reply whose source answer already has a run in flight is a no-op
  for continuation; the existing steering path handles it for the active run. A
  continuation-triggered reply is not also steered into unrelated runs.
- **ForkSession restores `/work`**: applying a fork replaces the current run's `/work` in place
  with a hardlink view of the stored session's `/work` (no container swap; a missing or pruned
  source yields an empty `/work`).
- **Session pruning on sandboxd**:
  - Sessions older than 24 hours by creation time are deleted, on sandboxd startup and on a
    configurable periodic sweep (default hourly).
  - Before creating a container, if total session storage (hardlink-shared inodes counted once)
    exceeds `threshold * (1 - perSessionPercent / 100)` (threshold default 2 GiB,
    `perSessionPercent` default 25%), the largest sessions' contents are repeatedly wiped and
    replaced by a single zero-byte file named
    `FILES WIPED BY SANDBOX DAEMON DUE TO FILESIZE CONSTRAINTS` until the total is at or below
    that boundary.
- **Configuration**: sandboxd gains session storage base, threshold size, per-session percentage,
  max age, sweep interval, and validation of those values.
- **BREAKING (container layout/config)**: `/work` is no longer a per-container tmpfs sized by
  `WorkTmpfsMb`; deployments must provide a host tmpfs path mounted into sandboxd at the same
  path as the session base, and sandboxd gains `CHOWN`, `DAC_OVERRIDE` and `FOWNER` to create,
  chmod and prune entries owned by other UIDs.

## Capabilities

### New Capabilities

- `ai-session-continuation`: reply-triggered continuation of an AI conversation in a new message,
  including message-to-session resolution, same-author vs cross-user transcript identity, active-run
  suppression, and in-place overview replacement for same-author continuations.
- `sandbox-session-storage`: tmpfs-backed per-session `/work` storage keyed by author id and
  session id, hardlink-tree forking, per-caller UID isolation, stale-session pruning,
  size-pressure wiping, and config.

### Modified Capabilities

- `ai-session-forking`: authorized same-author continuation updates, continuation dependence on
  stored history, and `ForkSession` restoring the stored session's `/work` in place.
- `ai-session-transcripts`: same-author continuation overview overwrite and stable original-start
  filename.
- `sandbox-lifecycle`: `/work` is no longer ephemeral per container; it survives disposal and is
  removed only by session pruning, and the `/work` tmpfs limit is removed.
- `sandbox-security`: container hardening replaces `/work` tmpfs with hardlink-forked session
  directories and per-caller unprivileged UID execution.
- `media-download`: downloaded files live in session-persistent `/work/downloads`.

## Impact

- Discord gateway: reply-continuation handling integrated with steering so a continuation trigger
  is not also steered; message mapping persistence after AI responses are posted.
- Database: mapping of posted AI message IDs to transcript `(ownerId, sessionId)`; continuation
  update path in the history store.
- AI runtime: same-author vs cross-user continuation, history restoration, overview overwrite for
  same-author continuations, and sandbox initialization with fork-from source on cross-user runs.
- sandboxd (Go): per-session directories on tmpfs keyed by author+session, hardlink-tree fork on
  cross-user ensure, per-caller numeric UID execution, container bind mount replacing `/work`
  tmpfs, creation timestamps, startup/timer pruning, inode-deduped size-based wiping, and new
  `SANDBOX_SESSION_*` configuration.
- Deployment: compose/systemd must expose a host tmpfs directory at the configured session base
  path (sized for the 2 GiB target plus dirent/inode headroom), add `CAP_CHOWN`/`CAP_FOWNER`/
  `CAP_DAC_OVERRIDE` to sandboxd, raise its memory limit from 64mb, and remove
  `SANDBOX_WORK_TMPFS_MB`.
- Tests: unit/integration coverage for reply detection, both continuation identity paths, mapping,
  overview overwrite/isolation, hardlink fork and ownership isolation, and sandboxd pruning/size
  wiping.
