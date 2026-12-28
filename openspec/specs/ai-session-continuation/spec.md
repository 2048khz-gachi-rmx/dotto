# ai-session-continuation Specification

## Purpose
Lets a human reply to a delivered assistant answer in Discord automatically continue that answer's
conversation in a new message, with per-author transcript ownership and a hardlink-forked workspace
carrying prior files forward.

## Requirements

### Requirement: Replying to an AI answer continues its conversation

A human-author message of type reply whose referenced message is a delivered assistant answer
recorded for a session SHALL automatically start a continuation run without any command or
interaction, answering in a new message in the same channel. Bot or interaction messages,
non-reply message references such as pins or crossposts, replies to unrecorded messages, and
replies with no non-whitespace text and no image attachment SHALL NOT trigger continuation.

#### Scenario: Reply to an assistant answer

- **WHEN** a human replies to a delivered assistant answer message
- **THEN** the bot starts a continuation run for the referenced session and posts the answer in a
  new message

#### Scenario: Reply to a continued answer

- **WHEN** a human replies to an assistant answer that was itself produced by a continuation
- **THEN** it continues from that answer's session and work directory

#### Scenario: Pin or crosspost reference

- **WHEN** a human message references a mapped AI answer but is not a reply
- **THEN** no continuation run starts

#### Scenario: Non-AI or bot reply

- **WHEN** a human replies to a non-AI message, or any bot or interaction message references a mapped answer
- **THEN** no continuation run starts

#### Scenario: Empty reply

- **WHEN** a reply has only whitespace text and no image attachment
- **THEN** no continuation run starts

#### Scenario: Non-image-only attachment

- **WHEN** a reply has text-free non-image attachments
- **THEN** the run proceeds with a placeholder prompt naming those attachments rather than an empty user turn

### Requirement: Delivered AI messages map to their transcript

Each delivered assistant answer with a session id SHALL be recorded by its Discord message id with
the transcript key `(transcriptOwnerId, transcriptSessionId)` of its stored history and work
directory. All surfaces SHALL record successful deliveries; a run that fails before delivery or
has no session id SHALL NOT be recorded. A reply to an unrecorded message is a non-AI reply.

#### Scenario: Slash answer is mapped

- **WHEN** an `/ai` answer by Alice with id `a1b2c3` is delivered
- **THEN** its message id resolves to transcript `(Alice, a1b2c3)`

#### Scenario: Continuation answer is mapped

- **WHEN** Bob continues Alice's `a1b2c3` answer and receives a new answer `x9y8z7`
- **THEN** that message id resolves to transcript `(Bob, x9y8z7)`

#### Scenario: Text or context-menu answer is mapped

- **WHEN** an answer is delivered through a text command or the message context menu
- **THEN** its delivered message id is recorded the same way

#### Scenario: Failed run is not mapped

- **WHEN** a run fails before an answer message is delivered
- **THEN** no replyable message mapping is recorded

#### Scenario: Mapping write fails

- **WHEN** the mapping cannot be stored
- **THEN** the answer is still delivered and the failure is logged

### Requirement: Continuation restores stored context and appends the reply

A continuation SHALL restore the source transcript's stored conversation — current system prompt
first, stored leading system prompt dropped, trailing unanswered assistant tool call dropped —
and append the triggering reply as the new user turn. The stored session history, not the
channel's recent messages, SHALL provide prior context. If the stored history is missing or
unreadable, no continuation run SHALL start and the failure SHALL be logged.

#### Scenario: Stored conversation restored

- **WHEN** a continuation starts for a session with stored messages
- **THEN** the model receives the current system prompt, the restored conversation and the new
  user turn

#### Scenario: Previous system prompt dropped

- **WHEN** the stored conversation begins with its original system prompt
- **THEN** only the current system prompt is delivered as the leading system message

#### Scenario: Channel history not duplicated

- **WHEN** the channel contains recent unrelated messages around the reply
- **THEN** they are not added as prior context to the continuation run

#### Scenario: Missing or unreadable history

- **WHEN** the source transcript's stored history cannot be loaded or parsed
- **THEN** no continuation run starts, no placeholder message is left behind, and the failure is
  logged

### Requirement: Same-author and cross-user continuations have distinct transcripts

