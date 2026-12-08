# Design

See `proposal.md` for motivation and `specs/agent-loop/spec.md` for the behaviour contract.

## Context

`AgentLoopRunner` is a small loop over one mutable `AgentRun`: build a request, call the streaming
chat client, append the assistant message, execute the tool batch, run the turn-completed hooks,
decide whether to continue. The loop knows nothing about Discord, budgets, forks or steering.
Everything application-specific arrives as `IAgentLoopHooks`; everything that must be shared
between a tool and a hook arrives as a run feature. `SteeringQueue` and `HardTurnLimit` sit beside
the loop as helpers/backstops, not inside its contract.

The four things this shape is meant to enable, and how they map:

- **Fork** — an `OnRequest` step calls `AgentRun.ReplaceMessages`, and possibly narrows
  `AgentRequest.Tools` and `Options`; the same conversation then goes to the provider.
- **Steering** — an `OnRequest` step drains `SteeringQueue` into `run.Messages`, so messages that
  arrived during the previous request are part of the next one.
- **Budget** — `OnRequest`/`OnToolCallStarting` steps read and update `AgentProgress` held as a
  runner feature; `OnToolCallStarting` can refuse calls, `OnRequest` can withhold tools for one
  forced answer.
- **Observability** — `OnToolCallStarting`/`OnToolCallCompleted` steps record calls into
  `AgentProgress`; `OnRunCompleted` runs on every ending.

## Goals / Non-Goals

**Goals:**

- A loop whose turn, stop and failure semantics are ours and testable without the agent framework.
- One extension mechanism for every application concern, with deterministic ordering.
- Per-request control (tools, options, conversation) without the loop owning policy.
- A shared typed state channel between the invoker, hooks and tools.
- Serial, predictable tool execution that matches the framework's default.

**Non-Goals:**

- Wiring the loop into `ChatAssistant`/`AiAgentFactory`, or implementing any of the app hooks.
- Concurrent tool execution (recorded as an open question below).
- Persisting runs, streaming assistant tokens to Discord, or retrying providers.
- A general middleware/pipeline abstraction: hooks are a flat ordered list, not a graph.

## Decisions

### Hooks return steps instead of taking pass numbers or a work bag

