# Design

## Context

See `proposal.md` — Why. This revision is written against the owned agent loop specified in
`openspec/changes/agent-loop/`: the loop keeps **one** mutable message list per run, and app-specific
behaviour arrives as hooks rather than as wrapped chat clients. Everything below hangs off that.

- `AgentLoopRunner` (`Dotto.Ai/AgentLoop/AgentLoopRunner.cs`) owns a single `AgentRun.Messages`
  array. It appends each response and each tool-result message itself; nothing rebuilds history per
  iteration. `IAgentLoopHooks` has bodies that observe `IReadOnlyAgentRun` and `HookStep`s that
  mutate it; bodies run first, then steps, both in registration order
  (`Dotto.Ai/AgentLoop/IAgentLoopHooks.cs`).
- `ChatAssistant.Invoke` (`Dotto.Ai/Agents/ChatAssistant/ChatAssistant.cs`) resolves settings,
  assigns `context.SessionId`, initializes the sandbox, renders the system prompt into
  `context.Messages`, mints the short session id, creates a new `AgentRun` from that list, sets
  `SessionForkFeature` on `run.Features`, builds tools per run, and registers hooks in this order:
  `BudgetHooks`, `ForkHooks`, `SteeringHooks`, `SessionHistoryHooks`.
- `AgentLoopRunner.RunAsync` always runs `OnRunCompleted` with `CancellationToken.None` after the
  try/catch, so a writer there sees answered, failed, hook-failed and cancelled runs alike.
- `ChatAssistant` currently has **two** ids. `context.SessionId` is the older
  `{callerId}_{yyyyMMdd_HHmmss}_{seq}` value, used for sandbox/container naming and log lines. The
  six-character id from `SessionIds.MintAsync` is minted separately and is the one stored with the
  session and returned as `ChatAssistantResponse.SessionId`. Only the short id is durable and
  user-visible; the sandbox id stays out of the specs.
- The chat client sends the system prompt inside the message list, so stored history begins with
  the old system message unless it is dropped on restore.
- The DB is de facto mandatory: `AddDatabase` returns early on a null connection string
  (`Dotto.Database/DependencyInjection.cs`), but bootstrap always calls `MigrateDatabase`, which
  resolves `DottoDbContext`. There is no "no database" deployment to design around.

## Goals / Non-Goals

**Goals:**

- Two stores with one writer each: an overview file (planned) written by the host, and a history row
  written at run end — neither on the answer's critical path.
- Overviews cheap enough to read casually; history faithful enough to replay.
- A fork that is well-defined at the message level: the model gets one valid conversation, not a
  concatenation of two.

**Non-Goals:**

- Reconstructing context from overviews (they are discovery only).
- Deleting, compacting or expiring stored history. The owner's stated concern is LLM context, not
  storage; forks duplicating history is accepted.
- Reasoning fidelity across providers.
- Deduplicating shared prefixes between a session and the session it forked from.
- Browsing stored sessions: the model learns an id from an answer footer, not from a listing.

## Decisions

### Ids: six base62 characters, unique per author

`SessionIds` (`Dotto.Ai/Agents/Base/SessionIds.cs`) draws six characters from `0-9A-Za-z` with
`RandomNumberGenerator.GetInt32(62)`. `MintAsync(store, authorId, ct)` checks
`ISessionHistoryStore.ExistsAsync` and retries, three attempts in total. A store that throws (anything
except `OperationCanceledException`), or three collisions in a row, yields a **fresh unverified id**
rather than failing the run; an id known to be taken is never adopted. `62^6 ≈ 5.7·10^10` values makes
collisions negligible, and the store refuses to overwrite, so the fallback's only cost is that the
session may not be storable.

Uniqueness is per author, not global: `(AuthorId, SessionId)` is the key, and a duplicate is only
meaningful for the same author. The id needs no abbreviation in a footer.

Rejected: keeping the timestamped id — it leaks the caller id into the footer and duplicates the
timestamp the footer already implies, while six characters need no compression.

### Where the id enters the answer

