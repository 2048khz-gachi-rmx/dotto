# Spec Delta

## Purpose

Gives each assistant run a short, model-readable overview file on the caller's persistent storage —
what the session asked, what it answered, and what it ran — so a later run can discover earlier work
without paying for the full conversation.

## ADDED Requirements

### Requirement: Every run that reaches the assistant leaves an overview

Each run that reaches the assistant SHALL write exactly one overview file to the caller's session
store before it is reported finished, whatever its outcome: answered, turn budget exhausted, tool
failure, or exception. A run that ends in an exception after that point SHALL still produce an
overview naming the outcome; a failure that happens before the assistant is entered (no session id
exists yet) produces none. When the sandbox is disabled there is no session store, and no overview is
written.

#### Scenario: Successful run
- **WHEN** a run produces an answer
- **THEN** one overview exists for that run's session id and records outcome `ok`

#### Scenario: Turn budget exhausted
- **WHEN** a run stops because the turn budget is spent
- **THEN** its overview records the turn-limit outcome and the refused calls

#### Scenario: Run throws
- **WHEN** the agent or the command handler throws after the assistant was entered
- **THEN** an overview is still written, recording the error outcome

#### Scenario: Failure before the assistant
- **WHEN** the invocation fails before the assistant starts and no session id was assigned
- **THEN** no overview is written and the failure is unaffected

#### Scenario: Sandbox disabled
- **WHEN** the sandbox is disabled and therefore has no storage
- **THEN** no overview is written and the run behaves exactly as it does today

### Requirement: The overview is for discovery, not recall

An overview SHALL contain the run's prompt, its complete answer, and one entry per tool call with the
tool name plus clipped arguments and clipped output, each cut marked visibly. It SHALL NOT contain
model reasoning, and SHALL state that the session's full history is not stored in the file.

#### Scenario: Long answer
- **WHEN** a run's answer exceeds the channel message limit
- **THEN** its overview contains the whole answer, not the excerpt sent to Discord

#### Scenario: Large command output
- **WHEN** a command produces output beyond the per-call clip
- **THEN** the overview keeps the beginning, appends a truncation marker, and continues with the
  next call

#### Scenario: Reasoning is omitted
- **WHEN** the provider returns reasoning for a turn
- **THEN** the overview contains none of it

#### Scenario: Overview points elsewhere
- **WHEN** a reader opens an overview
- **THEN** the file states that the full conversation is not stored there

### Requirement: The overview header identifies the run

The overview SHALL open with a header naming the session id, caller, channel, guild, UTC start time,
duration, turn count, outcome, and any warnings, so a reader can decide from the first screen whether
the session is relevant. For a run that was forked from another session, the header SHALL also name
the source session id.

#### Scenario: Header fields
- **WHEN** a run completes
- **THEN** its overview header carries the session id, caller, channel, guild, start time, duration,
  turns and outcome

#### Scenario: Warnings recorded
- **WHEN** the run emitted turn-limit warnings
- **THEN** the overview lists them

#### Scenario: A forked run names its source
- **WHEN** a run was forked from session `ahs72k`
- **THEN** its overview header names `ahs72k` as the source session

### Requirement: Session ids are short and unique per author

A session id SHALL be a six-character base62 string generated for each run and unique within the
invoking author: generation SHALL retry when an id is already known to exist for that author, and
SHALL never adopt an id known to be taken. That id SHALL be the one used in the overview filename,
the stored-history key, and the run footer.

#### Scenario: Id shape
- **WHEN** a run starts
- **THEN** it receives an id of exactly six base62 characters

#### Scenario: Id collision
- **WHEN** a generated id is already used by that author
- **THEN** generation retries with another id before the run proceeds

#### Scenario: Collision check unavailable
- **WHEN** the id store cannot be reached while checking, or every attempt collides
- **THEN** the run proceeds with a fresh unverified id and is not failed by id generation

#### Scenario: Same id under different authors
- **WHEN** two authors' ids coincide
- **THEN** each author's overview and stored history remain distinct

