# agent-loop Specification

## Purpose
The contract of the owned agent loop: how a run advances turn by turn, how hooks observe and
change it, why and how a run stops, how tool calls execute and fail, and how tools and hooks share
per-run state.

## Requirements

### Requirement: Turn Shape

A turn SHALL be exactly one provider request plus the tool calls that response asked for, repeated
until a stop condition ends the run. `AgentRun.Turn` SHALL count requests made, incremented before
the request is built, so the first request is turn 1. Tool results SHALL be appended before the
next request, and every request SHALL carry the run's whole conversation.

#### Scenario: An answer ends the run in one turn

- **WHEN** the model returns an assistant message with no tool calls
- **THEN** the run stops after one request and one turn

#### Scenario: A tool batch feeds the next request

- **WHEN** the model returns a response containing tool calls
- **THEN** the loop appends the assistant message, executes the batch, appends one tool message
  carrying every result, and sends the conversation again

#### Scenario: Every request carries the whole conversation

- **WHEN** a run makes several requests
- **THEN** each request contains every message appended so far, not a per-iteration reconstruction

### Requirement: One Conversation

There SHALL be one conversation, `AgentRun.Messages`. `ReplaceMessages` SHALL replace it wholesale,
which is how a fork swaps in restored history. A hook SHALL NOT substitute a different conversation
for a single request; the loop always sends the run's conversation. The run's `Tools` and `Options`
are set by the invoker and never edited by the loop.

#### Scenario: A fork replaces the conversation

- **WHEN** an `OnRequest` step calls `ReplaceMessages` with restored history
- **THEN** that history is what the provider receives for that request and what the run contains
  afterwards

### Requirement: Message Snapshots and Per-Request Overrides

`AgentRun.Messages` SHALL be an immutable array replaced on append, so a value captured by a hook
body stays a consistent snapshot while later steps append. Tools and options for one request SHALL
live on `AgentRequest`: a hook changing them SHALL NOT change the run.

#### Scenario: A captured message list is a snapshot

- **WHEN** a hook body captures `run.Messages` and a later step appends a message
- **THEN** the captured list still has its original length and the run's list has the new message

#### Scenario: Request options do not leak into the run

- **WHEN** a hook changes `AgentRequest.Options` for one request
- **THEN** the run's own options are unchanged and the next request starts from them again

### Requirement: Two-Phase Hook Contract

Each hook point SHALL run in two phases: first every hook body in registration order, collecting the
returned `HookStep?`s, then the collected steps in that same order, awaited one at a time. Bodies
SHALL be synchronous and receive `IReadOnlyAgentRun`. Steps SHALL receive the mutable `AgentRun`.

#### Scenario: All bodies run before any step

- **WHEN** two hooks both return a step for the same point
- **THEN** the observed order is first body, second body, first step, second step

#### Scenario: Work started in bodies overlaps

- **WHEN** two hooks start an asynchronous round-trip in their bodies and await it in their steps
- **THEN** both round-trips are in flight before the first step applies

### Requirement: Hook Bodies Are Read-Only

A hook body SHALL NOT mutate the run: `IReadOnlyAgentRun` hides stopping, appending, replacing and
feature writes. Every body at a point therefore observes the state as it entered the point. A step
MAY rely on every hook body and every earlier step, and SHALL NOT rely on a later step.

#### Scenario: A body cannot mutate the run

- **WHEN** a hook body wants to append a message, stop the run or change a feature
- **THEN** it returns a `HookStep` that performs the mutation, because the body only sees
  `IReadOnlyAgentRun`

#### Scenario: A body observes the state as it entered the point

- **WHEN** a later hook body inspects the run
- **THEN** it sees the state before any of the point's steps ran

### Requirement: Payloads Reach Steps Through Closures

A step SHALL receive only the run; the point's payload — `AgentRequest`, `ChatResponse`,
`AgentToolCall` — SHALL be reached through the body's closure. A body SHALL NOT await work that
another hook's step owns, because no step has run yet.

