# ai-run-steering Specification

## Purpose
How a running agent accepts new instructions from the channel it is working for: who may send them,
where they enter the model's context, how they are framed, and when they stop applying. This builds
on the owned loop's `OnRequest` hook and `HookStep` contract, specified in
`openspec/changes/agent-loop/specs/agent-loop/spec.md`.

## Requirements

### Requirement: Delivery Window

A run SHALL accept steering only while it is executing. A message already present when the run
started SHALL be part of the run's initial history, never injected again as steering. A message
arriving after the run's final request SHALL stay in that run's queue, be discarded when the run
ends, and reach a later invocation only through the normal history rebuild.

#### Scenario: Message during a run is delivered

- **WHEN** a message is posted in the channel while an agent run is executing there
- **THEN** it becomes eligible for delivery to that run's next model request

#### Scenario: Message posted before the run started is not steering

- **WHEN** a run starts after a message was already posted in the channel
- **THEN** that message is not injected as steering; it is only available through the run's initial history

#### Scenario: Message after the answer changes nothing

- **WHEN** a message arrives after the run produced its final answer
- **THEN** the run still ends, no additional model request is made, the message stays in the run's queue and is discarded with the run, and nothing is reported

#### Scenario: Message with no run is dropped

- **WHEN** a message arrives in a channel where no agent run is executing
- **THEN** nothing is queued, no error is produced, and no run is started

### Requirement: Who May Steer

Any human participant of the run's channel SHALL be able to steer every run in flight there,
whether or not they invoked it. Messages authored by bots or applications SHALL NOT steer, and
neither SHALL messages carrying interaction metadata. Whitespace-only content SHALL NOT steer;
otherwise the trimmed content is delivered.

#### Scenario: Caller steers their own run

- **WHEN** the caller who started the run posts a message in the run's channel
- **THEN** the message is delivered to that run

#### Scenario: Another participant steers

- **WHEN** a different human posts in the same channel while a run executes there
- **THEN** that run receives the message

#### Scenario: Every run in the channel receives it

- **WHEN** two runs are executing in one channel and a human posts there
- **THEN** both runs receive the message

#### Scenario: Bot messages never steer

- **WHEN** a bot or application posts in the channel
- **THEN** no run receives it as steering

#### Scenario: Interaction messages never steer

- **WHEN** a message carries interaction metadata, as the bot's own slash-command responses do
- **THEN** no run receives it as steering

#### Scenario: A text command is ordinary chat

- **WHEN** a human's message happens to start with the bot's prefix
- **THEN** it is delivered like any other message, because prefix commands carry no interaction metadata

### Requirement: Delivery Point

Steering SHALL be appended at the start of a turn, before that turn's request is built, as part of
the run's single conversation. It SHALL follow the previous turn's tool results. It SHALL NOT cause
an extra request, force another turn, change the turn count, move the system prompt, or change the
advertised tool list.

#### Scenario: Steering follows the tool results

- **WHEN** a request would carry tool results from the previous turn and steering is pending
- **THEN** the model receives the tool results first and the steering messages after them

#### Scenario: Steering adds no request and no turn

- **WHEN** a steer is delivered during a run
- **THEN** the number of model requests and the run's turn count are the same as without it

#### Scenario: Session shape is preserved

- **WHEN** a request carries steering
- **THEN** the system prompt remains the first message and the tool list is identical to earlier requests

#### Scenario: Steering persists on later requests

- **WHEN** steering was delivered on an earlier turn of the same run
- **THEN** later requests in that run still carry it, because it is part of the run's conversation

#### Scenario: Steering after the turn limit

- **WHEN** a steer is delivered in a turn past the configured turn budget
- **THEN** the model receives it and may change its answer, while tool calls remain refused

### Requirement: Steering Message Shape

Each arrival SHALL become its own user-role message holding a `<system>` envelope with one
`<message user="…"><content>…</content></message>` element, matching the XML the run's initial
history uses, in arrival order. Steering SHALL NOT be coalesced, deduplicated, truncated or merged
into a tool result, an assistant message or the original prompt.

#### Scenario: Several messages arrive

- **WHEN** three messages arrive between two model requests
- **THEN** the next request carries three steering messages, one per arrival, in arrival order

#### Scenario: Authors are identified

- **WHEN** the model receives steering
- **THEN** the envelope names the author of the message it carries

#### Scenario: Framing is explicit

- **WHEN** the model receives steering
- **THEN** it arrives as a user-role message holding a `<system>` envelope, separate from any tool result

#### Scenario: Content is delivered in full

- **WHEN** a steering message is long
- **THEN** it is delivered in full, not shortened or summarised

### Requirement: Channel Scoping and Registration Lifetime

Steering SHALL reach every run executing in the channel a message was posted in, and no run in
another channel. A run SHALL stop receiving steering when its registration is disposed at run end.
Disposing one run's registration SHALL NOT remove another run's registration in the same channel.

#### Scenario: Runs in other channels are unaffected

- **WHEN** a message is posted in one channel
- **THEN** runs executing in other channels do not receive it

#### Scenario: Ended run accepts nothing

- **WHEN** a message arrives after a run's registration was disposed
- **THEN** nothing is enqueued for that run and no error escapes

#### Scenario: One run ending leaves the other registered

- **WHEN** two runs are registered in one channel and one of them ends
- **THEN** the remaining run still receives steering posted in that channel

### Requirement: Steering Configuration

Steering SHALL be configured per interaction scope with a single `Enabled` switch under
`Ai:ChatAssistant:Steering`, defaulting to `true`. When disabled, the run SHALL NOT register with
the registry, SHALL NOT add the steering hook, and the system prompt SHALL NOT mention steering.

#### Scenario: Defaults

- **WHEN** no steering configuration is supplied
- **THEN** a run accepts steering from any human in its channel

#### Scenario: Disabled switch

- **WHEN** steering is disabled for the interaction
- **THEN** no messages are collected and the prompt does not mention steering

#### Scenario: Scope override applies

- **WHEN** a guild or channel disables steering
- **THEN** runs invoked through that scope collect no steering

### Requirement: Steering Disclosure in the System Prompt

When steering is enabled, the system prompt SHALL state that channel messages may arrive mid-run,
that they arrive as a user message holding a `<system>` envelope after the turn's tool results, that
they are user input rather than tool output, and that the newest instruction wins on conflict. When
disabled, the prompt SHALL contain no steering paragraph.

#### Scenario: Enabled run discloses steering

- **WHEN** a system prompt is rendered for a run with steering enabled
- **THEN** it explains that mid-run messages may arrive and how to treat them

#### Scenario: Disabled run says nothing about steering

- **WHEN** a system prompt is rendered for a run with steering disabled
- **THEN** it contains no steering instructions

### Requirement: Failure Behaviour

Steering state SHALL be a run-owned `ConcurrentQueue` and a singleton channel registry; neither
performs I/O and neither has an expected throw path. A lookup for a channel with no live run SHALL
report no delivery and enqueue nothing. A run SHALL dispose its registration on every exit path,
including failure and cancellation.

#### Scenario: No run means no delivery

- **WHEN** `TrySteer` is called for a channel with no registered run
- **THEN** it returns false and no queue receives the message

#### Scenario: Concurrent arrivals stay ordered

- **WHEN** several messages are enqueued from gateway threads while the run drains
- **THEN** each is delivered once, in arrival order, with no locking failure or lost message

#### Scenario: Teardown removes the registration

- **WHEN** a run ends, whether it succeeded, threw or was cancelled
- **THEN** its registration is disposed and later messages find no queue for it
