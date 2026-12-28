# Spec Delta

## ADDED Requirements

### Requirement: ForkSession restores the stored session's work

When `ForkSession` is applied, sandboxd SHALL replace the current run's `/work` in place with a
hardlink view of the stored session's `/work` (same ownership rules as other forks), without
restarting the container. A missing or wiped source `/work` SHALL yield an empty `/work` rather
than an error.

#### Scenario: Fork restores the earlier workspace

- **WHEN** a user forks an earlier session whose `/work` still exists
- **THEN** the current run's `/work` contains hardlinks to those files and any prior files of the
  current run are gone

#### Scenario: Fork from a pruned workspace

- **WHEN** the earlier session's `/work` was deleted by age or size pruning
- **THEN** the fork succeeds with an empty `/work`

## MODIFIED Requirements

### Requirement: A stored row is never overwritten by another run

Saving SHALL insert the run's row. When a row already exists for that author and id, it SHALL be
replaced only when its creation time equals the writing run's own, which means the same run
retrying, or when the writing run is an authorized same-author continuation of that row; a
continuation preserves the row's original creation time and replaces its data via a conditional
update. Otherwise the write SHALL be logged and refused, leaving the existing row untouched. A
duplicate id SHALL never destroy another session.

#### Scenario: Retry of the same run

- **WHEN** a write for the same author, session id and creation time is repeated
- **THEN** the existing row's data is replaced and no second row is created

#### Scenario: A conflicting id never overwrites

- **WHEN** an insert collides with a row written by a different run
- **THEN** the write is refused and logged, and the existing row is unchanged

#### Scenario: Authorized same-author continuation updates the row

- **WHEN** a same-author continuation of an existing session finishes
- **THEN** that session's existing row is replaced with the restored conversation plus the new
  turn, keeping the original creation time and creating no second row

#### Scenario: A second continuation still updates the same row

- **WHEN** a same-author continuation of a session that was already continued finishes
- **THEN** the same single row is updated again with the extended conversation

#### Scenario: Row deleted and id reused is not overwritten

- **WHEN** the original row is deleted and a different run inserts the same author and id later
- **THEN** a stale continuation carrying the old creation time is refused and the new row is intact

#### Scenario: Unrelated run cannot overwrite a continued session

- **WHEN** a non-continuation run attempts to save under an existing author and session id with a
  different creation time
- **THEN** the write is refused and the continued session's row remains intact

### Requirement: Stored history is not exposed or garbage collected

Stored history SHALL NOT be returned to the model as text by any tool or prompt, SHALL NOT be
deleted automatically, and SHALL have no retention or compaction. A missing row SHALL make its
session unforkable and unavailable as a continuation source.

#### Scenario: No listing tool

- **WHEN** the model wants to inspect stored sessions
- **THEN** no tool returns stored history text

#### Scenario: Row deleted

- **WHEN** a stored row is missing
- **THEN** forking that session fails with an unknown-session result and a reply targeting it does
  not start a continuation

#### Scenario: No automatic deletion

- **WHEN** time passes or other sessions are stored
- **THEN** the row remains until an operator deletes it

#### Scenario: Continuation depends on the row

- **WHEN** a human replies to an AI answer whose stored history row still exists
- **THEN** that row supplies the restored conversation for the continuation run
