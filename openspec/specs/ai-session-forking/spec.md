# ai-session-forking Specification

## Purpose
Lets the assistant keep the full conversation of every session in the database and start a new
invocation from an earlier session's context, so work can continue where a past run stopped instead
of being re-derived from chat history. The fork hangs off the owned loop's `OnRequest` hook and
`HookStep` contract, specified in `openspec/changes/agent-loop/specs/agent-loop/spec.md`.

## Requirements

### Requirement: Full history is stored once per run

At the end of a run the bot SHALL write one row keyed by author id and six-character session id
whose data is the run's message list serialized as JSON. The write SHALL happen whether the run
answered, failed or was cancelled, and SHALL be skipped only when the run never received an
assistant message. A failed write SHALL be logged and SHALL NOT fail the run.

#### Scenario: Answered run
- **WHEN** a run produces an answer
- **THEN** one row exists for its author and session id containing the run's messages

#### Scenario: Run throws
- **WHEN** the run fails after at least one model response
- **THEN** the messages observed so far are still stored

#### Scenario: Run is cancelled
- **WHEN** the run is cancelled
- **THEN** its partial conversation is still stored

#### Scenario: Nothing to store
- **WHEN** the run never received an assistant message
- **THEN** no row is written

#### Scenario: Write fails
- **WHEN** the store throws while saving
- **THEN** the failure is logged and the run's answer is unaffected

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

### Requirement: The stored history is the run's conversation, verbatim

Stored data SHALL be the run's message list as the loop held it when the run ended: roles, text,
tool calls with complete arguments, call ids and tool results, serialized without summarising,
clipping or normalising. Round-tripping SHALL preserve those parts. Provider-specific raw
representations and additional properties are not promised to survive.

#### Scenario: Arguments are complete
- **WHEN** a stored run called a tool with a long argument
- **THEN** the stored data holds the argument in full, not a preview

#### Scenario: Reasoning is retained
- **WHEN** the provider put reasoning in the conversation
- **THEN** it is stored as part of the message it belonged to

#### Scenario: Round-trip
- **WHEN** the stored data is read back into messages
- **THEN** roles, text, tool calls and tool-result text match what was stored

#### Scenario: Provider extras are not promised
- **WHEN** a stored message carried provider-specific raw data
- **THEN** a restored session need not reproduce it, and restoring another model's session may fail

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

### Requirement: The assistant offers a fork tool

The assistant SHALL have a `ForkSession(sessionId, explanation?)` tool, built for each run and
available even with the sandbox disabled. It SHALL validate a six-character id for the invoking
author, load that stored session, and park it for the next turn. Its description SHALL state that
the fork discards this run's progress. A run SHALL accept at most one fork.

#### Scenario: Fork accepted
- **WHEN** the model calls `ForkSession` with a session id belonging to the invoking author
- **THEN** the session is loaded, parked, and a result says the swap happens at the start of the next turn

#### Scenario: Unknown session
- **WHEN** the model forks an id that does not resolve for the author
- **THEN** the tool reports that no stored session exists and nothing is parked

#### Scenario: Malformed id
- **WHEN** the model forks something that is not six characters
- **THEN** the tool rejects it without consulting the store

#### Scenario: Running session
- **WHEN** the model forks the id of the run it is currently in
- **THEN** no stored session matches it (the row is written when the run ends) and the tool fails

#### Scenario: Second fork
- **WHEN** the model forks twice in one run
- **THEN** the second call is refused and the first fork stays in effect

#### Scenario: Description warns
- **WHEN** the model reads the tool description
- **THEN** it is told that the fork replaces the context and discards the current run's progress

#### Scenario: Sandbox disabled
- **WHEN** the sandbox is disabled
- **THEN** the fork tool is still offered, because it reads only the database

### Requirement: Forking is author-scoped

`ForkSession` SHALL resolve sessions only for the author id of the invoking run. Another author's
session SHALL be indistinguishable from a nonexistent one. Access SHALL NOT be restricted by guild
or channel, because the stored conversation belongs to its author.

#### Scenario: Another author's id
- **WHEN** the model forks an id stored for a different author
- **THEN** the tool reports that no such session exists

#### Scenario: Same author, other guild
- **WHEN** the author forks a session recorded in a different guild or channel
- **THEN** the fork is accepted

#### Scenario: Failure leaves context alone
- **WHEN** an authorization failure occurs
- **THEN** the run continues with the context it already had

### Requirement: A fork is applied at the start of the next turn

When a fork is pending, the first request after the tool call SHALL replace the run's conversation
with the current system prompt, the restored messages and a fork notice. The `ForkSession` call and
its result SHALL be gone from what is sent. Nothing SHALL be replaced if the run ends before another
request.

#### Scenario: Next request after the fork
- **WHEN** the request following an accepted fork is sent
- **THEN** it contains the current system prompt, the restored conversation and the fork notice

#### Scenario: Fork exchange removed
- **WHEN** the fork is applied
- **THEN** the model no longer sees the `ForkSession` call or its result

