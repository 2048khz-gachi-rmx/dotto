# Design

## Context

See `proposal.md` for motivation and the delta specs for the behavioral contract. Current state:

- Discord AI entry points (`Commands/Ai/ApplicationCommand.cs`, `TextCommand.cs`, context menu)
  share `CommandHandlers/Ai/AiCommandHandler.cs` and `ChatAssistant.Invoke`. `SessionIds.MintAsync`
  mints six base62 ids checked against the invoking author's *persisted* history only (no in-flight
  reservation); history rows are keyed by `(AuthorId, SessionId)` in `SessionHistoryStore`.
  `SessionOverviewWriter` writes
  `{StorageBase}/{callerId}/.dotto/sessions/{StartedUtc:yyyy-MM-dd-HH.mm.ss}-{SessionId}.md`.
- `ForkHooks` restores a stored conversation (drop stored leading system prompt, drop trailing
  unanswered assistant tool call); `SessionHistoryHooks` saves final run messages; `AiSteeringProcessor`
  and `SteeringRegistry` route plain channel messages to active runs keyed by channel.
- sandboxd (`src/sandboxd`) keys containers by `sessionId` in memory, calls `EnsureForCaller`
  (`api.go:90`, `store.go:124-133`), binds `StorageBase/{callerId}` at `/storage`, creates `/work`
  as a per-container tmpfs, and removes only resolver scratch on `Dispose`/`RunReaper`.
  `docker.go:194` hardcodes `User: "dotto"`; `createWithName` (`:210-224`) force-removes a
  same-name container on 409. `fsutil.go` has an `lstat`-style `walkDir` helper. Both
  `docker-compose.yml:64-88` (production, `gVisor: true`) and `deploy/docker-compose.yml:48-75`
  (dev) run sandboxd with `read_only: true`, `cap_drop: ALL`, `mem_limit: 64mb`, no `cap_add`.
  `src/base-image/Dockerfile` / `src/sandbox-image/Dockerfile` set `MPLCONFIGDIR` but no `HOME`.

## Goals / Non-Goals

**Goals:**

- Reply to any delivered AI answer in Discord to continue its conversation automatically,
  preserving per-author transcript ownership and "Overviews are per caller".
- Carry prior `/work` files into a different user's continuation with hardlinks (no data copy, no
  CoW filesystem / OverlayFS / symlinks), with simple Unix UID ownership isolation.
- Bound tmpfs use by creation-age pruning and size-pressure wiping.

- `ForkSession` restores history and replaces this run's `/work` in place with a hardlink view of
  the stored session's `/work` (empty if pruned), without swapping containers.

**Non-Goals:**

- No new UUID/id scheme; no separate workspace key; no `st_nlink` write restrictions or post-run
  finalization walks.
- No retention/GC for history rows or message mappings; no hard per-session quota during execution.

## Decisions

### 1. Identity model: per-author transcripts, hardlink lineage

Add an `AiSessionMessage` table keyed by Discord message id with
`(TranscriptOwnerId, TranscriptSessionId)` of that answer's stored history and `/work` directory.
No separate workspace key or UUID: each answer's key identifies its history and workspace, and a
reply forks from the referenced answer's key. Six-character ids stay unique per author; composite
`(authorId, sessionId)` is globally unique because it is the history PK, so workspace directories
cannot collide across authors. Per-author minting collision risk is negligible within the 24h
session window and cannot merge two authors' workspaces anyway.

On a reply from `replierId` to a mapped message with `sourceKey`:

- If `replierId == sourceOwnerId`: `runKey = sourceKey`, no fork; update the same history row and
  overview in place.
- Otherwise: mint a new six-character id for `replierId` (reserving it in-flight, see §2),
  `runKey = (replierId, newId)`, restore source history and save under `runKey`, and ask sandboxd
  to fork `/work` from `sourceKey` into `runKey`.

Mappings are written after every delivered answer on all surfaces; failures are logged and never
fail the answer. `ForkSession` keeps using the six-character id and remains author-scoped, and
restores both stored history and the corresponding `/work` directory.

### 2. Reply processor and one singleton active-session registry

Add a unified scoped `IGatewayEventProcessor<Message>` (extending/replacing
`AiSteeringProcessor`, registered in `Dotto.Discord/DependencyInjection.cs`) and **one** singleton
`ActiveSessionRegistry` of claimed `(ownerId, sessionId)` keys. A single `TryClaim` is used both to
reserve a freshly minted id in `SessionIds.MintAsync` (closing the concurrent-mint window without a
second registry) and to mark a run active; `ChatAssistant.Invoke` releases its key in `finally`
when assistant execution returns, which naturally precedes answer posting and disposal.

