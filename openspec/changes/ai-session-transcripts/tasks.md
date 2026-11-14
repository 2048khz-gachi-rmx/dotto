# Tasks

The database and fork half is implemented against the owned agent loop
(`openspec/changes/agent-loop/`); the overview-file half is not. `agent-loop` task 0.3 tracks the
same remaining work and should close with it.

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
      dropped, restored messages verbatim, user-role `<system>` notice last (role + text, 4000-char
      budget, `<explanation>` when supplied), then `MarkApplied()`. Done.
- [x] 3.5 Order hooks `BudgetHooks`, `ForkHooks`, `SteeringHooks`, `SessionHistoryHooks` in
      `ChatAssistant.Invoke`, so a steering message drained at the fork request survives the swap.
      Done.
- [x] 3.6 Verify accept, unknown id, malformed id, unreadable payload, second fork, trailing
      unanswered call and notice contents. Done in `Dotto.Tests/UnitTests/Ai/ForkHooksTests.cs`.

## 4. Overview files (remaining half)

- [ ] 4.1 Add a session overview renderer: header, `## prompt`, the complete answer, one entry per
      `AgentProgress` call with name, clipped arguments (800 chars) and clipped output (2000 chars)
      with a `[truncated]` marker, warnings, outcome, source session from
      `SessionForkFeature.AppliedSessionId`, and the line stating the full history is not stored.
      Assert no reasoning text appears.
- [ ] 4.2 Name files `yyyy-mm-dd-hh.mm.ss-xxxxxx.md` from the run's UTC start time and session id;
      verify `2026-11-14 22:30:56Z` + `ahs72k` yields `2026-11-14-22.30.56-ahs72k.md`.
- [ ] 4.3 Create `.dotto` (`0777`) and `.dotto/sessions` (`0755`) in `Sandbox.InitializeAsync` and,
      idempotently, in the writer, so an overview is produced when initialization failed; verify
      both modes and that the writer succeeds with the sandbox never started.
- [ ] 4.4 Write atomically (`temp` + `File.Move`) behind a per-caller semaphore and enforce
      `Ai:Sandbox:SessionOverviewMaxBytes` with a truncation marker.
- [ ] 4.5 Implement retention: enumerate `sessions/` only, keep files matching
      `^\d{4}-\d{2}-\d{2}-\d{2}\.\d{2}\.\d{2}-[0-9A-Za-z]{6}\.md$`, sort by name, delete oldest
      until `sum(size + 16 KiB) ≤ SessionStoreBytes`, never the fresh file.
- [ ] 4.6 Add `SessionStoreBytes` (1 MiB) and `SessionOverviewMaxBytes` (256 KiB) to
      `SandboxOptions` with validation and set them in `Dotto.Bot/appsettings.json`.
- [ ] 4.7 Call the writer from the command handler's `finally` (both `/ai` paths), after
      `sandbox.DisposeAsync()`, with `CancellationToken.None` and a bounded timeout, on success and
      exception, skipping when the sandbox is disabled; log and swallow every failure.
- [ ] 4.8 Add the two bind mounts in `Sandbox.EnsureStartedAsync` (`.dotto` rw, `.dotto/sessions`
      ro, child after parent) and verify both under the container-parameter tests.
- [ ] 4.9 Add the store paragraph inside `{% if ToolsEnabled %}` in
      `Dotto.Ai/Resources/ChatAssistant.liquid` (location, filename scheme, abbreviated contents,
      pruning, footer id) and verify it renders only with tools enabled.
- [ ] 4.10 Add `ripgrep` to `Dotto.Ai/sandbox-image/Dockerfile`, mention it in
      `sandbox-image/README.md`, and verify `rg --version` in the built image.
- [ ] 4.11 Update `Dotto.Ai/FEATURE.md` with the overview rules and mount topology once implemented.

## 5. Integration verification

- [ ] 5.1 Run a real answered session, a failing tool and a cancellation; confirm one row per run
      and that a cancelled run stores its partial conversation.
- [ ] 5.2 Fork a real session end to end from its footer id: the next request starts with the
      current prompt, holds the old conversation and the notice, a new tool call after the fork
      works, and the new row contains the restored history plus the new turn.
- [ ] 5.3 Confirm the footer id appears once in a normal answer and in an answer that overflows into
      `answer.txt`.
- [ ] 5.4 Fork a fork and confirm the chain restores and the stored bytes grow as designed (no
      deduplication).
- [ ] 5.5 Run with `Ai:Sandbox:Enabled=false` and confirm `ForkSession` is offered and works.
- [ ] 5.6 Once overviews land: confirm a long answer, a paginated overview, name-order pruning, the
      16 KiB floor and that a stray user file survives.

## Workflow follow-up

- Archive the change once the overview files and the manual checks are done.
- Ask the user to record session ids, the history write and the fork mechanics in
  `Dotto.Ai/FEATURE.md` (the file does not mention sessions today).
