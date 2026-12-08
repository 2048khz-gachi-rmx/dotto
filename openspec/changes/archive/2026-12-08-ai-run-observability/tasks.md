# Tasks

## 1. Progress model and settings

- [x] 1.1 Add `AgentProgress` (turn count, `ToolCall` records, warnings, transcript trigger) and its
      preview/format helpers to `Dotto.Ai/Agents/Base/`, and verify with unit tests covering
      120/180-character truncation, whitespace collapsing, activity rendering, footer text and
      `ShouldShowTranscript` (`dotnet test Dotto.Tests --filter FullyQualifiedName~AgentProgress`)
- [x] 1.2 Add `MaxTurns` (default 20) and `TranscriptTurns` (unset by default, falling back to
      `MaxTurns`) to `ChatAssistantSettings` with range validation, and verify defaults and validation
      with a unit test on the options object

## 2. Instrumentation

- [x] 2.1 Add `Progress` to `AgentContext`, expose the current context on `ContextAccessor`, and
      pass a progress instance from `AiCommandHandler.Invoke` into `ChatAssistantContext`; verify by
      building the solution and running the existing `AiCommandHandler*` tests unchanged
- [x] 2.2 Record calls and enforce the budget in `BudgetHooks` — `Dotto.Ai/Agents/Hooks/BudgetHooks.cs`: `OnToolCallStarting` records the call (arguments live and as JSON) and refuses it past the limit by setting `AgentToolCall.Refusal`, `OnToolCallCompleted` stores the typed result and prepends the approaching-last-turn warning, `OnTurnCompleted` stops the run with `TurnLimit` after two consecutive refusal-only turns; verified by the turn-budget tests in `Dotto.Tests/UnitTests/Ai/AgentLoopTests.cs`
- [x] 2.2a Count one turn per model request in `BudgetHooks.OnRequest` (`AgentProgress.BeginTurn()`), so a batched response costs one turn, not one per call
- [x] 2.2b Mark `UploadFile` exempt from the turn limit via the `[Tool]` attribute so a file the
      model already produced still reaches the user; verify an exempt tool executes past the limit
      while a normal tool in the same turn is refused
- [x] 2.2c Keep the session shape fixed: never remove tools, empty the tool list or switch
      `ToolMode` as the budget runs out; the owned loop builds one `AgentRequest` per turn from the
      run's fixed registry, so every request carries the same tools and the same system prompt
- [x] 2.2d Bound the loop instead of the framework: `AgentLoopRunner.HardTurnLimit = 200` is the
      backstop, and `MaxTurns` is validated at 100 or less, so the configured budget always stops the
      run first and the tool list is never stripped mid-run; an empty final answer is replaced with
      the out-of-turns notice
- [x] 2.3 Add the turn-limit disclosure to `Dotto.Ai/Resources/ChatAssistant.liquid` and verify with
      a prompt test asserting the rendered system prompt mentions the turn limit and warnings

## 3. Discord rendering

- [x] 3.1 Add the coalescing activity renderer (`AgentProgress.Changed` → at most one edit per
      ~1.3 s, newest calls only, silent on edit failures) taking update delegates so it needs no
      Discord client, and verify with a unit test using fake delegates (several signals render once;
      dispose stops further edits)
- [x] 3.2 Wire the `/ai` slash command: deferred response edited as the run's message, final answer
      replaces it (with attachments), transcript appended per the trigger rules, `verbose` option
      forced transcript, footer always appended, followup fallback if the final edit fails; verify by
      building and by unit tests for the composed message text (transcript trigger + footer + 2000-
      character cap)
- [x] 3.3 Wire the `ai` text command the same way against its reply message, and verify it compiles
      and reuses the shared renderer and text builders

## 4. Integration checks

- [x] 4.1 Run the full suite (`dotnet test Dotto.Tests`) and verify it passes, including the new
      observability tests and the existing prompt/handler tests
- [x] 4.2 Manual: a `/ai` run that calls a missing binary showed the failing command on the activity
      line, the answer carried the transcript and footer, and the run stopped at the turn limit
- [x] 4.3 `Dotto.Ai/FEATURE.md` records the progress/activity line, the turn budget and the transcript
      (`:25` `AgentProgress`, `:13`/`:67` turn budget, `:128-129` `MaxTurns`/`TranscriptTurns`)

## Workflow follow-up

- Archive the change after the project's review requirements are satisfied.
