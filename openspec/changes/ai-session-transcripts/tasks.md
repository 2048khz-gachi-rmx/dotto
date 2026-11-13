# Tasks

## 1. Session ids and overview files

- [ ] 1.1 Add `Dotto.Ai/Sessions/SessionIdGenerator.cs`: six characters from `0-9A-Za-z` via
      `RandomNumberGenerator.GetInt32(62)`, checked against the author's overview directory and
      `ISessionHistoryStore.ExistsAsync`, up to 8 attempts, then a fresh unverified id (never a
      known-taken one, and never a thrown run); key the sandbox IPC directory by
      `<callerId>-<sessionId>` (`Sandbox.PrepareIpcDirectory`; `SandboxIpcSweeper` deletes by age
      and needs no change); verify with
      unit tests for id shape, collision retry, store-unreachable fallback, and two callers with the
      same id getting distinct IPC directories.
- [ ] 1.2 Make `SessionIdGenerator` the first statement of `ChatAssistant.Invoke` (before settings
      resolution) and delete `ChatAssistant.GenerateSessionId`; add `SessionId` to
      `ChatAssistantResponse` and return the same id; verify with the chat-assistant tests that the
      id is available when settings resolution throws and that the response id matches
      `context.SessionId`.
- [ ] 1.3 Add `Dotto.Ai/Sessions/SessionOverviewWriter.cs` rendering the header, `## prompt`, the
      complete `## answer`, one entry per `AgentProgress` call with name, clipped arguments and
      clipped output (`[truncated]` marker at 800/2000 chars), warnings, refusals, outcome, the
      source session when forked (read from the scoped `SessionForkState`), and the line stating the
      full history is not stored there; assert
      no reasoning text appears. First add `ToolCall.Arguments` (complete argument text, captured in
      `TurnLimitedAIFunction`) since `ArgumentPreview` is only 120 chars; verify with unit tests that
      a long argument is stored in full on the call while the preview stays capped, and for a long
      answer plus a command with oversized stdout.
- [ ] 1.4 Name files `yyyy-mm-dd-hh.mm.ss-xxxxxx.md` from the UTC start time and session id; verify
      with a test that `2026-11-14 22:30:56Z` + `ahs72k` yields `2026-11-14-22.30.56-ahs72k.md`.
- [ ] 1.5 Create `.dotto` (`0777`, so the non-root sandbox user can keep notes there) and
      `.dotto/sessions` (`0755`) in `Sandbox.InitializeAsync` and, idempotently, in the writer, so an
      overview is produced when initialization failed; verify with a test that both directories and
      modes exist, and that the writer succeeds with the sandbox never started.
- [ ] 1.6 Write atomically (`temp` + `File.Move`) behind a per-caller semaphore; enforce
      `Ai:Sandbox:SessionOverviewMaxBytes` with a truncation marker; verify with a test that a
      concurrent reader never sees a partial file and an oversized overview stays under the cap.
- [ ] 1.7 Implement retention in the writer: enumerate `sessions/` only, keep only files matching
      `^\d{4}-\d{2}-\d{2}-\d{2}\.\d{2}\.\d{2}-[0-9A-Za-z]{6}\.md$`, sort by name, delete oldest
      until `sum(size + 16 KiB) ≤ SessionStoreBytes`, never the fresh file; verify with tests for many
      small overviews, one oversized overview, filename order matching age, and a stray user file
      surviving.
- [ ] 1.8 Add `SessionStoreBytes` (1 MiB) and `SessionOverviewMaxBytes` (256 KiB) to
      `SandboxOptions` with validation and set them in `Dotto.Bot/appsettings.json`; verify options
      validation rejects non-positive values.
- [ ] 1.9 Call the writer from `AiCommandHandler.Invoke` in a `finally` after
      `sandbox.DisposeAsync()`, with `CancellationToken.None` and a bounded timeout, on success and
      exception, skipping when `Ai:Sandbox:Enabled` is false; verify with integration tests for the
      answered and throwing paths, and for an unwritable storage directory (logged, answer intact).
- [ ] 1.10 Update `Dotto.Ai/FEATURE.md` (new `Sessions/` folder, id generation, overview rules) and
      re-read the section against the code.

## 2. Model-facing discovery and read-only access

- [ ] 2.1 Add the two binds in `Sandbox.EnsureStartedAsync` (`.dotto` rw, `.dotto/sessions` ro, child
      after parent); verify with the container-parameter tests that both are present and the child
      carries `:ro`.