`ChatAssistant.Invoke` mints the id inside the run's `try` block, after settings resolution,
sandbox initialization and prompt rendering, stores it in `ChatAssistantResponse.SessionId`, and
constructs `SessionHistoryHooks` with it. Both command
modules pass `response.SessionId` to `AgentRunMessage.Compose(..., sessionId, ...)`, which passes it
to `AgentProgress.FormatFooter(turns, duration, fileCount, sessionId)`. The footer appends
` · <id>` after the turn/duration/file counts; six characters need no abbreviation, so the previous
"abbreviate the long id" rule is dropped. It is part of the footer on both the normal and overflow
paths — `BuildExcerpt` keeps it and `answer.txt` does not duplicate it — so the id appears exactly
once in the sent message.

### Database shape

```csharp
// Dotto.Domain/Entities/SessionHistory.cs
public record SessionHistory
{
    public required ulong AuthorId { get; init; }
    public required string SessionId { get; init; }   // 6 chars
    public required string Data { get; init; }        // JSON document, jsonb
    public required DateTime CreatedOn { get; init; }
}
```

Composite key `(AuthorId, SessionId)`, `SessionId` `varchar(6)`, `Data` `jsonb`, `CreatedOn`
`timestamptz` (`Dotto.Database/Configuration/SessionHistoryConfiguration.cs`; table
`SessionHistories`). The migration is `20261114203220_AddSessionHistories`, generated from
`Dotto.Database` and applied by `MigrateDatabase` at boot. Npgsql's TOAST moves large values out of
line and compresses them, so a multi-hundred-KB row is fine. No index beyond the primary key —
every read is by full key. There is deliberately no `UpdatedOn`: the row has one writer and no
update path other than a retry of the same run.

### Save semantics: insert, replace only this run's own row

`SessionHistoryStore.SaveAsync` adds the row and calls `SaveChangesAsync`. On a PostgreSQL unique
violation it detaches the failed entity and asks whether a row with the same `(AuthorId, SessionId)`
and the **same `CreatedOn`** exists. If it does, this is the same run retrying, and only the `Data`
column is updated; otherwise the write is logged and returns `false`, leaving the existing row
untouched. `CreatedOn` is captured just before the loop starts (`createdAt` after minting), so it
identifies the run attempt.

Why not an unconditional upsert: a duplicate id is a session that minted the same six characters,
not a new version of the existing one. Overwriting would silently destroy a session; refusing costs
only the new run's history. The store reports the refusal through `false`; `SessionHistoryHooks`
does not turn it into an exception.

### Serialization: MEAI's converter, same-model only

`SessionHistorySerializer` serializes `List<ChatMessage>` with
`AIJsonUtilities.DefaultOptions` and reads it back with the same options — the shape MEAI already
uses for its messages, so roles, text, contents, tool calls (name, call id, argument text) and
`FunctionResultContent` text survive. The loop writes tool results as strings
(`new FunctionResultContent(call.CallId, call.Result ?? string.Empty)`), so result text is what is
stored and restored.

Provider-specific data does not survive: `RawRepresentation` and `AdditionalProperties` are not
part of that contract. A restored session is therefore promised to be same-model only; under a
different model the provider may reject signed reasoning or unknown blocks, and that rejection
happens on the next model request rather than inside `ForkSession`.

Rejected: a custom versioned document. It would duplicate MEAI's schema, lose block types the
serializer already round-trips, and drift from the provider's wire shape — the thing a replay must
resemble.

### Write timing: once, at run end, on every outcome

`SessionHistoryHooks.OnRunCompleted` snapshots `run.Messages`, serializes it, and returns a step that
awaits `SaveAsync`. `AgentLoopRunner` calls `OnRunCompleted` even after cancellation and with a
non-cancelled token, so an answered, failed or cancelled run all write what they had. The hook writes
nothing when the run has no assistant message — a run that never reached the assistant has nothing
worth restoring. Store exceptions are caught and logged: the answer already exists, and a failed
write must not turn a good run into a crash.

