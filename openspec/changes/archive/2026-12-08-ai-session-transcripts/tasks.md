# Tasks

The database, fork and overview halves are implemented against the owned agent loop
(`openspec/changes/agent-loop/`).

## 1. Session ids and the footer

- [x] 1.1 Add `Dotto.Ai/Agents/Base/SessionIds.cs`: six characters from `0-9A-Za-z` via
      `RandomNumberGenerator.GetInt32(62)`, `Length = 6`, and `MintAsync(store, authorId, ct)` with
      three attempts against `ISessionHistoryStore.ExistsAsync`; a store that throws or three
      collisions return a fresh unverified id instead of failing the run. Done in
      `Dotto.Ai/Agents/Base/SessionIds.cs`.
- [x] 1.2 Mint the id once per run in `ChatAssistant.Invoke`, store it in
      `ChatAssistantResponse.SessionId`, and pass it from
      `Dotto.Discord/Services/AgentRunMessage.Compose` into `AgentProgress.FormatFooter`; both
      `Dotto.Discord/Commands/Ai/ApplicationCommand.cs` and `TextCommand.cs` pass
      `response.SessionId`. Done; the footer appends ` · <id>` after turns, duration and file count.
- [x] 1.3 Verify id shape, collision retry and the store-unreachable fallback. Done in
      `Dotto.Tests/UnitTests/Ai/SessionHistoryTests.cs` (`SessionIdsTests`).
- [x] 1.4 Carry the id through `AgentRunMessage.Compose` on both the normal and overflow paths. Done:
      the overflow excerpt keeps the footer and `answer.txt` does not duplicate it; the end-to-end
      check remains open under 5.3.

## 2. Stored history

- [x] 2.1 Add `Dotto.Domain/Entities/SessionHistory.cs` (`AuthorId`, `SessionId`, `Data`,
      `CreatedOn`), `DbSet<SessionHistory> SessionHistories` on `DottoDbContext`, and
      `Dotto.Database/Configuration/SessionHistoryConfiguration.cs` (composite key, `varchar(6)`,
      `jsonb`, required fields). Done.
- [x] 2.2 Add the `AddSessionHistories` migration (`Dotto.Database/Migrations/20261114203220_*`);
      it is applied by `MigrateDatabase` at startup. Done.
- [x] 2.3 Add `Dotto.Application/Abstractions/Ai/ISessionHistoryStore.cs` (`ExistsAsync`,
      `LoadAsync`, `SaveAsync`) with its implementation in
      `Dotto.Application/Configuration/SessionHistoryStore.cs`, registered scoped in
      `Dotto.Application/DependencyInjection.cs`. Save is a plain insert; a PostgreSQL unique
      violation replaces the row only when the existing `CreatedOn` matches this run's, and
      otherwise logs and returns false. Done.
- [x] 2.4 Add `Dotto.Ai/Agents/Base/SessionHistorySerializer.cs` over
      `AIJsonUtilities.DefaultOptions`; roles, text, tool calls and function-result text round-trip,
      provider raw representations and additional properties do not. Done.
- [x] 2.5 Add `Dotto.Ai/Agents/Hooks/SessionHistoryHooks.cs`: `OnRunCompleted` writes
      `run.Messages` once when the run contained an assistant message, on success, failure and
      cancellation; write failures are caught and logged. Added last in `ChatAssistant`'s hook list.
      Done.
