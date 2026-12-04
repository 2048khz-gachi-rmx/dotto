# Proposal

## Why

An `/ai` run destroys its own state when it ends. Channel history keeps a 2000-character excerpt,
the tool transcript is capped at 1200 characters and only shown when a run exhausts its budget, and
everything else — full answers, command output, the conversation the model actually saw — is gone.
A later run cannot tell what an earlier session was about, and cannot continue it at all.

Two separate needs follow, and they need different storage: a cheap, model-readable **overview** of
each session, so a later run can discover what happened without re-deriving it, and the **real**
conversation, kept verbatim, so a run can fork into an earlier session and carry on from its
context.

## Status

This change was written against a `DelegatingChatClient` stack. It now runs on the owned agent loop
(`openspec/changes/agent-loop/`), which keeps one mutable message list per run, so the storage and
fork halves hang off `IAgentLoopHooks` instead of wrapping the chat client. What exists today:

- **Implemented**: six-character session ids minted against the store, carried in the answer footer
  and used as the stored-history key; the `SessionHistories` table, `ISessionHistoryStore` and the
  JSON serializer; one history row written when the run ends, including failure and cancellation;
  the `ForkSession` tool, its per-run feature and the `OnRequest` hook that applies the fork; unit
  and integration tests for the store, id minting and fork.
- **Remaining**: the per-run overview files under `.dotto/sessions` — writer, clipping, retention,
  read-only mounts, `ripgrep` in the image, and the prompt paragraph that tells the model the
  directory exists. Forking works today from the footer id alone; browsing sessions does not. Any
  prompt text about sessions or the fork tool is also still missing.

## What Changes

- **Short ids**: six-character base62 session ids, unique per author, minted once per run against
  the history store, returned in `ChatAssistantResponse.SessionId` and rendered in the footer.
- **Full history in PostgreSQL**: one row per run keyed `(authorId, sessionId)` whose `data` is the
  run's message list serialized as JSON — roles, text, tool calls with complete arguments, tool
  results, and whatever reasoning the provider put in the conversation. Written once, in the
  loop's `OnRunCompleted`, so a failed or cancelled run still stores what it had. A row written by
  another run is never overwritten. No garbage collection, ever: the concern is LLM context, not
  disk.
- **`ForkSession(sessionId, explanation?)`**: the model can ask to continue an earlier session. The
  tool only validates and parks the restored conversation in a per-run feature. At the start of the
  next turn, `ForkHooks` replaces the run's messages with (current system prompt + the stored
  conversation, restored verbatim including reasoning + a notice listing what was replaced). The
  current run's system prompt is deliberately kept instead of the forked session's — the one place
  "verbatim restore" is not literal.
- **Overview files (planned, not implemented)**: at run end the bot writes
  `/storage/.dotto/sessions/yyyy-mm-dd-hh.mm.ss-xxxxxx.md` — prompt, complete answer, every tool
  call with clipped arguments and clipped output (visible truncation marker), **no** reasoning, and
  an explicit line saying the full history is not stored there. It is an index for a model, not a
  faithful record.
- **Non-goals**: garbage collection or retention for stored history, a Discord command to list or
  fetch sessions, restoring a session under a different model than it was recorded with (signed
  reasoning is model-bound), storing attachment bytes, mutating a stored session in place, and any
  cross-author access.

## Capabilities

### New Capabilities

- `ai-session-transcripts`: six-character session ids and the footer id (implemented), plus the
  planned per-run overview files — contents, filenames, location, read-only access, retention,
  discovery from the prompt.
- `ai-session-forking`: database persistence of the run's conversation, the `ForkSession` tool, the
  `OnRequest` replacement, restore validity, authorization, and failure containment.

### Modified Capabilities

None. `openspec/specs/` is empty (in-flight changes have not been archived), so this extends the
`ai-sandbox` storage design and the AI assistant's conversation handling rather than amending an
archived requirement.

## Impact

- **Code (`Dotto.Ai`)**:
  - `Agents/Base/SessionIds.cs` (six-character ids, `MintAsync` against the store)
  - `Agents/Base/SessionHistorySerializer.cs` (MEAI JSON round-trip)
  - `Agents/Hooks/SessionHistoryHooks.cs` (`OnRunCompleted` write)
  - `Agents/Hooks/SessionForkFeature.cs`, `Agents/Hooks/ForkHooks.cs` (fork parking and `OnRequest`
    replacement)
  - `Tools/ForkSessionTool.cs` (per-run tool)
  - `Agents/IAiAgentFactory.cs` (`BuildTools(AgentRun, ulong)` adds the fork tool)
  - `Agents/ChatAssistant/ChatAssistant.cs` (id minting, hook order, response id),
    `Agents/ChatAssistant/ChatAssistantResponse.cs` (`SessionId`)
  - `Agents/Base/AgentProgress.cs` (`FormatFooter` id)
  - **planned**: a `Sessions/` overview writer, `Sandbox/Sandbox.cs` (directories and mounts),
    `Settings/SandboxOptions.cs` (budget, per-overview cap), `Resources/ChatAssistant.liquid`,
    `sandbox-image/Dockerfile`.
- **Code (other projects)**: `Dotto.Application/Abstractions/Ai/ISessionHistoryStore.cs` and its
  implementation in `Dotto.Application/Configuration/SessionHistoryStore.cs` (registered scoped in
  `Dotto.Application/DependencyInjection.cs`); `Dotto.Domain/Entities/SessionHistory.cs`;
  `Dotto.Database/Configuration/SessionHistoryConfiguration.cs` and
  `Dotto.Database/Migrations/20261114203220_AddSessionHistories.*`; `DbSet<SessionHistory>` on
  `DottoDbContext`; `Dotto.Discord/Services/AgentRunMessage.cs` (footer `sessionId` parameter) and
  both `Dotto.Discord/Commands/Ai/` modules (pass `response.SessionId`).
- **Configuration**: none yet. The planned overview work adds
  `Ai:Sandbox:SessionStoreBytes` and `SessionOverviewMaxBytes` to `Dotto.Bot/appsettings.json`.
- **Sandbox image**: no change yet; the planned work adds `ripgrep`.
- **Database**: one new table, one migration. No downloader, ffmpeg or Discord API changes.
- **Tests**: `Dotto.Tests/UnitTests/Ai/SessionHistoryTests.cs` (id shape, collision retry,
  store-unreachable fallback, write-on-end, no write without an assistant message),
  `Dotto.Tests/UnitTests/Ai/ForkHooksTests.cs` (tool validation, restore edits, one fork, notice),
  `Dotto.Tests/IntegrationTests/Services/SessionHistoryStoreTests.cs` (row semantics, author
  isolation). Overview tests are still to come.
