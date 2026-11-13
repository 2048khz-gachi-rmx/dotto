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

## What Changes

- **Overview files, not transcripts**: at run end the bot writes
  `/storage/.dotto/sessions/yyyy-mm-dd-hh.mm.ss-xxxxxx.md` — prompt, complete answer, every tool
  call with clipped arguments and clipped output (visible truncation marker), **no** reasoning, and
  an explicit line saying the full history is not stored there. It is an index for a model, not a
  faithful record.
- **Short ids**: six-character base62 session ids, unique per author, in the overview filename, the
  stored-history key, and the run footer.
- **Full history in PostgreSQL**: one row per session keyed `(authorId, sessionId)` whose `data` is
  a verbatim JSON document of the message list the provider was sent — full tool arguments, full
  results, reasoning when the provider supplied it. Written once at the end of the run, replacing
  only its own row; a row from an earlier run is never overwritten. No garbage
  collection, ever: the concern is LLM context, not disk.
- **`ForkSession(sessionId, explanation?)`**: the model can ask to continue an earlier session.
  The tool only records the request; the next model request is replaced with (current system prompt
  + the stored message list, restored verbatim including reasoning + fork notice), and every later
  request re-applies it. The current run's system prompt is deliberately kept instead of the forked
  session's — the one place "wholesale replacement" is not literal.
- **Non-goals**: garbage collection or retention for stored history, a Discord command to list or
  fetch sessions, restoring a session under a different model than it was recorded with (signed
  reasoning is model-bound), storing attachment bytes, mutating a stored session in place, and any
  cross-author access.

## Capabilities

### New Capabilities

- `ai-session-transcripts`: the per-run overview files — contents, ids and filenames, location,
  read-only access, retention, discovery from the prompt, and the footer id.
- `ai-session-forking`: database persistence of the full provider-visible history, the
  `ForkSession` tool, what replacement delivers to the model, authorization, replay validity, and
  failure containment.

### Modified Capabilities

None. `openspec/specs/` is empty (in-flight changes have not been archived), so this extends the
`ai-sandbox` storage design and the AI assistant's conversation handling rather than amending an
archived requirement.

## Impact

- **Code (`Dotto.Ai`)**: `Agents/ChatAssistant/ChatAssistant.cs` (id first, history upsert, response
  id), `Agents/Base/AgentProgress.cs` (`FormatFooter` id, full tool arguments), `Agents/IAiAgentFactory.cs`
  (history-observing client, fork substitution, new tool class), `Tools/ForkSessionTools.cs`,
  `Tools/TurnLimitedAIFunction.cs` (call id + complete arguments), a new `Sessions/` folder (id
  generator, overview writer, history recorder, delegating client, fork state, JSON document),
  `Resources/ChatAssistant.liquid`, `Sandbox/Sandbox.cs` (mounts, directories, IPC dir keyed by
  caller), `Settings/SandboxOptions.cs` (budget, per-overview cap).
- **Code (other projects)**: `Dotto.Application/Abstractions/Ai/ISessionHistoryStore.cs` and its
  implementation in `Dotto.Application/InternalServices/Ai/`; `Dotto.Domain/Entities/SessionHistory.cs`;
  `Dotto.Database/Configuration/SessionHistoryConfiguration.cs` plus an `AddSessionHistories`
  migration in `Dotto.Database/Migrations/`; `Dotto.Discord/CommandHandlers/Ai/AiCommandHandler.cs`
  (write the overview on success and failure), `Dotto.Discord/Services/AgentRunMessage.cs` (footer).
- **Configuration**: `Ai:Sandbox:SessionStoreBytes` and `SessionOverviewMaxBytes` in
  `Dotto.Bot/appsettings.json`; clipping widths are constants in the renderer, not settings.
- **Sandbox image**: `Dotto.Ai/sandbox-image/Dockerfile` gains `ripgrep` so the model can search the
  store.
- **Database**: one new table, one migration. No downloader, ffmpeg or Discord API changes.
- **Tests**: id shape and collision retry, filename format, overview rendering and clipping,
  name-order pruning and the 16 KiB floor, history capture (synchronous and streaming), JSON round-trip,
  store upsert, fork substitution across requests, verbatim restore, authorization, and every failure
  path.
