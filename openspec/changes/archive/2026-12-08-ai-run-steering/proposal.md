# Proposal

## Why

An `/ai` run is a conversation with a model that cannot hear the channel it is working for. A run
that picked the wrong repository, or is transcoding the wrong file, keeps going until the turn
budget is gone; the only correction available to the user is to wait for the answer and start over.
The model is already listening through history at the start of a run — there is no reason the
middle of one should be deaf.

## What Changes

- **Per-run queue**: each run owns a `SteeringQueue`; messages arriving in its channel are enqueued
  on it, and the queue belongs to that invocation rather than to the channel.
- **Start of the next turn**: `SteeringHooks.OnRequest` drains the queue and appends the messages to
  the run's conversation before the next request is built. The request was going to be made anyway
  because the model asked for tools, so a steer costs no turn by construction.
- **Framing**: each arrival is delivered as its own user-role message holding a `<system>` envelope
  around the same `<message user="…"><content>…</content></message>` element the run's initial
  history uses, so steering cannot be read as tool output or as part of the original request.
- **Channel fan-out**: a singleton `SteeringRegistry` maps a channel to every run currently in
  flight there. A message reaches every one of those runs, including runs started by someone else.
- **Anyone in the channel may steer**: the caller, another member, whoever is there. Bot messages
  and messages carrying interaction metadata are not steering. No eligibility configuration.
- **No budget**: nothing is capped, coalesced away, deduplicated or counted. Every message that
  arrived since the last drain is delivered in full, in arrival order, after trimming surrounding
  whitespace.
- **Late messages are dropped with the run**: a message arriving after the run's final request stays
  in that run's queue, is discarded when the run ends, and is only seen by a later invocation through
  the normal Discord history rebuild.
- **Disclosure**: the system prompt explains steering while it is enabled.
- **Non-goals**: per-run steering caps or accounting, a hard stop/cancel that aborts a run (a steer is
  advice to the model; the cancel button remains deferred from `ai-run-observability`), steering from
  another channel, requiring a reply to the run's message, and any archive format.

## Capabilities

### New Capabilities

- `ai-run-steering`: how a running `/ai` session accepts new chat messages from its channel — who may
  send them, where they enter the model's context, how they are framed, and when they stop applying.

### Modified Capabilities

None. `openspec/specs/` is currently empty because the in-flight changes that created the `/ai`
capabilities (`ai-sandbox`, `ai-run-observability`) have not been archived, so there is no archived
capability to modify; the requirements below extend that design.

The hook contract this change builds on is specified in
`openspec/changes/agent-loop/specs/agent-loop/spec.md`: steering is one `OnRequest` hook returning a
`HookStep`, and the loop's turn and continuation rules live there.

## Impact

- **`Dotto.Ai`**: `AgentLoop/SteeringQueue.cs`; `Agents/Hooks/SteeringHooks.cs`; the singleton
  `Agents/Hooks/SteeringRegistry.cs`; `ChatAssistant.Invoke` creates and registers the queue, orders
  the hook after `ForkHooks` and before `SessionHistoryHooks`, and disposes the registration on every
  exit path; `ChatAssistantSettings` gains a nested `Steering` block with a single `Enabled` switch;
  `ChatAssistant.liquid` gains the steering paragraph behind `SteeringEnabled`.
- **`Dotto.Discord`**: a scoped `AiSteeringProcessor : IGatewayEventProcessor<Message>` registered in
  `AddMessageListeners`, which forwards a channel message to every run the singleton registry knows.
- Tests: `Dotto.Tests/UnitTests/Ai/AgentLoopTests.cs` pins delivery at the next request and the
  absence of a forced turn; `Dotto.Tests/UnitTests/Ai/SessionHistoryTests.cs` pins registry fan-out,
  registration lifetime and idempotent disposal.
- No changes to the Discord message surface, the sandbox image or API, the database, the downloader,
  or the provider request shape beyond one user message per arrival.
