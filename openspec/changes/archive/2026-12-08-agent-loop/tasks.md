# Tasks

## 1. Application hooks

- [x] 1.1 Add a budget hook using the existing `AgentProgress`: `OnToolCallStarting` refuses calls past `MaxTurns` (except tools whose `AgentTool.ExemptFromTurnLimit` is set) with the existing turn-limit notice, keeps the approaching-last-turn warnings prepended to the first call's result per the current thresholds, and has `OnRequest` recount the turn (tools are never withheld: withholding them made the model write calls into its answer); verify with the existing turn-limit/warning tests ported to the hook. Done in `Dotto.Ai/Agents/Hooks/BudgetHooks.cs`; two consecutive refusal-only turns stop the run
- [x] 1.2 Add a steering hook that drains `SteeringQueue` in `OnRequest` and appends the messages to the run; the queue is published for the channel by a singleton `SteeringRegistry` (a gateway event runs in its own scope) and fed by `AiSteeringProcessor`; the hook SHALL NOT call `RequestContinue`; verify that a message arriving during a tool-using turn reaches the next request while a message arriving after the answer stays queued
- [x] 1.3 Add a fork hook: the invoker registers a `SessionForkFeature` (restored history and accepted id) on `AgentRun.Features`, and the `ForkSession` tool — built per run — parks it there; the hook's `OnRequest` step replaces `Messages` with the restored history (today's system prompt, a notice listing the replaced messages) and clears the feature; verify with a scripted client that the first request sends the restored history and the second does not re-apply it
- [x] 1.4 Add a recording/cleanup hook: recording lives in the budget hook (`OnToolCallStarting`/`OnToolCallCompleted` into `AgentProgress`, using `AgentToolCall.TypedResult` to keep exit codes); `SessionHistoryHooks.OnRunCompleted` writes the session row (and still runs on failure/cancellation); verify with the provider-failure test

## 2. Wiring

- [x] 2.1 Have `ChatAssistant`/`AiAgentFactory` create the `AgentRun` before building tools, filling `Tools`, `Options` and the run's features, then run `AgentLoopRunner` instead of `ChatClientAgent.RunAsync`
- [x] 2.2 Build tools per run so each closes over that run (feature access without DI lookup), and carry `ToolAttribute.ExemptFromTurnLimit` onto `AgentTool`; retire the `TurnLimitedAIFunction` decorator now that the budget hook owns the limit
- [x] 2.3 Register the hooks as scoped services in `Dotto.Ai` DI and pass them to the runner in a deliberate order (observers that need pre-mutation state before mutators). The hooks are constructed per run by `ChatAssistant` (budget, steering, fork, history), in that order; `SteeringRegistry` is the only singleton
- [x] 2.4 Delete `TurnTrackerChatClient`, `IterationHeadroom` and `UseProvidedChatClientAsIs`, and their tests, once nothing constructs them; verify by building the solution and confirming `FunctionInvokingChatClient` is no longer in the run path
- [x] 2.5 Keep cancellation behaviour at the command layer: the partial assistant message stays in the run, and the handler does not present a cancelled run as an answer

## 3. Fork and steering specs

- [x] 3.1 Fork spec rewritten against this loop in `ai-session-transcripts`: `SessionForkFeature` on the run, the `OnRequest` step that replaces `Messages`, and the invariants from "Conversation and Partial Turns" (`openspec/changes/ai-session-transcripts/specs/ai-session-forking/spec.md`)
- [x] 3.2 Steering spec rewritten against this loop in `ai-run-steering`: `SteeringQueue` drained in the `OnRequest` step, delivered as one batch, never forcing a turn, with the per-scope `Enabled` switch (`openspec/changes/ai-run-steering/specs/ai-run-steering/spec.md`)
- [x] 3.3 Both specs name `specs/agent-loop/spec.md` in their Purpose, so the hook point and ordering contract live in one place

## 4. Concurrency (deferred — not part of this change)

Decision `4.1` (opt-in per tool, default serial) is still open in `design.md`. If taken: add
`ExecutionMode` to `AgentTool`; emit every `OnToolCallStarting` body and step for the whole batch in
call order before the fan-out and every `OnToolCallCompleted` body and step after all calls settle,
ordered by call, never from inside concurrent tasks; audit feature writers for the concurrent case
(confined to ordered hook steps, or single-writer per slot per turn) and sandbox/upload tools for
concurrent safety; verify with a test that tools overlap (max not sum) while the recorded hook order
stays exactly call order and a failing concurrent call still yields one ordered tool message. The
requirements in the spec already describe that contract; nothing above is implemented.

## 0. Session storage and ids

- [x] 0.1 `SessionHistory` entity, EF configuration, `SessionHistories` migration, `ISessionHistoryStore` with a log-and-skip unique-violation write (implementation in `Dotto.Application/Configuration/SessionHistoryStore.cs`, because `Dotto.Database` cannot reference the Application interface)
- [x] 0.2 Six-character base62 ids, minted per run against the store with three attempts and an unverified fallback; shown in the answer footer so a later turn can fork the session
- [x] 0.3 Session overviews under `.dotto/sessions` — implemented in `ai-session-transcripts` (`Dotto.Ai/Agents/Sessions/SessionOverviewWriter.cs`, `SessionOverviewRenderer.cs`, `SessionOverviewDirectory.cs`, and the `/storage/.dotto/sessions/` paragraph in `Dotto.Ai/Resources/ChatAssistant.liquid:33`)

## 5. Verification

- [x] 5.1 Run `dotnet test Dotto.Tests --filter FullyQualifiedName~AgentLoop` and the full suite, confirming the loop's tests pass unchanged and the deleted client tests are gone
- [x] 5.2 Manual: an answer-only run, a multi-tool turn, a failing tool and a cancellation were exercised; the stop reason and recorded calls matched the spec
- [x] 5.3 `Dotto.Ai/FEATURE.md` records the loop (`Dotto.Ai/FEATURE.md:39` names `AgentLoopRunner` instead of the framework's invoker; `:68-71` lists `BudgetHooks`/`ForkHooks`/`SessionHistoryHooks`; `:92` describes the fork step)

## Workflow follow-up

- Archive after the wiring and the fork/steering specs land, since this change describes the loop the other two build on.