One row per run, not per request: the final list is the whole conversation (after a fork, the
notice carries the text of what was replaced), so per-request writes would multiply the table for
nothing. The hook is the right owner because the loop, not `ChatAssistant`, holds the authoritative
list and knows how the run ended.

### Layering: interface and implementation in `Dotto.Application`

`ISessionHistoryStore` lives in `Dotto.Application/Abstractions/Ai/ISessionHistoryStore.cs`
(`ExistsAsync`, `LoadAsync`, `SaveAsync`), and `SessionHistoryStore` in
`Dotto.Application/Configuration/SessionHistoryStore.cs`, registered scoped at
`Dotto.Application/DependencyInjection.cs:46`. The entity is in `Dotto.Domain`, the EF configuration
and migration in `Dotto.Database`, and `Dotto.Ai` consumes only the interface.

`Dotto.Database` cannot reference the Application interface (the dependency goes the other way), so
the implementation cannot sit beside the EF configuration. `Dotto.Application` already references
Database and owns `ConfigurationOverrideStore`, so this is the same shape. The payload is opaque to
the store — the AI layer owns the JSON, the store owns the row. Because the database is required at
startup, the service is registered unconditionally; a store failure surfaces as a failed
`ForkSession` result or a logged history-write failure, not a missing service.

### Fork state: a concrete per-run object on `Features`

`SessionForkFeature` (`Dotto.Ai/Agents/Hooks/SessionForkFeature.cs`) is a class, not an interface,
set on `AgentRun.Features` by `ChatAssistant` before tools are built. It holds `PendingSessionId`,
`PendingMessages` (the restored conversation verbatim, including its stored system message),
`Explanation`, and `AppliedSessionId`; `HasPending`/`HasForked` expose the states and `MarkApplied()`
records the source, clears the pending request, and keeps `AppliedSessionId` for the (planned)
overview header.

The feature is the tool-to-hook channel the loop already provides: the tool runs with no ambient
scope and no access to the run, and the hook runs later in the same run. Naming it as a concrete
class matches the loop's `Features` API (`Get<T>()`/`Set`); there is no `ISessionForkFeature`.

### The tool: built per run, DB-only, validates before parking

`ForkSessionTool.Create(feature, store, authorId)` builds the function with
`AIFunctionFactory.Create(method, instance, new AIFunctionFactoryOptions { Name = "ForkSession",
ExcludeResultSchema = true })`. It is not attribute-discovered and not added to `ToolClasses`, so it
is not subject to the sandbox gate and exists when `Ai:Sandbox:Enabled` is false — it is database
backed, not process backed. `IAiAgentFactory.BuildTools(AgentRun run, ulong authorId)` appends it
when the run carries a `SessionForkFeature` and an `ISessionHistoryStore` resolves.

Validation order: already forked (refuse) → already pending (refuse) → trim and require exactly six
characters (no store call) → `LoadAsync(authorId, id)` → null means unknown → `TryDeserialize`
failure means unreadable. Only then does it park the messages and explanation.

Every failure **returns a model-readable string** and changes nothing; the run continues. That is
deliberate: a failed fork is an outcome the model can react to, not a crashed tool, and the loop
would turn a thrown exception into result text anyway.

Loading and deserializing at tool time is also deliberate: a fork that cannot be replayed fails
before the model is told anything, and the `OnRequest` step becomes pure allocation that cannot
fail.

### Applying the fork at `OnRequest` of the next turn

The tool only parks. The swap happens in `ForkHooks.OnRequest`, whose step calls
`run.ReplaceMessages(...)` and `feature.MarkApplied()`. Deferring is what makes the result a valid
conversation: the tool runs in the middle of a turn whose assistant message (the `ForkSession` call)
and tool-result message are already in `run.Messages`. Swapping there would leave a dangling call
and a notice in the wrong place. At `OnRequest` the whole list is replaced, including that exchange —
which is what "fork" means.

The splice order is:

1. the current run's system message, if it has one;
2. the restored messages, except that a stored **leading** system message is dropped
   (a later system message in stored history is part of what the provider originally saw and is
   kept);