- [x] 2.6 Verify row semantics and author isolation. Done in
      `Dotto.Tests/IntegrationTests/Services/SessionHistoryStoreTests.cs` (retry replaces, a
      conflicting run is refused, another author's same id is a separate row).
- [x] 2.7 Verify the write is one row per run and is skipped without an assistant message. Done in
      `Dotto.Tests/UnitTests/Ai/SessionHistoryTests.cs` (`SessionHistoryTests`).

## 3. Fork tool, feature and replacement

- [x] 3.1 Add `Dotto.Ai/Agents/Hooks/SessionForkFeature.cs` (concrete class on `AgentRun.Features`:
      `PendingSessionId`, `PendingMessages`, `Explanation`, `AppliedSessionId`, `HasPending`,
      `HasForked`, `MarkApplied`) and set it in `ChatAssistant` before building tools. Done.
- [x] 3.2 Add `Dotto.Ai/Tools/ForkSessionTool.cs`, built per run with
      `AIFunctionFactory.Create(..., Name = "ForkSession", ExcludeResultSchema = true)`; parameter
      validation, `(authorId, sessionId)` load, deserialize before parking, one fork per run,
      description warning that this run's progress is discarded. Done.
- [x] 3.3 Add the fork tool in `IAiAgentFactory.BuildTools(AgentRun run, ulong authorId)` when the
      run has a `SessionForkFeature` and an `ISessionHistoryStore` resolves, so it is present with
      the sandbox disabled. Done.
- [x] 3.4 Add `Dotto.Ai/Agents/Hooks/ForkHooks.cs`: apply at `OnRequest` of the next turn, current
      system prompt first, stored leading system message dropped, trailing tool-request message
      dropped, restored messages verbatim, user-role `<system>` notice last (role + text, stopping
      before the 4000-character budget and marking the cut, `<explanation>` when supplied), then
      `MarkApplied()`. Done.
- [x] 3.5 Order hooks `BudgetHooks`, `ForkHooks`, `SteeringHooks`, `SessionHistoryHooks` in
      `ChatAssistant.Invoke`, so a steering message drained at the fork request survives the swap.
      Done.
- [x] 3.6 Verify accept, unknown id, malformed id, unreadable payload, second fork, trailing
      unanswered call and notice contents. Done in `Dotto.Tests/UnitTests/Ai/ForkHooksTests.cs`.

## 4. Overview files

- [x] 4.1 Renderer: header, `## prompt`, the complete answer, one entry per `AgentProgress` call
      with name, arguments clipped at 800 and output at 2000 with `[truncated]`, warnings, outcome,
      source session, and the line stating the full history is not stored. Done in
      `Dotto.Ai/Agents/Sessions/SessionOverviewRenderer.cs`; reasoning is never passed into the
      record, so nothing can leak it.
- [x] 4.2 Filenames `yyyy-mm-dd-hh.mm.ss-xxxxxx.md` from UTC start time and id. Done in
      `SessionOverviewWriter.FileName`; `SessionOverviewWriterTests` pins
      `2026-11-14-22.30.56-ahs72k.md`.
- [x] 4.3 Create `.dotto` (`0777`) and `.dotto/sessions` (`0755`) in `Sandbox.InitializeAsync` and
      in the writer (`EnsureDirectory`), so the writer does not depend on the sandbox having
      started. (A failure inside `InitializeAsync` happens before an id exists, so it produces no
      overview — that is the "failed before the assistant" case.) Done in
      `Dotto.Ai/Sandbox/Sandbox.cs` and
      `Dotto.Ai/Agents/Sessions/SessionOverviewWriter.cs`; modes pinned by tests.
- [x] 4.4 Atomic write (`temp` + `File.Move`) behind a per-caller semaphore, enforcing
      `SessionOverviewMaxBytes` (byte-accurate) with a marker. Done in `SessionOverviewWriter`.
- [x] 4.5 Retention: `sessions/` only, files matching the name pattern, sorted by name, delete
      oldest until `sum(size + 16 KiB) ≤ SessionStoreBytes`, never the fresh file. Done in
      `SessionOverviewWriter.Prune`; stray files are tested.
- [x] 4.6 `SessionStoreBytes` (1 MiB) and `SessionOverviewMaxBytes` (256 KiB) in `SandboxOptions`
      with `[Range]` validation, set explicitly in `Dotto.Bot/appsettings.json`.
- [x] 4.7 Call the writer from the command handler's `finally`, after `sandbox.DisposeAsync`,
      bounded at five seconds, on success and exception, skipping when the sandbox is disabled,
      logging and swallowing failures. Done in `Dotto.Discord/CommandHandlers/Ai/AiCommandHandler.cs`;
      the record is filled by `ChatAssistant`'s own `finally`, including on cancellation.
- [x] 4.8 Bind `.dotto` rw and `.dotto/sessions` ro (child after parent). Done in
      `Sandbox.EnsureStartedAsync`; asserted in `SandboxContainerParametersTests`.
- [x] 4.9 Store paragraph inside `{% if ToolsEnabled %}`. Done in
      `Dotto.Ai/Resources/ChatAssistant.liquid`; `ChatAssistantPromptTests` checks it appears only
      with tools enabled.
- [x] 4.10 `ripgrep` in `Dotto.Ai/sandbox-image/Dockerfile` (apt list) and mentioned in
      `sandbox-image/README.md`. Building and checking `rg --version` remains a manual step.
- [x] 4.11 `Dotto.Ai/FEATURE.md` now documents session ids, stored history, forking, the overview
      rules and the mount topology, and no longer describes the framework loop.

## 5. Integration verification

- [x] 5.1 Manual: a real answered session, a failing tool and a cancellation were run; one row per
      run, and the cancelled run stored its partial conversation
- [x] 5.2 Manual: forked a real session end to end from its footer id — the next request started with
      the current prompt, held the old conversation and the notice, a new tool call after the fork
      worked, and the new row held the restored history plus the new turn
- [x] 5.3 Manual: the footer id appears once in a normal answer and in an answer that overflowed into
      `answer.txt`
- [x] 5.4 Manual: a fork of a fork restored the chain, with the stored bytes growing as designed (no
      deduplication)
- [x] 5.5 Manual: with `Ai:Sandbox:Enabled=false`, `ForkSession` is offered and works
- [x] 5.6 Manual: a long answer, a paginated overview, name-order pruning, the 16 KiB floor and a
      stray user file in `.dotto/sessions` all behaved as specified

## Workflow follow-up

- Archive: overview files and manual checks are done, and `Dotto.Ai/FEATURE.md` documents session
  ids, stored history, forking, the overview rules and the mount topology (task 4.11).