A hook body is synchronous and returns `HookStep?`, a `ValueTask`-returning delegate it may build
with `Hook.Sync` or `Hook.Seq`. This buys overlap without concurrency: a body that wants an early
round-trip (resolving a fork's stored history, loading a budget) starts it there and returns the
step that awaits it, so all hooks' I/O is in flight before the first step applies to the run. That
is what keeps a point's per-hook I/O off the critical path without running callbacks concurrently.

The alternatives were worse for this codebase. A pass-number protocol (`Before(point, pass)`)
requires every hook to agree on what a pass means and leaves ordering implicit in the numbers. A
mutable work bag shared between phases loses typing, makes it unclear which phase may write what,
and invites a body to observe another hook's half-applied work. The closure step is the smallest
thing that expresses "start here, apply there".

Because all bodies run first, a body must never await another hook's step — it would deadlock.
This is documented on `IAgentLoopHooks` rather than enforced in types, because enforcing it needs
either concurrency primitives or an async body, and an async body is exactly the pass-number shape
we rejected.

### Hook bodies see a read-only run

`IReadOnlyAgentRun` hides `Stop`, `Append`, `ReplaceMessages`, `RequestContinue` and the mutable
`FeatureCollection`. The guarantee is that every hook body at a point observes the run as it
entered the point: later bodies are not surprised by an earlier body's mutation, and ordering
decisions stay about observation, not mutation. Steps get `AgentRun`, and their order is the
registration order. The split also makes it obvious where a mutation belongs when reviewing a hook:
a body that wants to write is a bug.

Read-only is not immutable. `Messages` is a snapshot, but message objects and `Options` are live.
A body that starts background work must take what it needs before its first `await`; this is
stated on the interface because the compiler cannot enforce it.

### One ordered hook list, not a fan-out policy per point

Hooks are a flat `IReadOnlyList<IAgentLoopHooks>`; the runner iterates it at every point, and the
only ordering is list position. There is no per-point registration, priority field, or policy for
which hooks see which payload. A hook that only cares about one point overrides one method; the
interface's default implementations return `null`.

A fan-out policy (e.g. observers before mutators, or a priority queue) would add a second source of
ordering truth next to the list, and the two would disagree exactly when a bug depends on order.
List position is inspectable in the composition root and in tests, and it is the same order for
bodies and steps, so "who sees what first" has one answer.

### Failure does not stop the point; it is collected and thrown once

`PointAsync` catches each body and each step independently: a failing body contributes no step, a
failing step does not stop later steps, and every failure at the point is collected. The point then
throws one `AgentLoopHookException` listing them, with the first as its inner exception. This keeps
the run's state consistent — every other hook's intended mutation still applies — and makes the
failure report complete instead of reporting only whichever hook happened to be first. A run whose
hook failed still gets `OnRunCompleted`, because recording and cleanup are exactly what must happen
after a failure.

`OnRunCompleted` gets `CancellationToken.None`: a cancelled run must still record its ending, and
the cleanup pass must not be skipped because the caller's token is already cancelled. If cleanup
itself fails and the run already failed, the run's failure wins — a broken recorder must not hide
the reason the run died.

### `AgentRun.Messages` is an immutable array that is swapped, not mutated

A hook body may capture `run.Messages` and iterate it from a task that outlives the body. With a
`List<ChatMessage>` that task can enumerate while a later step appends — the classic
"collection was modified" race, and one this design cannot catch at compile time. `ImmutableArray`
makes `Append` return a new array and assign it, so a captured value is a stable snapshot and the
live value is always consistent. The cost is an array copy per append, which is irrelevant next to
a provider round-trip.

`ReplaceMessages` exists for the fork case and assigns a fresh array from the supplied sequence. It
is deliberately on the mutable run only: a fork is a step.

### Features live on the run, not in a DI scope

A tool needs per-run state that a hook also needs: the fork's restored history, the budget's
running total, the recorder's call list. A DI scope would work for services, but tools are built per
run and their constructors do not take the run; the invoker would have to thread a scope through
`AIFunctionFactory.Create` closures anyway. Putting a typed dictionary on the run means the tool's
closure over the run is the whole wiring: no ambient accessor, no service-locator call at tool
invocation, no lifetime question about which scope a tool sees.

The collection is keyed by exact `Type`, so registering under an interface is a deliberate choice
(`Set<ISessionForkFeature>` is found by `Get<ISessionForkFeature>`, not by the concrete type). That
is the price of not having a generic-type-map abstraction; it is written down on the class.

The loop never reads features. That keeps the loop free of application concepts, and it means a new
feature needs no change to the loop or its tests.

`FeatureCollection` is not thread-safe, and does not need to be while tools run serially: set-up
happens before the run, reads happen in hook bodies and tool calls, writes happen in steps — all
sequential. If tool execution becomes concurrent, the contract must be tightened (see below).

### Steering never forces another turn

`SteeringQueue` queues `ChatMessage`s from a concurrent source (the Discord gateway) and a steering
hook drains them at the start of a turn. The important decision is what the loop does *not* do:
messages that arrive while the model is answering, or after it answered without tool calls, do not
set `ContinueRequested`. A busy channel must not make the bot re-prompt the model in a loop just
because people are talking. Steering therefore only reaches a request that was already going to
happen — which is why the test drains in `OnRequest` and checks that a late message stays queued
for the next invocation.

`RequestContinue` is the explicit escape hatch for a hook that genuinely wants another turn. It is
cleared once a request is built (so input appended during `OnRequest` is part of that request, not
a reason to make another), which also prevents a hook that always calls it from spinning without
bound. The hard turn limit is the final backstop.

### The hard turn limit is a backstop, not a policy

`HardTurnLimit = 200` exists so that a composition that forgets or misconfigures its budget hook
cannot loop forever. It is checked at the top of the iteration, before the turn increments. Setting
it to the configured budget would encode policy in the loop and make the budget hook redundant;
setting it lower would silently cap well-behaved runs. At 200 it only catches the pathological case.

### Tools are serial today

`ExecuteBatchAsync` awaits each call in order, matching `FunctionInvokingChatClient`'s default
(`AllowConcurrentInvocation` is false: "By default, such function calls are processed serially").
Serial execution is also what the hook contract and `FeatureCollection` assume: hook bodies and
steps never run concurrently, and a feature slot has at most one writer per turn. Tools that share
a sandbox or a Discord upload budget also behave predictably when serialised.

The user wants concurrency as a future possibility: a turn that emits three `UploadFile` calls pays
the sum of their uploads instead of the maximum. That is recorded below as an open question, not
implemented here.

## Open Questions

- **Concurrent tool execution.** Should a batch run concurrently, and if so with what opt-in?

  Shape if taken: add an `ExecutionMode` to `AgentTool` (`Serial` default, `Parallel` opt-in; pi's
  agent core has the same flag and defaults to parallel). The loop still emits every
  `OnToolCallStarting` body and step for the whole batch, in call order, before the fan-out; it then
  runs the calls concurrently (bounded, presumably) and emits every `OnToolCallCompleted` body and
  step after all calls in the batch settle, ordered by call. Per-call hook points must not be
  emitted from inside the concurrent tasks.

  Consequences to settle before implementing: a `Parallel` tool that writes a feature must confine
  the write to the ordered hook steps or be the only writer of that slot in the turn; tools sharing
  the sandbox must tolerate concurrent commands; cancellation and tool failure reporting must still
  produce one ordered tool message; and the activity renderer's ordering assumptions need a look.
  The requirement "Hook Ordering Under Concurrent Tool Execution" in the spec makes the invariant
  explicit so a later change cannot quietly emit hooks concurrently.

- **Turn limit backstop and budget hook overlap.** Once the budget hook lands, `HardTurnLimit`
  should stay far above any configured budget. If a deployment ever configures `MaxTurns >= 200`,
  the backstop would fire first and the budget's own notice would never be seen. No action now;
  noted so the wiring task checks it.

## Risks / Trade-offs

- [A hook body blocks on another hook's step] → deadlock. Documented on `IAgentLoopHooks`; no
  runtime detection, because detection would need timing or thread checks. Review rule: bodies do
  I/O, steps await it.
- [A singleton hook keeps per-run state in fields] → state shared across concurrent runs. The
  interface says a hook that keeps state must itself be per-run (scoped/transient, or stored on the
  run as a feature). The loop cannot enforce this.
- [`FeatureCollection` keyed by exact type] → a feature registered under an interface is invisible
  under the concrete type. Documented on the class; registration and lookup must agree.
- [Serial tools make multi-upload turns slow] → accepted today; recorded as the concurrency open
  question.
- [A hook failure aborts the run even after all steps applied] → the run's state is consistent but
  the answer is lost. This is deliberate: a hook that throws is a bug, and the exception carries
  every failure rather than hiding them. If a hook must be best-effort, it should catch its own
  exception.
- [Tool results are strings, so a typed result must render its own model text] → the loop uses
  `IToolResult.Text`; a tool returning a rich object gets `ToString()`. App tools already return
  `IToolResult` where it matters.

## Migration Plan

No production wiring changes in this change; `AgentLoopRunner` already compiles and is covered by
`AgentLoopTests`. Adoption happens in the wiring task: `ChatAssistant`/`AiAgentFactory` create an
`AgentRun`, build tools that close over it, and pass the app hooks. `TurnTrackerChatClient`,
`IterationHeadroom` and `UseProvidedChatClientAsIs` are deleted at that point, and the fork and
steering specs are rewritten against this loop. Rollback of this change is a documentation revert.