1. Ignore bot-authored messages, interaction messages, and messages with no non-whitespace text
   and no image attachment.
2. Require `message.Type == MessageType.Reply` and a `MessageReference.MessageId`.
3. Look up the mapping by referenced message id. If absent, fall through to normal steering.
4. Atomically claim `sourceKey` in `ActiveSessionRegistry`. **Every run** holding a
   `(ownerId, sessionId)` key claims it for the duration of `ChatAssistant.Invoke`, including `/ai`
   and `ForkSession` runs, so a reply cannot start a concurrent run on the same key. If the claim
   fails, fall through to steering when enabled, otherwise no-op.
5. Mint a new six-character id for `replierId` using `TryClaim` on `(replierId, newId)` so it is
   reserved until the history row is saved.
6. Load and parse `sourceKey`'s stored history via `ISessionHistoryStore.LoadAsync` (returning
   `Data`, `CreatedOn`, and key). If missing/unreadable, release claims with no placeholder and no
   run.
7. Post a placeholder, invoke the shared handler path, and edit in the composed answer (existing
   overflow/attachment handling and guild/user upload limits); await the mapping insert
   **immediately after** the posted message id is known. Release claims on all failure/cancellation
   paths.

Only if the message was *not* claimed as a continuation trigger, call `SteeringRegistry.TrySteer`
as before. The shared `AiCommandHandler` accepts an optional continuation descriptor carrying
`(sourceKey, runKey, sourceCreatedOn, restoredMessages, replyPrompt/images,
forkFromSessionId)`, with no channel-history scrape. Non-image attachments without text get a
placeholder prompt. With sandbox disabled, mapping/history still update and no overview or `/work`
is created.

### 3. History restoration, timestamp and overview source

Extract restore rules from `ForkHooks` into a shared helper (drop stored leading system message,
drop trailing unanswered assistant tool call, keep everything else in order). Build continuation
`context.Messages` as restored messages plus the new user turn before
`ApplySystemPromptAsync` inserts the current system prompt at index 0.

Keep the loaded `CreatedOn` as the atomic history-update guard. For same-author continuations,
`SessionOverviewWriter` looks for an existing file ending in `-{SessionId}.md` in the caller's
sessions dir and overwrites that exact path (falling back to the current `StartedUtc` filename if
none exists), so legacy `CreatedOn`/`StartedUtc` drift never creates a second overview. Cross-user
continuations use new ids and their own caller store, and set `overview.SourceSessionId` to the
source key for the overview header. `CallerGates` stays keyed by `CallerId`; no `OwnerId` is
introduced because overviews remain per caller.

`ISessionHistoryStore` gains an atomic conditional continuation update
`WHERE (ownerId, sessionId, CreatedOn = originalCreatedOn)`, preserving saved-once semantics and
refusal of unrelated/refreshed-row overwrites.

### 4. sandboxd session key, hardlink fork and busy checks

The bot sends `sessionId = "{runOwnerId}-{runSessionId}"` (composite key), `callerId = invoking
caller`, and `forkFromSessionId = "{sourceOwnerId}-{sourceSessionId}"` on cross-user continuations.
`/storage` resolves from the current `callerId`; the container name is
`sandbox-{sessionId}-{randomSuffix}` (already required by `sandbox-lifecycle`; add the suffix in
`store.go:155` and remove the force-remove branch in `docker.go:210-224` so a name conflict fails
instead of deleting another container).

**Single lifecycle mutex instead of race bookkeeping.** Today `Store.Ensure` releases `Store.mu`
before `startSession`, `Dispose` deletes `s.sessions[id]` before `StopAndRemove`, and `sweep` acts
outside the map, which is why `ensuring`, `tombstone` and a stopped/disposal window exist at all.
Hold the one `Store.mu` across the full `Ensure` (including Docker create/start), `Dispose`
(including `StopAndRemove`) and `sweep` (list/stop/map update) operations, and delete `ensuring`,
`tombstone` and any `stopping` markers. `Execute` still takes `Store.mu` only for the short
`Session` lookup; command execution is never under the lock, so this serialises only container
lifecycle calls (sub-second each). Consequences:

- Busy check for `ForkFromSessionId` is just `s.sessions[sourceKey]` under `Store.mu` — no
  `ensuring`/`stopping` markers and no Docker Inspect.
- Disposal and a new start for the same key are atomic relative to each other; no stale-disposal
  ordering or id re-check machinery is needed.