### Requirement: Overview filenames sort chronologically

Overview files SHALL be named `yyyy-mm-dd-hh.mm.ss-xxxxxx.md`, using the run's UTC start time and its
session id — for example `2026-11-14-22.30.56-ahs72k.md`. Filename order SHALL therefore be age order,
so retention and any listing the model does are already chronological.

#### Scenario: Filename format
- **WHEN** a run starts at 2026-11-14 22:30:56 UTC with id `ahs72k`
- **THEN** its overview is `2026-11-14-22.30.56-ahs72k.md`

#### Scenario: Name order is age order
- **WHEN** overviews from different months are ordered by filename
- **THEN** that order is chronological, and retention removes from the front

### Requirement: The store is read-only to the model

The overview directory SHALL be mounted read-only in the sandbox, and the model SHALL NOT be able to
edit, delete or replace a stored overview or remove the directory. The surrounding `.dotto` directory
SHALL remain writable so the model can keep its own files beside the store.

#### Scenario: Model tries to modify an overview
- **WHEN** the model writes to or deletes a stored overview
- **THEN** the operation fails with a permission error and the file is unchanged

#### Scenario: Model deletes the store directory
- **WHEN** the model tries to remove the overview directory
- **THEN** the removal fails and the store remains usable

### Requirement: The store is size-bounded

After each successful write the bot SHALL delete the oldest overviews, by filename order, until the
store is within its configured byte budget, charging each overview its file size plus a fixed 16 KiB
floor. Pruning SHALL consider only files matching the overview filename pattern, SHALL never delete
the file just written, and SHALL never touch unrelated files or leave the directory.

#### Scenario: Budget exceeded by many sessions
- **WHEN** the store exceeds its budget after a write
- **THEN** the oldest overviews are deleted until it is under budget and the newest survives

#### Scenario: Budget exceeded by one large session
- **WHEN** one overview alone exceeds the budget
- **THEN** it is kept, older overviews are removed, and the store may stay above budget until the
  next prune

#### Scenario: Unrelated files in the directory
- **WHEN** the caller or the model has put other files next to the overviews
- **THEN** pruning leaves them untouched

### Requirement: The model discovers the store from its prompt

The system prompt SHALL describe the overview store — its location, filename scheme, that the files
are abbreviated overviews, and that old ones are pruned — so a run knows the store exists without an
index file. The sandbox SHALL provide a recursive text search for it.

#### Scenario: Prompt names the store
- **WHEN** the sandbox is enabled and a run starts
- **THEN** the system prompt states where overviews live, how they are named, and that they are pruned

#### Scenario: Prompt omits the store
- **WHEN** the sandbox is disabled
- **THEN** the system prompt does not advertise a store the run cannot reach

#### Scenario: Searching the store
- **WHEN** the model searches for a topic
- **THEN** a recursive text search is available in the sandbox

### Requirement: The footer carries the session id

The final message of a run SHALL include the run's session id, and that id SHALL be the one in its
overview filename, so a later run reading channel history can open precisely the right overview.

#### Scenario: Footer id resolves
- **WHEN** a run's footer shows a session id
- **THEN** an overview with that id exists in the caller's store unless it has been pruned

#### Scenario: Footer still fits
- **WHEN** an answer overflows into an attachment
- **THEN** the id appears once and the message still fits the channel limit

### Requirement: Writing an overview never breaks a run

Failures while rendering, writing or pruning an overview SHALL be logged and SHALL NOT change,
delay beyond a small bound, or abort the run's answer.

#### Scenario: Storage unwritable
- **WHEN** the overview cannot be written
- **THEN** the run still delivers its answer and the failure is logged

### Requirement: Overviews are per caller

The store SHALL live inside the invoking caller's persistent storage, and a run SHALL have no access
to another caller's overviews.

#### Scenario: Different callers
- **WHEN** two callers each run the assistant
- **THEN** each sandbox can read only the overviews of the caller it was started for
