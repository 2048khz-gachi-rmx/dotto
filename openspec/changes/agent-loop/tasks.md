# Tasks

## 1. Application hooks

- [ ] 1.1 Add a budget hook using the existing `AgentProgress`: `OnToolCallStarting` refuses calls past `MaxTurns` (except tools whose `AgentTool.ExemptFromTurnLimit` is set) with the existing turn-limit notice, keeps the approaching-last-turn warnings prepended to the first call's result per the current thresholds, and has `OnRequest` recount the turn and optionally withholds tools for a forced answer; verify with the existing turn-limit/warning tests ported to the hook
- [ ] 1.2 Add a steering hook that drains `SteeringQueue` in `OnRequest` and appends the messages to the run; the queue is reached through the existing `ContextAccessor`-held context, and the hook SHALL NOT call `RequestContinue`; verify that a message arriving during a tool-using turn reaches the next request while a message arriving after the answer stays queued
- [ ] 1.3 Add a fork hook: the invoker registers a `SessionForkFeature` (restored history, tool list, options) on `AgentRun.Features`; the hook's `OnRequest` step replaces `Messages` and narrows `AgentRequest` once, then clears the feature so a later turn is not forked again; verify with a scripted client that the first request sends the restored history and the second does not re-apply it
- [ ] 1.4 Add a recording/cleanup hook: `OnToolCallStarting`/`OnToolCallCompleted` record calls into `AgentProgress`, `OnRunCompleted` finalises the run record (and still runs on failure/cancellation); verify with the provider-failure test

## 2. Wiring

- [ ] 2.1 Have `ChatAssistant`/`AiAgentFactory` create the `AgentRun` before building tools, filling `Tools`, `Options` and the run's features, then run `AgentLoopRunner` instead of `ChatClientAgent.RunAsync`
- [ ] 2.2 Build tools per run so each closes over that run (feature access without DI lookup), and carry `ToolAttribute.ExemptFromTurnLimit` onto `AgentTool`; retire the `TurnLimitedAIFunction` decorator now that the budget hook owns the limit
- [ ] 2.3 Register the hooks as scoped services in `Dotto.Ai` DI and pass them to the runner in a deliberate order (observers that need pre-mutation state before mutators)
- [ ] 2.4 Delete `TurnTrackerChatClient`, `IterationHeadroom` and `UseProvidedChatClientAsIs`, and their tests, once nothing constructs them; verify by building the solution and confirming `FunctionInvokingChatClient` is no longer in the run path
- [ ] 2.5 Keep cancellation behaviour at the command layer: the partial assistant message stays in the run, and the handler does not present a cancelled run as an answer

## 3. Fork and steering specs

- [ ] 3.1 Rewrite the fork change's spec against this loop: `SessionForkFeature` on the run, `ReplaceMessages` and `AgentRequest` overrides in `OnRequest`, and the invariants from "Conversation and Partial Turns"
- [ ] 3.2 Rewrite the steering change's spec against this loop: `SteeringQueue` drained in `OnRequest`, messages delivered as one batch, no forced turn, and the bound on how often a busy channel can steer
- [ ] 3.3 Cross-link both specs to `specs/agent-loop/spec.md` so the hook point and ordering contract lives in one place

## 4. Concurrency (future, not this change)

- [ ] 4.1 Decide the open question in `design.md` (concurrent tool execution): opt-in per tool, default serial
- [ ] 4.2 If taken: add `ExecutionMode` to `AgentTool`; emit every `OnToolCallStarting` body and step for the whole batch in call order before the fan-out, run the calls concurrently, and emit every `OnToolCallCompleted` body and step after all calls settle, ordered by call — never from inside concurrent tasks
- [ ] 4.3 Audit feature writers for the concurrent case: confined to ordered hook steps, or declared single-writer per slot per turn; audit sandbox and upload tools for concurrent safety
- [ ] 4.4 Verify with a test that tools can overlap (max not sum) while the recorded hook order remains exactly call order, and that a failing concurrent call still yields one ordered tool message

## 5. Verification

- [ ] 5.1 Run `dotnet test Dotto.Tests --filter FullyQualifiedName~AgentLoop` and the full suite, confirming the loop's tests pass unchanged and the deleted client tests are gone
- [ ] 5.2 Exercise one `/ai` run manually: an answer-only run, a multi-tool turn, a failing tool, and a cancellation, confirming the run's stop reason and recorded calls match the spec
- [ ] 5.3 Ask the user to record the loop in `Dotto.Ai/FEATURE.md` (per AGENTS.md) once wired; this change documents the loop but the feature file still describes the framework loop

## Workflow follow-up

- Archive after the wiring and the fork/steering specs land, since this change describes the loop the other two build on.