#### Scenario: A step uses the payload its body captured

- **WHEN** a hook wants to change `AgentToolCall.Result` after a call finishes
- **THEN** its body captures the call and its step assigns the result through that capture

#### Scenario: Bodies must not await another hook's step

- **WHEN** a body awaits work that only another hook's step would complete
- **THEN** the run cannot progress, because bodies all run before any step starts

### Requirement: Hook Points

The loop SHALL provide six points: `OnRequest` before a request is built; `OnResponse` after a
response is accumulated and before its assistant message is appended; `OnToolCallStarting` before
each call; `OnToolCallCompleted` after it finishes; `OnTurnCompleted` after the turn's tool message
is appended; `OnRunCompleted` once after the loop ends.

#### Scenario: Turn completion follows the tool message

- **WHEN** a turn's tool calls finish
- **THEN** the tool message is appended before `OnTurnCompleted` runs

#### Scenario: A response hook runs before the message is appended

- **WHEN** the provider returns a response
- **THEN** `OnResponse` sees the response while the run's conversation does not yet contain it

### Requirement: Per-Request Tool and Option Overrides

An `OnRequest` step SHALL be able to replace or narrow `AgentRequest.Tools` and
`AgentRequest.Options` for that request only. The run's registry SHALL remain unchanged, and a tool
withheld this way SHALL NOT be executable even if the model calls it. After the steps have run, the
loop SHALL copy `AgentRequest.Tools` into `AgentRequest.Options.Tools` before sending, so tool
advertising is expressed only through `AgentRequest.Tools`.

#### Scenario: A request override applies to one request only

- **WHEN** an `OnRequest` step withholds a tool from `AgentRequest.Tools`
- **THEN** the provider is told about the narrowed list for this request, the run's registry is
  unchanged, and the withheld tool cannot execute

### Requirement: Tool Call Outcomes Are Hook-Decidable

An `OnToolCallStarting` hook SHALL be able to set `AgentToolCall.Refusal` to skip execution and
become the result. An `OnToolCallCompleted` hook SHALL be able to replace `AgentToolCall.Result`.

#### Scenario: A refused call skips execution and becomes the result

- **WHEN** an `OnToolCallStarting` step sets a refusal
- **THEN** the tool does not run and the refusal text is the result the model receives

#### Scenario: A completed call's result can be replaced

- **WHEN** an `OnToolCallCompleted` step assigns `AgentToolCall.Result`
- **THEN** that text is what the tool message carries

### Requirement: Stop Reasons

A finished run SHALL end with exactly one of `Answered`, `TurnLimit`, `ProviderError`, `Cancelled`
or `HookFailure` — an exception that escapes the loop records its reason before propagating, so a
run never ends without one. The first stop SHALL win and later stops SHALL NOT replace it. A stop
requested by a hook SHALL be honoured at the end of the current turn, which still completes, and
SHALL take precedence over `Answered`.

#### Scenario: A hook stops the run

- **WHEN** an `OnTurnCompleted` step calls `AgentRun.Stop`
- **THEN** the run ends after that turn with that reason and no further request is made

#### Scenario: The first stop reason wins

- **WHEN** two hooks stop the run in the same point with different reasons
- **THEN** the reason set first is the run's stop reason

#### Scenario: A cleanup failure does not rewrite the reason

- **WHEN** `OnRunCompleted` throws after the run already set a reason
- **THEN** the hook failure propagates as `AgentLoopHookException` and the run's stop reason is unchanged

### Requirement: Answering and Continuation

`Answered` SHALL be set only when the response had no tool calls and no hook asked to continue.
`RequestContinue` SHALL force another turn, but only when called after the request was built: the
flag is cleared once a request is built, so input added while building it does not extend the run.

#### Scenario: Steering does not force a turn

- **WHEN** messages are added to the conversation while the request is being built, or arrive after
  the model has answered without tool calls
- **THEN** the run still ends with `Answered`; the messages wait for the next invocation instead of
  re-prompting the model