#### Scenario: Messages after the fork
- **WHEN** a tool runs after the fork
- **THEN** its call and result are appended after the notice

#### Scenario: Run ends immediately after the tool call
- **WHEN** the model forks and the run ends without another request
- **THEN** nothing is replaced, the run's result is unaffected, and the tool result explains that the swap needed another turn

#### Scenario: Later requests keep the conversation
- **WHEN** the run sends another request after the fork
- **THEN** the restored conversation is still the run's conversation, extended by what happened since

### Requirement: Restored context is verbatim

Restore SHALL keep the stored messages in recorded order with two and only two edits: the stored
leading system message is dropped, and a trailing assistant message that requests tools is dropped.
Reasoning, tool calls, results, block types and message boundaries SHALL otherwise be preserved
exactly. Unreadable history SHALL fail the fork as a whole.

#### Scenario: Reasoning is restored
- **WHEN** stored history contains reasoning blocks
- **THEN** the restored conversation contains them, unchanged

#### Scenario: Order and structure preserved
- **WHEN** a session is restored
- **THEN** its messages arrive in the recorded order with the same roles, calls and results

#### Scenario: Leading system message dropped
- **WHEN** stored history begins with its own system message
- **THEN** only that message is removed; a later system message is kept

#### Scenario: Trailing unanswered call
- **WHEN** the stored history ends with an assistant message requesting tools
- **THEN** that message is dropped and the rest is restored

#### Scenario: Unreadable history
- **WHEN** the stored data cannot be parsed into messages
- **THEN** the fork fails and the run keeps its current context

### Requirement: The current system prompt wins over the forked one

The forked session's leading system prompt SHALL NOT be delivered; the current run's system prompt
SHALL be the first message, because it advertises this run's tools, time and caller. If the current
run has no system prompt, the restored history SHALL begin the conversation.

#### Scenario: Old prompt dropped
- **WHEN** a forked session's stored history begins with its own system message
- **THEN** that message is not delivered and the current system prompt is first

#### Scenario: Current tools only
- **WHEN** the forked session ran with a different tool configuration
- **THEN** the model sees only the current run's tool list and prompt

#### Scenario: No current prompt
- **WHEN** the current run has no system prompt
- **THEN** the restored conversation starts with the first stored non-system message

### Requirement: The fork notice explains the discontinuity

The notice SHALL be a user-role message holding a `<system>` envelope. It SHALL name the stored
session, state that the conversation was replaced at the user's request, list the replaced messages
as role and text (skipping messages with no text and stopping before the listing would pass a
4000-character budget, marked where it was cut), and
include an `<explanation>` element when one was supplied. It SHALL contain no reasoning.

#### Scenario: With explanation
- **WHEN** the fork supplies an explanation
- **THEN** the notice includes it

#### Scenario: Without explanation
- **WHEN** the fork omits an explanation
- **THEN** the notice states the fork without an explanation element

#### Scenario: Replaced messages listed
- **WHEN** the run had messages before the fork
- **THEN** their role and text appear in the notice, so the model knows why it is here

#### Scenario: Listing is bounded
- **WHEN** the replaced messages are longer than the notice budget
- **THEN** the listing stays within 4000 characters, names the messages it left out, and marks the
  cut at the point it happened (the newest end, since the list runs oldest to newest)

#### Scenario: Messages with no text
- **WHEN** a replaced message carries only tool content and no text
- **THEN** the notice omits it

### Requirement: Forking composes with steering by hook order

The fork SHALL apply before steering at the same request point, so a steering message drained on
that request is appended after the notice and survives the replacement. Steering delivered earlier
in the run SHALL be discarded with the rest of the conversation and SHALL NOT be delivered twice.

#### Scenario: Steering on the fork request
- **WHEN** a steering message is drained at the same request where the fork applies
- **THEN** it appears after the fork notice and is sent

#### Scenario: Steering before the fork
- **WHEN** steering was delivered earlier in the run and the fork follows
- **THEN** it is part of the replaced messages, appears at most once in the notice, and is not re-sent

### Requirement: Fork failures are contained

A fork that fails — malformed or unknown id, a second fork, an unavailable or unreadable store —
SHALL return a message saying the fork did not happen, SHALL leave the conversation unchanged, and
SHALL NOT fail the run, which continues and still produces an answer.

#### Scenario: Store unavailable
- **WHEN** the stored history cannot be read because the store fails
- **THEN** the tool reports the failure and the run answers from the context it has

#### Scenario: Fork failure does not stop the run
- **WHEN** any fork failure occurs
- **THEN** no exception escapes the tool, the conversation is unchanged, and the answer is delivered

### Requirement: Forking does not change turn accounting

The turn budget SHALL count only requests made in the current run. Messages restored from the forked
session SHALL NOT be charged against the current budget or reported in its footer.

#### Scenario: Turns after a fork
- **WHEN** a run forks and then answers
- **THEN** its reported turn count covers only its own requests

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