3. a trailing assistant message that requests tools is dropped, because in a stored session that can
   only be a batch whose results never arrived (a cancellation mid-batch), and no provider accepts a
   request ending in a call with no result;
4. the fork notice.

### One shot — no anchors, no re-application

Because the loop owns one list, after `ReplaceMessages` the restored conversation **is** the run's
conversation. Later turns append to it; nothing rebuilds it and nothing needs to re-apply the fork.
There is no applied-prefix cache, no `ForkSession` call-id anchor, no splicing of "everything after
the tool result". Messages produced after the fork (tool calls, tool results, steering) follow the
notice naturally because they are appended after it.

The one visible consequence: if the run ends immediately after the tool call — no further request —
`OnRequest` never runs, so nothing is replaced. The tool result remains in the conversation and the
answer is unaffected; its text says the swap happens at the start of the next turn, and the
description steers the model to fork when continuing.

### Hook order: fork before steering

`ChatAssistant` registers `BudgetHooks`, `ForkHooks`, `SteeringHooks`, `SessionHistoryHooks`. At the
request where a fork is pending, `ForkHooks`' step replaces the conversation and `SteeringHooks`' step
then appends whatever it drains — so a steering message drained on that same request survives the
swap and lands after the notice. Registered the other way round, steering would append first and the
fork would discard it. Steering delivered earlier in the run is part of the replaced messages; its
text appears in the notice, exactly once, and is not appended again.

`BudgetHooks` is first so it observes the pre-mutation conversation and counts the turn; the history
hook is last because it must see the finished run.

### Restore is verbatim

The stored document is not a source to be re-rendered — it is the run's message list, saved. Restore
emits the stored messages in order with two and only two edits: the stored leading system message is
replaced by the current run's system prompt, and a trailing assistant message whose tool calls have
no results is dropped. Reasoning, tool-call arguments, call ids, block types and message boundaries
are replayed exactly as recorded: no merging of same-role messages, no stripping unknown blocks, no
clipping. Anything that needed a rewrite would mean the write captured something the provider never
accepted.

If the document does not parse, or contains no messages, the fork fails in the tool and the run keeps
its context. The notice's listing is a summary, not the restored conversation; the conversation itself
is never clipped.

*Caveat, recorded as a risk rather than handled:* signed reasoning (Anthropic-style thinking blocks)
is only valid for the provider and model that produced it. Because `AiSettings` is per-scope, a fork
can run under a different model than the session was recorded with, and the provider then rejects
the restored request. That rejection happens on the next model request, not inside the tool call, so
the visible failure is a failed run rather than a failed tool result.

### Fork notice content

A **user-role** message holding a `<system>` envelope (the session's system prompt stays first and
unchanged; a mid-conversation system message would change the session shape `ai-run-observability`
pins). Built with `XElement`, so content is escaped:

```xml
<system>
  <note>The conversation was replaced with stored session ahs72k at the user's request.</note>
  <replaced>
    <message role="user">trim the video from last night</message>
    <message role="assistant">I'll start by probing the file.</message>
  </replaced>
  <explanation>…</explanation>
</system>
```

The listing walks the messages being replaced, keeps those with non-blank text, renders each as
`<message role="…">text</message>`, and stops once the accumulated listing reaches 4000 characters
(appending a truncation marker). Tool-only messages have no text and are skipped; reasoning is never
read. `<explanation>` is added only when one was supplied. The notice is appended **after** the
restored history because it describes the messages the fork replaced.

### Current system prompt wins over the forked one