- Forking, size-pressure pruning and sweeps all run under the same `Store.mu`, so there is no
  second storage mutex and no lock-order rule.

`EnsureRequest` gains `ForkFromSessionId`. Add sandboxd 409 busy (none exists literally today) and
fix the bare `catch` in `Sandbox.cs:94-102` so an `EnsureAsync` failure surfaces as an error instead
of disposing the target session or leaving a dead tool. No retry loop: the bot disposes the source
container before posting its answer, so 409 busy only occurs in abnormal overlap and should fail
cleanly rather than be papered over.

ForkSession applies mid-run inside an already-started container, so `ensure` with
`forkFromSessionId` on an active session clears its `work/` and hardlink-forks the source work in
place (`replaceWorkFromLocked`), with no container swap; a missing or wiped source leaves `work/`
empty. `ISandbox.ReplaceWorkFromAsync` lets `ForkHooks` start this restore as early I/O without
mutating `SandboxMetadata`, so a later `EnsureStartedAsync` never re-forks and wipes new files.

When forking into a fresh target `work/`, walk source with `fsutil.walkDir` (`lstat`), recreate
real directories owned by the new caller's UID, and `os.Link` every regular file (no data copy,
original owner/mode preserved). Skip symlinks, special files and the wipe marker; a marker-only
or missing source `work/` (pruned after 24h while history remains) forks an empty workspace. An
existing target `work/` with `ForkFromSessionId` is a conflict; aborted starts remove unstarted
target roots so retries fork cleanly. Fork cost is O(entries), not bytes; large trees still create
dirents/directory inodes on tmpfs, bounded by pruning, and are serialized under `Store.mu`.

### 5. Per-caller UID ownership (no link-count CoW)

