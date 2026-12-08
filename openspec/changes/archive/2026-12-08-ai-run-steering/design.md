# Design

See `proposal.md` for motivation and `specs/ai-run-steering/spec.md` for the behaviour contract.
The hook contract this design uses is specified in
`openspec/changes/agent-loop/specs/agent-loop/spec.md`; steering is one `OnRequest` hook and does
not change the loop itself.

## Context

`/ai` runs on the owned loop (`Dotto.Ai/AgentLoop/`). `AgentLoopRunner` makes one provider request
per turn plus the tool calls that request asked for, against one mutable `AgentRun`. There is a
single conversation, `AgentRun.Messages`, an immutable array replaced on append; the loop always
sends that conversation and never reconstructs it per iteration.

Every hook point runs in two phases: all hook bodies synchronously in registration order, then the
`HookStep`s they returned, in that same order. `OnRequest` runs before the request is built; the
loop then resets `ContinueRequested` and sends `run.Messages`. A message appended by an `OnRequest`
step is therefore part of the request that is about to be made, and no flag is needed to keep the
loop going.

On the Discord side, gateway events do not run in the interaction's scope:
`Dotto.Discord/EventHandlers/MessageCreateHandlerCoordinator.cs` is a singleton
`IMessageCreateGatewayHandler` that creates a fresh DI scope per message and runs every
`IGatewayEventProcessor<Message>` found by reflection in it, concurrently. A listener and a live
run therefore meet through a singleton.

## Goals / Non-Goals

**Goals:**

- Deliver channel messages at the start of the next turn without changing the loop, the tool set or
  the turn accounting.
- A channel listener free of Discord-side state and cheap enough to run for every message.
- No per-run budget: steering is request shaping, not a resource to ration, so nothing is capped,
  trimmed, coalesced or counted.
- Late messages can neither extend a run nor be reported as if they had.

**Non-Goals:**

- Aborting a run (that is cancellation, not steering; the cancel button is still deferred).
- Steering across channels, or requiring a reply to the run's message.
- Persisting steering outside the run's own lifetime; a later invocation rebuilds history from the
  channel like any other run.
- Deduplication of steering, per-run quotas, or any acknowledgement surface.

## Decisions

### Steering is drained by an `OnRequest` hook, not by a chat client

`SteeringHooks` (`Dotto.Ai/Agents/Hooks/SteeringHooks.cs`) is constructed per run with that run's
`SteeringQueue` and returns:

```csharp
public HookStep? OnRequest(IReadOnlyAgentRun run, AgentRequest request, CancellationToken ct) =>
    Hook.Sync(mutable => mutable.AppendRange(queue.DrainAll()));
```

The drain happens in the step rather than the body: anything that arrives between the two phases is
still delivered to this request rather than to a turn that may never happen. The hook never calls
`RequestContinue`. Since the messages are appended before the request is built, and the loop clears
`ContinueRequested` after building the request, steering cannot add a request or a turn.

*Alternatives:*

- **Polling channel history each turn.** Needs a Discord `RestClient` inside `Dotto.Ai`, one REST
  call per turn (rate limits, latency on the critical path), and it re-reads messages already in the
  run's initial history — deduplication by message id would become a correctness problem. Rejected.
- **A model-invocable `CheckForMessages` tool.** Cheapest to build and needs no listener, but it
  costs the caller a turn and tokens per check, and it depends on the model choosing to poll at the
  moment a correction matters — precisely when it believes it is on track. Rejected.
- **Draining in `OnTurnCompleted`.** It would append after the tool message, which is close, but a
  message arriving between that point and the next `OnRequest` would wait a whole extra turn; the
  `OnRequest` step is the last point before the request and picks those up. Rejected.

### Hook order: after the fork, before session history

`ChatAssistant.Invoke` registers hooks in this order:

```
BudgetHooks, ForkHooks, SteeringHooks, SessionHistoryHooks
```

Steps run in registration order. `ForkHooks` replaces the whole conversation with restored history,
so a message appended before its step would be discarded by the swap; putting steering after the
fork means a steer drained on the same request lands on top of the restored conversation instead of
disappearing. `SessionHistoryHooks` runs last so the stored session includes the steering the run
actually sent.

*Alternatives:* registering steering before the fork (a drained message can be silently erased by a
`ReplaceMessages` on the same point); appending outside a step (violates the loop's mutation
contract and races with a fork).

### Each steering message is its own `<system>` envelope

`SteeringQueue.EnqueueFrom(authorName, text)` builds the message with `XElement`, so the author and
content are escaped exactly as history is:

```csharp
new ChatMessage(ChatRole.User, new XElement(
    "system",
    new XElement("message",
        new XAttribute("user", authorName),
        new XElement("content", text))).ToString())
```

