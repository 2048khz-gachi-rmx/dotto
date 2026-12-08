## Why

`/ai` runs inside `Microsoft.Extensions.AI`'s `FunctionInvokingChatClient`, wrapped in a set of
`DelegatingChatClient`s. Two planned features need control the framework does not offer:
replacing the conversation mid-run (starting a run from a forked, stored session) and injecting
channel messages into a run already in flight (steering). `FunctionInvokingChatClient` rebuilds its
history every iteration and has no extension point between a response and the next request, so
those features were being written as client stacks — each one layering another wrapper that had to
reconstruct state the framework owned.

A spike replaced the framework's loop with an owned one in `Dotto.Ai/AgentLoop/`. The loop is now
the source of truth for turn shape and stop conditions, and the fork/steering work can be written
against it directly. This change specifies the loop as it exists on this branch; it does not
introduce it.

## What Changes

- **Owned loop**: `AgentLoopRunner` runs turns itself — one provider request plus the tool calls
  that request asked for, repeated until a stop condition — against one mutable `AgentRun`.
- **Two-phase hooks**: `IAgentLoopHooks` has six synchronous methods returning a `HookStep?`. At a
  point every hook body runs first, then the returned steps run in the same order. Bodies receive
  `IReadOnlyAgentRun`; steps mutate the run.
- **Per-request overrides**: `AgentRequest` carries the tools and options for one request only, so
  a spent budget can withhold tools for one forced answer without editing the run's registry.
- **Feature channel**: `AgentRun.Features` is a typed per-run slot collection shared by hooks and by
  tools that close over the run. The loop never inspects it.
- **Helpers beside the loop, not in it**: `SteeringQueue` queues messages for a steering hook to
  drain; `HardTurnLimit` is a backstop, not the turn policy.
- **Non-goals**: this change does not wire the loop into `AiAgentFactory`/`ChatAssistant`, does not
  implement the budget, steering or fork hooks, and does not make tool execution concurrent. It
  documents the loop and records the concurrency question the hook contract leaves open.

## Capabilities

### New Capabilities

- `agent-loop`: the contract of the owned agent loop — turn shape, the two-phase hook contract and
  its points, stop reasons and their precedence, tool execution and failure reporting, the feature
  channel, and hook failure aggregation.

### Modified Capabilities

None.

## Impact

- `Dotto.Ai`: `AgentLoop/` (`AgentLoopRunner`, `AgentRun`, `IReadOnlyAgentRun`, `HookStep`,
  `IAgentLoopHooks`, `AgentRequest`, `AgentTool`, `AgentToolCall`, `AgentStopReason`,
  `FeatureCollection`, `AgentLoopHookException`, `SteeringQueue`). No production code changes.
- `Dotto.Discord`: no change now; once wired, the `/ai` handler will run against this loop.
- Tests: `Dotto.Tests/UnitTests/Ai/AgentLoopTests.cs` pins the behaviour described here.
- No database, sandbox, downloader or configuration changes.