The first message stays the **current** run's system prompt; only the messages after it are replaced.
Reason: the prompt advertises the current tool list (fixed when the run's tools were built), the
current UTC time, caller, channel, notes and per-scope overrides. Installing the forked session's
prompt would advertise tools this run does not have and stale caller/scope data. This is the one
deliberate exception to wholesale replacement.

Rejected alternative: replace everything including the old system prompt. The model's tool schema
(`AgentRequest.Tools`) is still the current one, so the prompt would lie about the tools.

### Authorization and accounting

- **Authorization**: the tool resolves by `(authorId, sessionId)` where `authorId` comes from the
  invoking run (passed to `BuildTools` from `context.CallerId`). Another author's id is
  indistinguishable from a nonexistent one — no distinct "forbidden" answer, and no guild or channel
  check, because the conversation belongs to its author.
- **Turn accounting**: unchanged. `BudgetHooks` counts requests in the current run only; restored
  history is messages, not turns, so a fork never spends the current budget and the footer reports
  only this run's turns.

### The planned overview store

The file half is not implemented. When it lands it follows the shape below; the requirements in
`specs/ai-session-transcripts/spec.md` describe the target.

```
<StorageBasePath>/<callerId>/.dotto/            → /storage/.dotto            (rw)
<StorageBasePath>/<callerId>/.dotto/sessions/   → /storage/.dotto/sessions   (ro)
```

`yyyy-mm-dd-hh.mm.ss-xxxxxx.md` in UTC, so name order is age order; retention deletes oldest-first
until `sum(size + 16 KiB) ≤ SessionStoreBytes` (default 1 MiB), touching only files matching the
pattern and never the file just written. Writes are `temp → File.Move` behind a per-caller
semaphore. The writer creates the directories itself, so it does not depend on a container having
started (a failure inside sandbox initialization precedes the session id and therefore produces no
overview at all), and it is called from the command handler's `finally` on success and
exception. Clipping constants (800 chars of arguments, 2000 of output per call) are presentation,
not settings; only the budget and per-file cap are configuration. The prompt gains one paragraph
inside `{% if ToolsEnabled %}` next to the `/storage/` notes, and the image gains `ripgrep`.

## Risks / Trade-offs

- [Six-character ids are guessable and shown in public channels] → author scoping is the control; an
  id alone yields nothing, and there is deliberately no cross-author path. Accepted exposure.
- [The database holds full conversations, including secrets that appeared in tool output, per author
  across guilds, with no deletion path] → same trust boundary as the runs themselves (the bot's own
  database, one operator), documented as a non-goal; a manual `DELETE` remains possible.
- [A fork can run under a different model than the session was recorded with] → provider-specific
  raw data and signed reasoning may be rejected; the run fails visibly and keeps no partial context.
  Same-model restore is the promise, not cross-model restore.
- [Forking destroys the current run's work] → the tool description, the spec and the notice all say
  so; one fork per run; the fork only happens if the model asks for it.
- [A run that forks with no further request sees no effect] → the tool result says the replacement
  happens at the start of the next turn; the description steers the model to fork when continuing.
- [Without overview files a session can only be forked from an id the model saw in a footer] →
  accepted for now; browsing sessions is the remaining half of this change, cross-linked from
  `agent-loop` task 0.3.
- [Fork growth: each fork copies its source's history] → accepted, no deduplication. A chain of
  forks stores the whole prefix at every link.
- [Two ids exist per run] → the short id is the durable, user-visible key; the sandbox id is an
  internal name (container, IPC directory, env label) and never appears in the answer. A future
  cleanup may collapse them, but nothing in this change depends on the sandbox id.
- [A run cancelled while a tool batch is running ends with a tool call that has no result] → restore
  drops that trailing call, because no provider accepts the resulting request; the rest of the
  session resumes.
- [The session in progress is not in the store until it ends] → forking it resolves as unknown, and a
  hard process death leaves nothing to fork; the row is written at run end, on every outcome.
- [Overview and DB may diverge] → accepted once overviews exist: pruning an overview leaves the row
  forkable, and deleting a row leaves its overview readable.

## Migration Plan

1. `AddSessionHistories` is already generated and committed
   (`Dotto.Database/Migrations/20261114203220_AddSessionHistories.*`); it runs automatically through
   `MigrateDatabase` at startup.
2. Deploy the bot: the new table is created on boot, and runs start storing history immediately.
3. Rollback: revert the code and `dotnet ef database update <previous migration>`; leftover rows are
   unread by the old code.
4. When the overview work lands, deploy order becomes sandbox image (adds `ripgrep`) → bot.