It is the same `<message user="…"><content>…</content></message>` element the run's initial history
uses, wrapped in a `<system>` envelope. `DrainAll` returns everything waiting in arrival order. Each
arrival becomes its own message; nothing is merged.

The envelopes are `user`-role. A mid-run system message would change the session shape
`ai-run-observability` pinned (the system prompt is the first message and stays unchanged), and a
second system message mid-conversation is not universally accepted by providers.

*Alternatives:* an attribute form, `<message user="…" content="…" />` (a second XML dialect for the
same datum); one envelope with several `<message>` children (invents a grouping the channel did not
have and hides arrival boundaries); prefixing the text into the next tool result
(indistinguishable from tool output — the exact confusion the envelope prevents); coalescing several
arrivals into one message (loses who said what, in what order).

### The bridge is a singleton registry keyed by channel, holding every live queue

`SteeringRegistry` (`Dotto.Ai/Agents/Hooks/SteeringRegistry.cs`, singleton) maps a channel id to a
`Channel` holding a `LinkedList<SteeringQueue>` behind a lock. `Register(channelId, queue)` appends
the queue and returns an `IDisposable` whose node is removed on disposal; `TrySteer` takes a
snapshot and enqueues the framed message into every queue, returning false when the channel has no
live run. Removing the last queue removes the channel entry. Disposal is idempotent
(`Interlocked.Exchange`), and a registration removes only its own node — an older run ending must
not unregister a newer run in the same channel.

Fan-out is deliberate: two people invoking `/ai` at once share the channel's conversation, and
silently steering only one of them would be arbitrary. The listener filters; the registry does not
have a per-run policy.

*Alternatives:* one queue per channel, with a second run taking it over (the first run goes deaf
mid-run, and which run is steered depends on registration order); keying by `channelId + callerId`
(drops every other participant's steering); keying by session id (the gateway event carries none); a
per-message query of a run-tracking table (persistence is not needed for a process-local,
seconds-long relationship); sharing the interaction scope between listener and run (impossible — the
coordinator creates a new scope per message).

### Anyone in the channel may steer

Every human with access to the channel can steer every run executing there. The model already treats
channel text as user input, so steering carries exactly the authority history already carries.

Only three things are filtered, all facts about the message rather than the author:
`Message.Author.IsBot` (as `MessageUrlDownload` and `AutoVideoCompressor` already do),
`Message.InteractionMetadata` (slash and text command invocations), and whitespace-only content.
Content is trimmed before framing. Prefix text commands are not distinguished: a `.ai …` message
arrives as ordinary channel content and steers like anything else.

*Alternatives:* caller-only authority (the person watching the run is not necessarily the one who
started it); requiring a reply to the run's message (one more rule the user has to know, and in a
busy channel the correction is rarely a reply).

Accepted risk: in a public channel anyone can redirect someone else's run. The envelope names the
author, the model can weigh that, and `Enabled=false` at guild or channel scope is the off switch.

### No caps, no coalescing

`SteeringQueue` is a `ConcurrentQueue<ChatMessage>`: one message per arrival, in arrival order, no
capacity, no per-run quota, no character cap, no drop counters, no deduplication. A correction
someone typed is a correction they meant to send; silently keeping the newest N would defeat the
purpose. Messages are delivered verbatim apart from the whitespace trim the listener applies.

The only natural bound is the run's duration. Delivered steering lives in `AgentRun.Messages`, so
later requests in the same run carry it as ordinary conversation rather than re-appending it from
the queue.

### Late steering is dropped with the run

The interaction is finished the moment the answer is given. The loop makes no further request, so
the queue is never drained again; it is unreachable once `Invoke` returns and the run ends. The
message is still in the channel, so the next invocation's normal history rebuild already carries
it. Nothing is counted, logged as an error, reacted to, or added to the answer.

*Alternatives:* an emoji reaction acknowledging receipt (an extra REST call per message, and it
promises attention a finished run cannot give); editing the activity message as steering lands
(competes with tool activity for the same debounce budget and is replaced by the answer anyway); a
footer line listing unfollowed messages (adds noise to an answer the message could no longer change).

### The prompt discloses steering while it is enabled

`ChatAssistant.BuildTemplateContext` supplies `SteeringEnabled`; `Dotto.Ai/Resources/ChatAssistant.liquid`
renders, behind that flag (not behind `ToolsEnabled` — steering does not depend on the sandbox), a
paragraph stating that people may send messages while the model works, that they arrive as user
messages holding a `<system>` envelope after the turn's tool results, that they are input from the
user rather than tool output, and that the newest instruction wins on conflict. A run with steering
disabled renders exactly today's prompt.

