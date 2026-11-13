# Spec Delta

## Purpose

Lets the assistant keep the full conversation of every session in the database and start a new
invocation from an earlier session's context, so work can continue where a past run stopped instead
of being re-derived from chat history.

## ADDED Requirements

### Requirement: Full session history is persisted

At the end of every run that reaches the assistant the bot SHALL write one row keyed by author id and
session id, whose data is a JSON document of the messages the provider was sent, including complete
tool arguments and complete tool results. A run that ends in an exception SHALL still store the
messages observed so far.

#### Scenario: Answered run
- **WHEN** a run produces an answer
- **THEN** one row exists for its author and session id containing the provider-visible messages

#### Scenario: Run throws
- **WHEN** the agent throws after at least one model request
- **THEN** the messages observed so far are still stored

#### Scenario: Arguments are complete
- **WHEN** a stored run called a tool with a long argument
- **THEN** the stored data holds the argument in full, not the chat preview

#### Scenario: Overview and row are independent
- **WHEN** the overview write fails but the row write succeeds, or the reverse
- **THEN** the run still answers, and the surviving store is usable on its own

### Requirement: A stored row belongs to the run that wrote it

The row SHALL be written once per run, not per request. A retry for the same run (same start time)
SHALL replace that run's own row; a row written by a different run SHALL NOT be overwritten.

#### Scenario: One row per session
- **WHEN** a run's store step is retried for the same author, session id and start time
- **THEN** the second write updates the row instead of creating a duplicate

#### Scenario: A conflicting id never overwrites
- **WHEN** an insert collides with an existing row for that author and session id
- **THEN** the write is skipped and logged, and the existing row is unchanged

### Requirement: The stored history is the outgoing message list

Stored history SHALL be the exact message list the provider was sent for the run's final request,
plus the final assistant message: verbatim text, reasoning, tool arguments, call ids and block
types. Nothing SHALL be summarised, clipped or normalised on the way in.

#### Scenario: Reasoning is retained
- **WHEN** the provider returns reasoning and the framework keeps it in the conversation
- **THEN** it is stored exactly as it appeared in the outgoing message list

#### Scenario: Provider returns none
- **WHEN** the provider returns no reasoning
- **THEN** the run stores normally and a fork of that session still succeeds

#### Scenario: Nothing is clipped
- **WHEN** a tool call's arguments or a tool result are large
- **THEN** they are stored in full, not truncated as the overview file does

### Requirement: Stored history is not exposed or garbage collected

Stored history SHALL NOT be returned to the model as text by any tool or prompt, SHALL NOT appear in
an overview file, and SHALL NOT be deleted automatically. Retention and garbage collection for stored
history are explicitly out of scope.

#### Scenario: No listing tool
- **WHEN** the model wants to inspect stored sessions
- **THEN** no tool returns stored history text

#### Scenario: Overview pruned, row kept
- **WHEN** retention deletes a session's overview file
- **THEN** its stored history remains and a fork of that session still works

#### Scenario: Row deleted
- **WHEN** a stored row is missing
- **THEN** forking that session fails while its overview may still be readable

### Requirement: The assistant offers a fork tool

The assistant SHALL have a `ForkSession(sessionId, explanation?)` tool that records a request to
continue the identified session. Its description SHALL state that an accepted fork discards the
current context, including work already done in the current run. A run SHALL accept at most one
fork. On acceptance the tool SHALL return a result stating that the fork was applied.

#### Scenario: Fork accepted
- **WHEN** the model calls `ForkSession` with a session id belonging to the invoking author
- **THEN** the tool returns that the fork was applied and the next model request uses the forked context

#### Scenario: Unknown session
- **WHEN** the model forks an id that does not resolve for the author
- **THEN** the tool returns a failure and the current context is unchanged

#### Scenario: Running session
- **WHEN** the model forks the id of the run it is currently in
- **THEN** no stored session matches it (the row is written when the run ends) and the tool returns a failure

#### Scenario: Second fork
- **WHEN** the model forks twice in one run
- **THEN** the second call returns a failure and the first fork stays in effect

#### Scenario: Fork on the last turn
- **WHEN** the model forks and the run ends without another model request
- **THEN** nothing is substituted, the run's result is unaffected, and the overview still records the call

#### Scenario: Fork of a forked session
- **WHEN** the model forks a session that was itself created by a fork
- **THEN** it restores that session's own stored history, which already contains its source

#### Scenario: Description warns
- **WHEN** the model reads the tool description
- **THEN** it is told that the fork replaces the context and loses the current run's progress

### Requirement: Replacement is delivered from the next model request