Session layout: `{base}/{ownerId}-{sessionId}/` with `work/` and a creation-time marker outside
`work/`, root-owned and invisible to the sandbox. Caller→UID allocation uses a root-only `0600`
map `{base}/.callers.json` on the same tmpfs, assigning sequential UIDs from `100000` under lock
(no hash collisions; resets with `/work` on machine restart, survives sandboxd restarts). Each
container runs as numeric `uid:gid` (replace `docker.go:194`'s `User: "dotto"`); set
`ENV HOME=/tmp` in the sandbox image so tools work without a passwd entry (no secrets, compatible
with the empty-environment rule).

Fork creates **real directories owned by the new caller's UID** and hardlinks to source regular
files that keep their original owner and mode (typically `0644`). Unix permissions alone provide
isolation:

- A file's owner can always write it in place, **even if other sessions hold hardlinks to it**;
  that edit propagates to those links. No `st_nlink` check and no finalization walk.
- A different UID cannot write or chmod that file, but can unlink its own hardlink from its own
  writable directory tree and create a new file at that path (local whiteout/override).

sandboxd needs `cap_add: [CHOWN, DAC_OVERRIDE, FOWNER]` in both compose files (currently
`cap_drop: ALL`): `CHOWN` to create caller-owned directories, `DAC_OVERRIDE`/`FOWNER` to walk,
chmod and unlink entries owned by other UIDs during pruning. Verify `os.Chown`, `os.Link` and
numeric-UID exec under `runsc` (gVisor). Existing `ResolvePath`/`pathAllowed` confinement
under `/work` and `/storage` is unchanged because no symlinks are introduced.

### 6. Pruning, configuration and deployment

`sandbox.Config` gains `SessionBase` (`/dev/shm/dotto-sessions`), `SessionThresholdMb` (2048),
`SessionPerSessionPercent` (25), `SessionMaxAge` (24h), `SessionSweepInterval` (1h), wired in
`cmd/sandboxd/main.go` with strict validation (positive threshold/age/interval, percent `0..100`,
non-empty base; invalid values fail startup naming the setting). Remove `WorkTmpfsMb` /
`SANDBOX_WORK_TMPFS_MB` and the `/work` tmpfs entry from `docker.go`; keep `/tmp` 64MB and all
hardening/limits. `store_test.go:85`'s `WorkTmpfsMb` assertion must be updated.

Stale sweep runs synchronously at startup before serving and then on `SessionSweepInterval`,
removing roots whose creation marker is older than `SessionMaxAge`. Unlinking a session's links
frees inode data only when the last link to that inode is gone.

Before container creation, under `Store.mu` (the same single lifecycle lock), forks and sweeps:

1. Ensure the target root/work directory and creation marker exist (or fork first).
2. Walk all `work/` dirs with `fsutil.walkDir` and sum `st_blocks * 512` of regular files keyed
   by `(dev, ino)` (hardlink-shared bytes counted once), never following symlinks. `st_size` alone
   over-counts sparse files. The `perSessionPercent` headroom (25% by default) absorbs dirent and
   inode overhead, so no separate metadata allowance is needed.
3. Compute `boundary = thresholdBytes * (1 - percent/100)`.
4. Sort sessions descending by measured size (ties by session key) and walk that list once: while
   `total > boundary`, wipe each candidate's `work/` and write the single zero-byte `0444`
   root-owned marker `FILES WIPED BY SANDBOX DAEMON DUE TO FILESIZE CONSTRAINTS`. The loop is
   bounded by the number of sessions; a failed wipe logs and aborts. Active sessions are not
   excluded (best-effort); unlinked-but-open tmpfs pages in a running container are not reclaimed
   until that container stops.

`Dispose` and `RunReaper` remove containers and resolver scratch only; pruning owns work-directory
removal. All of these run under `Store.mu`, so no separate storage mutex or lock ordering exists.

Both `docker-compose.yml:64-88` (production, `gVisor: true`) and
`deploy/docker-compose.yml:48-75` (dev) must mount the host tmpfs at the identical container
path (e.g. `/dev/shm/dotto-sessions:/dev/shm/dotto-sessions`), set `SANDBOX_SESSION_BASE`, add
`cap_add: [CHOWN, DAC_OVERRIDE, FOWNER]`, and remove `SANDBOX_WORK_TMPFS_MB`. Host `/dev/shm` is
often 64 MiB while the target is 2 GiB, and large forks allocate dirents/inodes, so deployment docs
must require a host tmpfs of at least the threshold and sandboxd's `mem_limit: 64mb` must be
raised/verified; log a startup capacity warning/check.

## Risks / Trade-offs

- **Owner in-place edits propagate across hardlinks** → Intended simplification: a file's owner
  always retains write access even when others hardlink it. Users wanting divergence must unlink
  their link and write a new file. No snapshot isolation between linked runs.
- **Fork is O(entries)** → Large trees (e.g. cloned V8) cost dirent and directory inode creation
  on tmpfs despite no data copy; log fork entry count/duration, bounded by 24h age and size pruning.
- **Active-session wipe** → Size pressure can delete links under a running container, and
  unlinked-but-open pages stay charged until the container stops; intended best-effort behaviour.
- **tmpfs capacity vs threshold** → `st_blocks * 512` is approximate and dirent/inode overhead is
  covered only by the percent headroom; host provisioning must exceed the 2 GiB target, and
  sandboxd memory must fit large forks.
- **Mapping write race** → Await mapping insert immediately after posting; log failures without
  failing the answer.
- **Lifecycle serialization** → Holding one `Store.mu` across Ensure/Dispose/sweep/fork removes
  the source-start/stop race and the need for `ensuring`, `tombstone` or `stopping` bookkeeping;
  the cost is serializing sub-second Docker lifecycle calls while command execution stays parallel.
- **Active-session registry** → One `TryClaim` registry serves both mint reservation and active
  runs; claiming every run is also the product rule that replies to ongoing answers steer instead
  of starting a second run. `createWithName` must not delete a container on 409.
- **Numeric UID under gVisor** → Verify `runsc`, `HOME=/tmp`, `os.Chown`, `os.Link` and chmod
  across UIDs; sandboxd capabilities widen within its existing Docker-socket trust boundary.
- **Unbounded mapping table** → One small row per delivered answer, consistent with history rows.
- **Cross-user visibility** → Cross-user continuations intentionally restore the original
  conversation and hardlink prior work to anyone who can reply in the channel.

## Migration Plan

1. Add `AiSessionMessage` via the normal EF Core migration and add the active-session registry in
   DI. Existing six-character history ids and overview filenames are unchanged.
2. Update sandboxd config, hardlink-fork work layout, capabilities and **both** compose files /
   docs; update `createWithName` and `Sandbox` 409 handling; deploy sandboxd first so the new
   `ensure` field is accepted. Old bots still work (no fork field sent, timestamped session ids).
3. Deploy the bot with reply-continuation, mapping, continuation history/overview, and fork-from
   source on cross-user runs.

Rollback: redeploy the previous bot (mapping table is unused; sandboxd ignores the extra
`ForkFromSessionId`) and previous sandboxd (restores per-container `/work` tmpfs); session
directories under the tmpfs disappear on machine restart or can be deleted. History rows updated
by same-author continuations remain readable by the old forking code (same JSON, original
`CreatedOn`).