- [ ] 2.2 Add the store paragraph inside `{% if ToolsEnabled %}` in
      `Dotto.Ai/Resources/ChatAssistant.liquid` next to the `/storage/` notes: location, filename
      scheme, abbreviated contents with the full conversation elsewhere, pruning, footer id; verify
      with the prompt tests that it renders with tools enabled and is absent when disabled.
- [ ] 2.3 Add `ripgrep` to `Dotto.Ai/sandbox-image/Dockerfile` and mention it in the prompt and
      `sandbox-image/README.md`; verify by building the image and running `rg --version` inside it.
- [ ] 2.4 Append the six-character id to the footer in `AgentProgress.FormatFooter` and pass it from
      `AgentRunMessage.Compose` and both command paths (seven existing footer test call sites —
      `AgentRunMessageTests.cs:41,154,178,197,232` and `AgentProgressTests.cs:156-157` — must be
      updated); verify with `AgentRunMessageTests` that the id appears exactly once, also
      when the answer overflows into `answer.txt` and the message still fits the channel limit.
- [ ] 2.5 Verify the read-only guarantee end to end under `runsc`: appending to an overview and
      `rm -rf` of the store both fail, while a new file in `.dotto` succeeds.
- [ ] 2.6 Update `Dotto.Ai/FEATURE.md` (mount topology, prompt paragraph, footer id) and
      `sandbox-image/README.md`; re-read against the code.

## 3. Full history persistence (forking capability)

- [ ] 3.1 Add `Dotto.Domain/Entities/SessionHistory.cs` (`AuthorId`, `SessionId`, `Data`,
      `CreatedOn`, `UpdatedOn`), `DbSet<SessionHistory> SessionHistories { get; init; }` on
      `Dotto.Database/DottoDbContext.cs` (next to `ChannelFlags`/`DownloadedMedia`), and
      `Dotto.Database/Configuration/SessionHistoryConfiguration.cs` (composite key, `varchar(6)`,
      `jsonb`, required fields); verify the model builds and the snapshot shows the key.
- [ ] 3.2 Add the `AddSessionHistories` migration in `Dotto.Database/Migrations/` (generated from
      `Dotto.Database`, per its README) — **the migration belongs with this forking group**, not with
      the overview work; verify `dotnet ef migrations script` contains the table and the composite
      key, and that the test fixture migrates cleanly.
- [ ] 3.3 Add `Dotto.Application/Abstractions/Ai/ISessionHistoryStore.cs` (`GetAsync`,
      `ExistsAsync`, `UpsertAsync`) and `Dotto.Application/InternalServices/Ai/SessionHistoryStore.cs`
      using `DottoDbContext` + `IDateTimeProvider`, registered scoped in `AddApplication`; verify with
      `TestDatabaseFixtureBase` tests that a retried write for the same run replaces its row while a
      row from a different run (different `createdOn`) is left untouched, that
      another author's row is invisible, and that `ExistsAsync` is keyed by both columns.
- [ ] 3.4 Add `Dotto.Ai/Sessions/SessionHistoryDocument.cs` with the versioned JSON shape
      (`role`, `text`, `toolCalls[{callId,name,arguments}]`, `reasoning`, `callId`) and its
      serializer; verify a round-trip preserves a long argument string byte-for-byte and a null
      reasoning stays null.
- [ ] 3.5 Add `Dotto.Ai/Sessions/SessionHistoryRecorder.cs` (scoped) and
      `Dotto.Ai/Sessions/SessionHistoryChatClient.cs` (delegating client, both sync and streaming
      overloads), inserted innermost in `AiAgentFactory.BuildAgent`'s stack — inside
      `TurnTrackerChatClient`, below `ai-run-steering`'s client, so it records the exact outgoing
      list — and extend that static method's signature with explicit parameters (it takes no
      `IServiceProvider`); verify with a fake provider that the recorded list is the
      framework-accumulated list (system prompt, tool call, tool result) and not
      `ChatAssistantContext.Messages`, that the final assistant message is included, and that a
      substituted fork prefix and appended steering messages are both present.
- [ ] 3.6 Write from `ChatAssistant.Invoke`'s `finally` (session id, caller id, run start time): a
      retried write whose stored `createdOn` matches the run replaces its own row, a collision with a
      different `createdOn` is skipped and logged; log-and-swallow other failures, and store
      even when the sandbox is disabled (history is DB-only); verify with tests that a successful run
      stores one row, a run that throws after one request stores what was observed, a store exception
      does not change the answer, and a simulated id conflict leaves the existing row intact.