After an accepted fork, every subsequent model request SHALL send the current run's system prompt
first, then the forked session's stored history, then a fork notice. Later requests SHALL re-apply the
substitution so it survives the agent rebuilding its history, keeping messages produced after the fork
— tool calls, tool results and steering input — after the notice.

#### Scenario: First request after the fork
- **WHEN** the model request following an accepted fork is sent
- **THEN** it contains the current system prompt, the forked history, and the fork notice

#### Scenario: Later request keeps the fork
- **WHEN** the agent sends another request after the fork
- **THEN** the forked history is still the context, not the original conversation

#### Scenario: New tool result after the fork
- **WHEN** a tool runs after the fork
- **THEN** its call and result appear after the fork notice

#### Scenario: Steering after the fork
- **WHEN** the run receives steering input after the fork
- **THEN** the steering message appears after the fork notice

#### Scenario: Steering received before the fork
- **WHEN** steering was delivered earlier in the same run and the fork follows
- **THEN** it appears once after the fork notice, not inside it and not duplicated

### Requirement: The current system prompt wins over the forked one

The forked session's system prompt, tool list, time, caller, notes and scope overrides SHALL NOT be
delivered to the model. The current run's system prompt SHALL remain the first message. This is a
deliberate exception to wholesale replacement, because the agent's tool list and prompt are fixed
when the agent is built for the current run.

#### Scenario: Old prompt dropped
- **WHEN** a forked session's stored history begins with its own system message
- **THEN** that message is not delivered and the current system prompt is first

#### Scenario: Current tools only
- **WHEN** the forked session ran with a different tool configuration
- **THEN** the model sees only the current run's tool list and prompt

### Requirement: The fork notice explains the discontinuity

The fork notice SHALL be a user-role message holding a `<system>` envelope (the session's system
prompt stays first and unchanged). It SHALL state that a fresh invocation was forked into this
session, SHALL include the explanation when one was supplied, and SHALL list the current invocation's
messages preceding the fork as text in the run's history message format. It SHALL NOT contain
reasoning.

#### Scenario: With explanation
- **WHEN** the fork supplies an explanation
- **THEN** the notice includes it

#### Scenario: Without explanation
- **WHEN** the fork omits an explanation
- **THEN** the notice states the fork without an explanation

#### Scenario: Triggering request preserved
- **WHEN** the fork was caused by a user request in the current run
- **THEN** the notice lists that request so the model knows why it is here

### Requirement: Restored context is verbatim

A fork SHALL deliver the stored messages in their recorded order, with two and only two changes: the
stored leading system message is replaced by the current run's system prompt, and a trailing
assistant message whose tool calls have no results is dropped. Reasoning, tool calls, results, block
types and message boundaries SHALL otherwise be preserved exactly. Unreadable history SHALL fail the
fork as a whole rather than deliver a partial context.

#### Scenario: Reasoning is restored
- **WHEN** stored history contains reasoning blocks
- **THEN** the forked request contains them, unchanged

#### Scenario: Order and structure preserved
- **WHEN** a session is restored
- **THEN** its messages arrive in the recorded order with the same roles, calls and results

#### Scenario: Trailing unanswered call
- **WHEN** the stored history ends with tool calls that have no results
- **THEN** that final message is dropped and the rest is restored

#### Scenario: Unreadable history
- **WHEN** the stored data cannot be parsed into messages
- **THEN** the fork fails and the run keeps its current context

### Requirement: Forking is author-scoped

`ForkSession` SHALL resolve sessions only for the author id of the invoking run. Another author's
session SHALL be indistinguishable from a nonexistent one. Access SHALL NOT be restricted by guild or
channel, because the stored conversation belongs to its author.

#### Scenario: Another author's id
- **WHEN** the model forks an id stored for a different author
- **THEN** the tool reports that no such session exists

#### Scenario: Same author, other guild
- **WHEN** the author forks a session recorded in a different guild or channel
- **THEN** the fork is accepted

#### Scenario: Failure leaves context alone
- **WHEN** an authorization failure occurs
- **THEN** the run continues with the context it already had

### Requirement: Fork failures are contained

A fork that fails — unknown id, current id, second fork, unavailable or unparseable store — SHALL
return a failed tool result and SHALL leave the run's context unchanged. The run SHALL continue and
still produce an answer.

#### Scenario: Store unavailable
- **WHEN** the stored history cannot be read because the store fails
- **THEN** the tool returns a failure, the context is unchanged, and the run answers from what it has

### Requirement: Forking does not change turn accounting

The turn budget SHALL count only requests made in the current run. Turns belonging to the forked
session's history SHALL NOT be charged against the current budget or reported in its footer.

#### Scenario: Turns after a fork
- **WHEN** a run forks and then answers
- **THEN** its reported turn count covers only its own requests