When the replying user owns the source transcript, the continuation SHALL reuse that transcript
id and overwrite its history and overview in place. When a different user replies, it SHALL mint
a new six-character id for the replier (checked against that user's sessions), save the restored
conversation plus new turn under the replier, and leave the source author's history, overview and
forkable id unchanged.

#### Scenario: Same author continues

- **WHEN** Alice replies to her own AI answer `a1b2c3`
- **THEN** the run's footer carries `a1b2c3`, the row `(Alice, a1b2c3)` is updated, and
  `(Alice, a1b2c3)`'s overview file is overwritten

#### Scenario: Different author continues

- **WHEN** Bob replies to Alice's AI answer `a1b2c3`
- **THEN** a new id owned by Bob is minted, the footer carries Bob's id, Alice's row and overview
  are untouched, and Bob's own row and overview hold the restored conversation plus his turn

#### Scenario: Reply chain alternates authors

- **WHEN** Alice replies to Bob's continuation answer
- **THEN** a new Alice-owned transcript is created, forked from Bob's work directory

#### Scenario: Forking an untouched original

- **WHEN** Alice forks her original id after Bob continued the chain
- **THEN** `ForkSession` resolves only Alice's original conversation, not Bob's continuation

### Requirement: Any user with access can continue a chain

Continuation SHALL NOT be restricted to the original author. A same-author continuation SHALL
reuse the source session's `/work` directory. A different-author continuation SHALL create a new
`/work` directory for the new transcript key seeded with a hardlink tree of the source session's
regular files and directories, without copying data. File owners may write in place; others may
unlink their own link to override locally. `/storage` SHALL belong to the replying caller.

#### Scenario: Another user continues prior work

- **WHEN** Bob replies to Alice's answer and Alice had written `/work/edit.png`
- **THEN** Bob's `/work` contains a hardlink to `edit.png`, so Bob can read it and create or
  replace files at any path in his own directory tree

#### Scenario: Caller storage is not shared

- **WHEN** Bob continues Alice's session
- **THEN** Bob's container's `/storage` is Bob's caller storage, not Alice's

#### Scenario: Removing a linked file is local

- **WHEN** Bob deletes `/work/edit.png` or replaces it with his own file
- **THEN** Alice's `/work/edit.png` link and file content remain intact

### Requirement: Ongoing source answers are not continuations

Every run holding a `(ownerId, sessionId)` key SHALL register in the active-session registry for
its duration. A reply to a key with an in-flight run SHALL NOT start a second continuation;
steering handles the message when enabled and otherwise the reply is a no-op. A message claimed as
a continuation trigger SHALL NOT also be steered. The claim SHALL be released when the run
completes, before its answer is posted, and the new mapping written immediately after the posted
message id is known.

#### Scenario: Reply during an active run

- **WHEN** a human replies to an answer whose session has a run in flight
- **THEN** no new run starts and the reply is handled by steering when enabled

#### Scenario: Reply after the active run ends

- **WHEN** the in-flight run has finished and a human replies again
- **THEN** a new continuation run starts from that answer's session and work directory

#### Scenario: Concurrent replies

- **WHEN** two replies targeting the same answer arrive together
- **THEN** at most one continuation run starts

#### Scenario: Continuation trigger is not steered elsewhere

- **WHEN** a reply starts a continuation while an unrelated run is active in the same channel
- **THEN** the continuation-trigger message is not delivered to the unrelated run's steering queue

#### Scenario: Steering disabled during an active run

- **WHEN** steering is disabled and a human replies to an ongoing answer
- **THEN** no new run starts

#### Scenario: Non-continuation run holds the same key

- **WHEN** a `/ai` or `ForkSession` run is in flight under the referenced answer's key
- **THEN** a reply does not start a concurrent continuation run

#### Scenario: Fast reply to a continuation answer

- **WHEN** a human replies immediately after the continuation's answer is posted
- **THEN** the mapping is written before the reply is processed and the former run's claim no
  longer blocks the new continuation

### Requirement: Continuation updates history and overview outcomes in place

A same-author continuation run SHALL replace that session's history row and overwrite the
session's existing overview file in place, preserving the session id and the overview filename
based on the session's original start time. A cross-user continuation SHALL write one new history
row and overview for the new transcript owner. Outcomes on failure or cancellation after the
assistant was reached SHALL update the same targets rather than adding new ones.

#### Scenario: History updated

- **WHEN** a same-author continuation run completes with the assistant reached
- **THEN** that session's single history row holds the restored conversation plus the new turn

#### Scenario: Overview overwritten

- **WHEN** a same-author continuation run reaches the assistant
- **THEN** the session's existing overview file is replaced with the latest run's overview

#### Scenario: Failed continuation

- **WHEN** a continuation run fails or is cancelled after reaching the assistant
- **THEN** the same history row (same-author) or new row (cross-user) and overview are updated with
  the observed outcome

#### Scenario: Cross-user overview records its source

- **WHEN** Bob's cross-user continuation writes his overview
- **THEN** the overview names Alice's source session id

#### Scenario: Sandbox disabled

- **WHEN** reply continuation runs with the sandbox disabled
- **THEN** history and message mapping are still updated and no overview or `/work` is written