- [ ] 3.7 Update `Dotto.Ai/FEATURE.md` (recorder and client placement in the client stack, write
      timing, no-GC decision) and `Dotto.Database/README.md` if it lists tables; re-read against the
      code.

## 4. `ForkSession` tool and context replacement

- [ ] 4.1 Add `Dotto.Ai/Sessions/SessionForkState.cs` (scoped: pending request with prepared
      messages and the accepted session id for the overview header, applied prefix, fork call id)
      and register it scoped.
- [ ] 4.2 Add `Dotto.Ai/Tools/ForkSessionTools.cs` with
      `[Tool(ToolAttribute.ToolTypeFlag.UserAssistant, sandboxBacked: false)]` — the tool is DB-only
      and must survive a disabled sandbox — and a `[Description(...)]` whose text states that an
      accepted fork discards the current context and this run's progress; parameters `sessionId` and
      optional `explanation`;
      validate against `ContextAccessor.Current` (non-empty id, one fork per run, row exists);
      the running session needs no exclusion, since its row is written when the run ends;
      load and convert the row at tool time and store the prepared list in `SessionForkState`; throw
      `ToolFailureException` on every failure; add the class to `ToolClasses` in
      `IAiAgentFactory.cs` and register it scoped; verify with unit tests for accept, unknown id
      (including the running session's own id), second fork, and store failure (context unchanged in
      each failing case).
- [ ] 4.3 Implement substitution in `SessionHistoryChatClient`: on the first request after a pending
      fork send `current system message + prepared history + notice` and cache it; on later requests
      send the cached prefix plus everything after the `ForkSession` tool result (anchored by call
      id), logging and sending the prefix alone if the anchor is gone; verify with a request-recording
      fake client that the first post-fork request has the expected shape, that the second still uses
      it, that a post-fork tool call/result and a steering message both survive, that steering
      delivered before the fork appears exactly once inside the notice, and that a second fork's tool
      result never appears.
- [ ] 4.4 Add `Dotto.Ai/Sessions/HistoryXml.cs` (`Message`/`Simple` builders) and make
      `AiCommandHandler.BuildSimpleHistoryElement` delegate to it; render the notice as the
      `<system>` block with optional explanation and the current invocation's messages (excluding the
      fork exchange) as text, clipping arguments/results, no reasoning; verify with a golden test for
      the with-explanation and without-explanation forms and that XML content is escaped.
- [ ] 4.5 Implement verbatim restore: replace only the stored leading system message with the
      current run's prompt, drop a trailing assistant message whose calls have no results, and keep
      everything else byte-for-byte (reasoning, roles, call ids, block types); fail the whole fork on
      unparseable data or an empty result; verify with tests for a reasoning block, an unknown block
      type surviving, a trailing unanswered call, and a corrupt JSON row.
- [ ] 4.6 Verify the current system prompt wins: a stored history beginning with its own system
      message yields exactly one leading system message — the current run's — and the forked session's
      old tool prompt is absent; verify with a request-recording test using two different prompts.
- [ ] 4.7 Verify turn accounting is unaffected: a fork followed by three requests reports only those
      turns in the footer and the stored history; test with `AgentProgress` and `FormatFooter`.
- [ ] 4.8 Update `Dotto.Ai/FEATURE.md` (fork tool, replacement, replay rules, system-prompt
      deviation); re-read against the code.

## 5. Integration verification

- [ ] 5.1 Run a real session that overflows the channel limit and one that exhausts the turn budget:
      confirm each overview holds the full answer, clipped output renders when paged with `sed`, and
      the footer id resolves to the file.
- [ ] 5.2 Fork a real session end to end: confirm the new request's context begins with the current
      prompt, holds the old conversation, and that a new tool call after the fork keeps working;
      confirm the new row contains old + new, and the old row/overview are untouched.
- [ ] 5.3 Fork a fork and confirm the chain works and the stored bytes grow as designed (no
      deduplication), and that deleting the source row makes only that fork fail while its overview
      remains readable.
- [ ] 5.4 Fill a scratch caller's store past its budget and confirm name-order pruning keeps the newest,
      respects the 16 KiB floor, and leaves user files and non-matching names alone.

## Workflow follow-up

- Archive the change once review is complete.
- Prompt the user to record the final mechanics in `Dotto.Ai/FEATURE.md` if they change during
  implementation.
