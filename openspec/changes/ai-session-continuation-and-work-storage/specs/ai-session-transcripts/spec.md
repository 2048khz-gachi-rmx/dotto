# Spec Delta

## MODIFIED Requirements

### Requirement: Every run that reaches the assistant leaves an overview

Each run that reaches the assistant SHALL write exactly one overview file to the caller's session
store before it is reported finished, whatever its outcome: answered, turn budget exhausted, tool
failure, or exception. A same-author continuation run SHALL overwrite the existing overview file
for its session at the same path instead of adding a new one. A failure before the assistant is
entered writes none. When the sandbox is disabled there is no session store and no overview is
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

#### Scenario: Same-author continuation overwrites the overview

- **WHEN** a same-author continuation run reaches the assistant for an existing session
- **THEN** that session's existing overview file is replaced with the latest run's overview and no
  second overview file is added

#### Scenario: Cross-user continuation writes its own overview

- **WHEN** a different user continues a session under a newly minted id
- **THEN** the overview is written in the replying user's own store and the source author's
  overview is unchanged

### Requirement: Overview filenames sort chronologically

Overview files SHALL be named `yyyy-mm-dd-hh.mm.ss-xxxxxx.md`, using the session's UTC start time
— the original start time for a same-author continuation — and its session id — for example
`2026-11-14-22.30.56-ahs72k.md`. Filename order SHALL therefore be the order of original session
starts, even when an older file's content is overwritten by a later continuation.

#### Scenario: Filename format

- **WHEN** a run starts at 2026-11-14 22:30:56 UTC with id `ahs72k`
- **THEN** its overview is `2026-11-14-22.30.56-ahs72k.md`

#### Scenario: Name order is age order

- **WHEN** overviews from different months are ordered by filename
- **THEN** that order is chronological, and retention removes from the front

#### Scenario: Continuation keeps the original filename

- **WHEN** a later same-author continuation runs for a session started at 2026-11-14 22:30:56 UTC
- **THEN** the overwritten overview keeps `2026-11-14-22.30.56-ahs72k.md`