#### Scenario: An explicit continue request forces another turn

- **WHEN** a hook calls `RequestContinue` after the request was built
- **THEN** the loop makes another request even though the model answered without calling a tool

### Requirement: Hard Turn Limit

A run that reaches `AgentLoopRunner.HardTurnLimit` requests without stopping SHALL stop with
`TurnLimit`. This limit SHALL be a safety net for a missing budget hook, not the configured turn
budget.

#### Scenario: The hard turn limit is a backstop

- **WHEN** a run reaches `HardTurnLimit` requests without stopping
- **THEN** the run stops with `TurnLimit` instead of looping forever

### Requirement: Provider Error

`ProviderError` SHALL be set when the response yields no assistant message, or when the assistant
message contains an error content.

#### Scenario: Provider failure stops the run

- **WHEN** the provider returns no assistant message, or one containing an error content
- **THEN** the run stops with `ProviderError`

### Requirement: Cancellation and Partial Turns

A cancelled run SHALL be recorded as `Cancelled`, and `OperationCanceledException` SHALL still
propagate to the caller after any partial assistant message produced by the cancelled request has
been appended, so the partial turn is inspectable. `OnRunCompleted` SHALL still run. This applies to
the request and tool paths, which rethrow the exception unwrapped; an `OperationCanceledException`
raised by a hook body or step is reported as a hook failure like any other, per "Hook Failure
Collection".

#### Scenario: A cancelled request keeps its partial turn

- **WHEN** the provider is cancelled after streaming part of a response
- **THEN** the streamed assistant text is appended, the stop reason becomes `Cancelled`, and the
  cancellation exception propagates

### Requirement: Tool Execution Order

Tool calls in one batch SHALL execute serially, in the order the model requested them. Each call
SHALL pass through `OnToolCallStarting` before it runs and `OnToolCallCompleted` after it finishes,
and the batch SHALL be answered with one tool message carrying every result.

#### Scenario: A batch runs one call at a time in call order

- **WHEN** the model requests three tool calls in one response
- **THEN** each starts only after the previous one finished, in the order requested

### Requirement: Tool Failures Are Model-Visible

A failing tool SHALL NOT fail the run. A `ToolFailureException` SHALL contribute its message; any
other exception SHALL contribute `Tool '<name>' failed: <message>`; a failure to bind the call's
arguments SHALL be reported the same way. The run continues with that result in the conversation.

#### Scenario: A broken tool does not end the run

- **WHEN** a tool throws an unexpected exception
- **THEN** the model receives a result naming the failure and the loop proceeds to the next request

#### Scenario: A tool-reported failure is passed through

- **WHEN** a tool throws `ToolFailureException`
- **THEN** the model receives the exception's message as the tool result, and the run continues

#### Scenario: Unparseable arguments are reported

- **WHEN** a tool call's arguments cannot be bound to the tool's signature
- **THEN** the failure is reported to the model as that call's result instead of failing the run

### Requirement: Unknown and Withheld Tools

Tool lookup SHALL use the list advertised for the current request. A call to an unknown or withheld
tool SHALL NOT execute, and the model SHALL receive an unknown-tool result.

#### Scenario: Unknown and withheld tools are reported

- **WHEN** the model calls a tool that is not in the list advertised for this request
- **THEN** the call does not execute and the model receives an unknown-tool result

### Requirement: Tool Cancellation and Result Mapping

Cancellation SHALL NOT be swallowed by tool execution: the call's result is marked cancelled and
the exception propagates. A tool returning an `IToolResult` SHALL contribute its `Text`; `null`
SHALL contribute an empty result.

#### Scenario: A cancelled tool propagates

- **WHEN** a tool throws `OperationCanceledException`
- **THEN** the call is recorded as cancelled and the exception reaches the caller

### Requirement: Typed Feature Slots

The run SHALL expose typed per-run slots through `AgentRun.Features`, addressed by exact type:
`Set<T>` adds or replaces, `Get<T>`/`TryGet<T>` read, `Remove<T>` removes. Bodies SHALL receive the
read-only `IFeatureCollection`; writes SHALL happen through a `HookStep`.