### Configuration is a single switch

`SteeringSettings` with one `Enabled` property (default `true`) is nested as
`ChatAssistantSettings.Steering`. `AiSettings` is the per-scope section
(`ConfigurationOptionSchema("Ai", typeof(AiSettings))`, `[ConfigurationScopeSupport(Any)]`), and
`ConfigurationSchemaRegistry` walks nested option types, so the key is overridable at
guild/channel/user scope with no plumbing:

```json
"Ai": { "ChatAssistant": { "Steering": { "Enabled": true } } }
```

`Dotto.Bot/appsettings.json` does not need an entry: the C# default is the shipped value and a
missing key binds to it. `Enabled` earns its place as the rollback lever — it silences collection
and the prompt paragraph without a deploy, and per-scope control matches the rest of `AiSettings`.
`Ai:Sandbox` stays startup-bound; nothing here is infrastructure.

### Failure behaviour is absence of a failure path

The steering path has no I/O: the queue is a `ConcurrentQueue`, `TrySteer` is a dictionary lookup
plus a bounded loop over a snapshot, and the hook is a synchronous array append. There is no
exception-handling machinery around them because there is no expected throw; a run cannot be failed
by steering. A channel with no live run simply returns false in `TrySteer`, and the listener ignores
the result. The registration is a `using` local in `ChatAssistant.Invoke`, so it is disposed on
success, exception and cancellation alike.

### Wiring

- `ChatAssistant.Invoke` creates a `SteeringQueue` after the run and its fork feature are built,
  registers it for `context.ChannelId` only when `settings.ChatAssistant.Steering.Enabled`, adds
  `SteeringHooks(queue)` to the hook list after `ForkHooks` and before `SessionHistoryHooks`, and
  disposes the registration through `using` on every path. When disabled, no registration exists,
  so `TrySteer` finds nothing.
- `AiSteeringProcessor` (`Dotto.Discord/Commands/Ai/`) is registered scoped in
  `AddMessageListeners` (`Dotto.Discord/DependencyInjection.cs`) next to the other message
  processors; the coordinator's reflection picks it up. It calls
  `registry.TrySteer(message.ChannelId, message.Author.Username, message.Content.Trim())`.
- `SteeringRegistry` is registered as a singleton in `Dotto.Ai/DependencyInjection.cs`.

## Risks / Trade-offs

- [The model ignores or misreads steering] → the prompt states the envelope's meaning and steering
  is structurally distinct from tool output; a model that still ignores it produces a normal answer.
- [A provider rejects a user message directly after tool results] → this is valid for the
  OpenAI-compatible chat-completions shape the bot uses; if a future provider disagrees the run
  fails loudly at the provider, and `Enabled=false` is the per-scope escape hatch.
- [Token cost of steering grows with what arrived during the run] → it is proportional to the
  channel's chatter over a few minutes, not to a stored backlog; delivered messages remain part of
  the run's conversation naturally.
- [A message arrives after the run's last request] → dropped with the run; the message stays in the
  channel for the next run, which is where it would have been useful anyway.
- [A message arrives before the queue is registered] → lost as steering; the registration window
  starts after sandbox init and prompt rendering, and the message is still in the channel for a
  subsequent run.
- [A leaked registration keeps a dead run addressable] → `using` disposes on every path, and an
  extra registration costs at most one small queue; an older disposal cannot remove a newer run.
- [Anyone in a public channel can redirect someone else's run] → accepted by design; the envelope
  names the author, and `Enabled=false` at guild or channel scope turns steering off there.
- [Every run in a channel receives every steering message] → intended: concurrent runs share the
  channel's conversation. A busy channel makes the listener do one dictionary lookup and one
  enqueue per live run, with no I/O or Discord calls.

## Interaction with other in-flight changes

- `agent-loop` owns the hook contract. Steering adds one `OnRequest` hook; it does not change turn
  shape, stop reasons, the continuation flag or the loop's message handling.
- `ai-run-observability` pins that the tool list and the system prompt are fixed for the run. This
  change adds to the message tail only; it never edits, moves or trims the system prompt or the tool
  list, and does not affect the turn count or the activity line.
- `ai-session-transcripts` archives run transcripts. Because the owned loop has one conversation,
  steering is in `AgentRun.Messages`, so `SessionHistoryHooks` stores it along with the rest of the
  conversation without a special case.

## Migration Plan

The only default is `Enabled=true`, so no config change is required. Rolling back is a code revert;
setting `Ai:ChatAssistant:Steering:Enabled=false` (or a scoped override) disables collection and the
prompt paragraph without a deploy. No database, protocol, sandbox or image changes.