#### Scenario: Slots are addressed by type

- **WHEN** a feature is set under a type
- **THEN** it is found under that same type, replaced by a second `Set` of that type, and gone after
  `Remove`

#### Scenario: A feature registered under an interface is found by that interface

- **WHEN** a fork is set as a `SessionForkFeature`
- **THEN** it is found by that type and not by any other registration

### Requirement: Features Are Shared Through the Run

A tool SHALL reach the run's features by closing over the run it was built with. The loop SHALL NOT
inspect features: they channel state between invoker, hooks and tools, and a feature SHALL have at
most one writer per turn.

#### Scenario: A tool hands state to a hook

- **WHEN** a tool writes a feature through its closure over the run
- **THEN** a later hook body reads the same instance through `IReadOnlyAgentRun.Features`

#### Scenario: One writer per slot per turn

- **WHEN** two tools in one batch would write the same feature slot
- **THEN** the contract is violated, because the collection is not thread-safe

### Requirement: Hook Failure Collection

A failing body SHALL contribute no step but SHALL NOT prevent other bodies or steps from running.
All failures at a point SHALL be collected and thrown as one `AgentLoopHookException` listing them,
with the first as its inner exception.

#### Scenario: A failing body does not orphan another hook's step

- **WHEN** one hook's body throws at a point and another hook returned a step
- **THEN** the other hook's step still runs, and the failure surfaces afterwards

#### Scenario: A failing step does not stop later steps

- **WHEN** a step throws
- **THEN** the remaining steps at that point still run, in order

#### Scenario: Failures are aggregated

- **WHEN** several bodies or steps fail at one point
- **THEN** one `AgentLoopHookException` reports every failure, with the first as its inner exception

### Requirement: Run Completion Always Runs

`OnRunCompleted` SHALL run for every ending — answered, provider failure, hook failure and
cancellation — with a token that cannot cancel it. If the run already failed, a cleanup failure
SHALL NOT mask the run's own failure.

#### Scenario: Cleanup runs on the failure path

- **WHEN** the provider throws, or a hook fails, or the run is cancelled
- **THEN** `OnRunCompleted` still runs

#### Scenario: Cleanup cannot mask the run's failure

- **WHEN** the run fails and `OnRunCompleted` also fails
- **THEN** the run's failure is the one that propagates

### Requirement: Hook Ordering Is Never Concurrent

Hook bodies and steps SHALL never run concurrently with each other, however tool execution is
scheduled. If tool execution ever becomes concurrent, the loop SHALL still emit both per-call
points itself, in call order, and SHALL NOT emit them from inside concurrent tasks.

#### Scenario: Hook execution is ordered and non-overlapping today

- **WHEN** the loop runs a batch of tool calls
- **THEN** no two hook bodies and no two steps run at the same time

#### Scenario: Concurrency may not reorder hook points

- **WHEN** tool execution is made concurrent in a future change
- **THEN** per-call hook points are still emitted by the loop in call order, not by the tools

### Requirement: Hook Ordering Under Concurrent Tool Execution

Under concurrent tool execution, every `OnToolCallStarting` body and step for a batch SHALL run
before any tool starts, and every `OnToolCallCompleted` body and step SHALL run after all calls
settle, ordered by call. A concurrently executing tool SHALL write a feature only in those ordered
steps or be that slot's sole writer.

#### Scenario: Starting points precede the fan-out

- **WHEN** a batch runs concurrently
- **THEN** every starting point in the batch is emitted before the first tool begins

#### Scenario: Completed points follow the fan-in

- **WHEN** all calls in a concurrent batch have settled
- **THEN** their completed points are emitted in call order

#### Scenario: A concurrent tool does not race a feature slot

- **WHEN** a tool under concurrent execution writes run features
- **THEN** it either writes only in an ordered hook step or is that slot's only writer in the turn
