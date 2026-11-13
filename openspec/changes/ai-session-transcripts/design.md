# Design

## Context

See `proposal.md` — Why. This revision keeps the overview-file idea but demotes it from "transcript"
to "index", and adds a second, much larger store: the real conversation, in PostgreSQL.

Constraints that shape the design:

- `/storage` is per-caller and persistent. `Sandbox.InitializeAsync` creates
  `<StorageBasePath>/<callerId>` and chmods it `0777` (`Dotto.Ai/Sandbox/Sandbox.cs:74-111`);
  `EnsureStartedAsync` binds it as `/storage` (`Sandbox.cs:131`). Storage exists before the container
  starts, and may exist even when the container never does.
- `ChatAssistant.Invoke` assigns the session id after resolving settings
  (`Dotto.Ai/Agents/ChatAssistant/ChatAssistant.cs:31`), prepends the rendered prompt as
  `ChatRole.System` to `context.Messages` (`ChatAssistant.cs:51-53`) and hands that same list to
  `agent.RunAsync` (`ChatAssistant.cs:56-59`). `GenerateSessionId` (`ChatAssistant.cs:110-115`)
  currently produces `{callerId}_{yyyyMMdd_HHmmss}_{sequence}`.
- `context.Messages` is **not** the transcript. The agent framework copies it and accumulates its own
  list, so only a client below the framework sees the whole conversation.
- `AiAgentFactory.BuildAgent` (static) stacks `FunctionInvokingChatClient(new TurnTrackerChatClient(...))`
  and passes it to `ChatClientAgent` with `UseProvidedChatClientAsIs` (`Dotto.Ai/Agents/IAiAgentFactory.cs:125-146`).
  `TurnTrackerChatClient` (`Dotto.Ai/Agents/Base/TurnTrackerChatClient.cs`) is a
  `DelegatingChatClient` overriding `GetResponseAsync` and `GetStreamingResponseAsync` — it is the
  proof that a delegating client can observe exactly what the provider is sent. The in-flight
  `ai-run-steering` change uses the same seam; it lives on another branch and is not visible here, so
  this design depends on the seam, not on that code.
- Tools are discovered from a static list, `ToolClasses = [typeof(DiscordTools), typeof(TerminalTools)]`
  (`IAiAgentFactory.cs:48`), and resolved from DI (`IAiAgentFactory.cs:159-200`). A new tool class
  must be added there and registered scoped.
- `ToolCall.ArgumentPreview` is capped at 120 characters
  (`Dotto.Ai/Agents/Base/AgentProgress.cs:16`, applied by `Preview` at `AgentProgress.cs:223`); the full arguments exist only inside
  `AIFunctionArguments` for the duration of the call.
- The chat client sends the system prompt inside the message list, so stored history will begin with
  the old system message unless it is replaced on restore.
- The DB is de facto mandatory: `AddDatabase` returns early on a null connection string
  (`Dotto.Database/DependencyInjection.cs:9-15`), but bootstrap always calls `MigrateDatabase`, which
  resolves `DottoDbContext` (`DependencyInjection.cs:20-28`). There is no "no database" deployment to
  design around.

## Goals / Non-Goals

**Goals:**

- Two stores with one writer each: an overview file written by the host, and a history row written at
  run end — neither on the answer's critical path.
- Overviews cheap enough to read casually; history faithful enough to replay.
- A fork that is well-defined at the message level: the model gets one valid conversation, not a
  concatenation of two.

**Non-Goals:**

- Reconstructing context from overviews (they are discovery only).
- Deleting, compacting or expiring stored history. The owner's stated concern is LLM context, not
  storage; forks duplicating history is accepted.
- Reasoning fidelity across providers.
- Deduplicating shared prefixes between a session and the session it forked from.

## Decisions

### The overview is an index, not a transcript

The file holds the prompt, the complete answer, and one entry per tool call with the name and
clipped arguments/output plus a visible `[truncated]` marker. It holds no reasoning, no full tool
output, and a line saying the full conversation is not stored there. Purpose is discovery: a later
run decides *whether* a session is relevant, then forks it to retrieve the actual context.

Rejected: the previous "faithful transcript" design. Faithfulness duplicates the database in a
second format, and the model that needs the detail can fork instead of paging a 1 MiB file. The
cost is that the overview cannot answer "what exactly did that command print" — accepted, and the
fork path covers it.

Clipping constants live in the renderer (800 chars of arguments, 2000 chars of output per call) and
are not configurable: they are presentation, while the budget is operational. The 800-character
arguments need a source that does not exist yet — `ToolCall.ArgumentPreview` is 120 characters and
holds only the first non-empty argument, whitespace collapsed (`AgentProgress.cs:16`,
`TurnLimitedAIFunction.cs:74-91`) — so `ToolCall` gains an `Arguments` field with the complete text,
captured where the call is recorded. The field is the `AIFunctionArguments` bag serialized as a JSON
object — the same values `TurnLimitedAIFunction` already receives — so the clip slices text rather
than a `ToString()` of a dictionary. Activity lines and the transcript keep using the preview.

### Store layout and mount topology

```
<StorageBasePath>/<callerId>/.dotto/            → /storage/.dotto            (rw)
<StorageBasePath>/<callerId>/.dotto/sessions/   → /storage/.dotto/sessions   (ro)
```

Both are created in `Sandbox.InitializeAsync` with explicit modes: `0777` for `.dotto`, `0755` for
`sessions`. The sandbox runs as the non-root `dotto` user (`sandbox-image/Dockerfile:27`) while the
bot is root, which is why the existing storage directory is already chmodded `0777`
(`Sandbox.cs:94-97`); a `0755` `.dotto` would let the model read the store but not keep notes beside
it. Both are bind mounts, so `rmdir`/`rm -rf` fails `EBUSY`; `.dotto` stays writable for those notes. The overview writer creates the two directories itself when they are missing, so a
run whose sandbox initialization failed still produces an overview.

Rejected: a single read-only `.dotto` (safe, but forecloses per-caller notes for no gain); a
read-only bind per file (impossible — the source does not exist when the container starts).

### Ids: six base62 characters, unique per author

`Sessions/SessionIdGenerator` draws six characters from `0-9A-Za-z` with
`RandomNumberGenerator.GetInt32(62)`, then checks (a) the author's overview directory for a matching
filename and (b) `ISessionHistoryStore.ExistsAsync(authorId, id)`. Up to 8 attempts; the birthday
probability for thousands of sessions over 62^6 ≈ 5.7·10^10 values is negligible.

A duplicate is never adopted: if the check keeps colliding, or the history store is unreachable while
checking, the generator logs and returns a *fresh unverified* id rather than an id known to be taken,
and the run-end upsert treats a unique violation as "log and skip" — it never overwrites another
session's row (see Write timing below for how a retry distinguishes its own row). Because generation runs as the first statement of the invocation, a failing id store
must also degrade to "unverified id", never to a failed run.

Uniqueness is per author, so the id is no longer a globally safe filesystem key:
`Sandbox.PrepareIpcDirectory` builds the socket directory as `<IpcBasePath>/<sessionId>`
(`Sandbox.cs:306-308`), which two callers can now collide on. The directory becomes
`<callerId>-<sessionId>`. `SandboxIpcSweeper` needs no change: it deletes by age and never parses
the directory name.

The id is generated as the **first** statement of `ChatAssistant.Invoke`, before settings resolution
and sandbox initialization, so the command handler can name the overview even when the run throws
early. `GenerateSessionId` is deleted. `Sandbox` already uses the id in the container name
(`sandbox-{meta.SessionId}-{RandomHex(4)}`, `Sandbox.cs:125`), which is valid for base62.

Rejected: keeping the timestamped id — it leaks the caller id into the filename and duplicates the
timestamp the filename already carries, while six characters need no abbreviation in the footer.
Uniqueness is now per author, not global.

### Filenames and retention

`yyyy-mm-dd-hh.mm.ss-xxxxxx.md` in UTC, e.g. `2026-11-14-22.30.56-ahs72k.md`. Year first, so lexical
order is chronological order and listing the store is a usable index. Retention enumerates the
store, filters to files matching the filename pattern, sorts by name, and deletes oldest-first until
`sum(size + 16 KiB) ≤ SessionStoreBytes` (default 1 MiB) — never the file just written, never a file
outside `sessions/`, never recursing. Writes are `temp → File.Move` under a per-caller semaphore, so
a reader never sees a partial file and two concurrent runs from one caller cannot prune each other's
fresh file.

Rejected: `dd-mm-yyyy`, the owner's first sketch (name order stops being chronological, so retention
and any listing would have to fall back to mtime for no benefit); pruning by count only (unbounded
bytes).

### Where the overview is written

`AiCommandHandler.Invoke` (`Dotto.Discord/CommandHandlers/Ai/AiCommandHandler.cs:28-85`) owns both
outcomes, holds the prompt (`userRequest`), the full answer (`response.Response`, before
`AgentRunMessage` truncates it), the progress record and the caller/session ids. It writes in a
`finally` after `sandbox.DisposeAsync()`, with `CancellationToken.None` and a bounded timeout; every
exception is logged and swallowed. Writing through `SandboxOptions.StorageBasePath` rather than
`Sandbox.Metadata` keeps it working when initialization failed.

Rejected: writing inside `ChatAssistant.Invoke` (misses handler-level failures such as attachment
materialization); writing from the command module (only gains the Discord message id, which channel
history already carries).

### Database shape

```csharp
// Dotto.Domain/Entities/SessionHistory.cs
public record SessionHistory
{
    public required ulong AuthorId { get; init; }
    public required string SessionId { get; init; }   // 6 chars
    public required string Data { get; init; }        // JSON document, jsonb
    public required DateTime CreatedOn { get; init; }
    public DateTime UpdatedOn { get; set; }
}
```

Composite key `(AuthorId, SessionId)`, `SessionId` `varchar(6)`, `Data` required and mapped
`jsonb`; Npgsql's TOAST moves large values out of line and compresses them, so a multi-hundred-KB
row is fine. `CreatedOn`/`UpdatedOn` are the only additions to the requested
`authorId | sessionId | data`: diagnostics for a table with no deletion path, fed by
`IDateTimeProvider`. No index beyond the primary key — every read is by full key.

Stored JSON is versioned:

```json
{ "version": 1, "sessionId": "ahs72k", "createdOn": "2026-11-14T22:30:56Z",
  "messages": [
    { "role": "user", "text": "…" },
    { "role": "assistant", "text": "", "toolCalls": [
        { "callId": "call_1", "name": "ExecuteCommand", "arguments": "{\"command\":\"…\"}" } ] },
    { "role": "tool", "callId": "call_1", "name": "ExecuteCommand", "text": "stdout:\n…" },
    { "role": "assistant", "text": "final answer", "reasoning": "…" } ] }
```

`arguments` is stored as the raw provider string, not a parsed object, so a replay cannot drift by
re-serialization. Reasoning is an optional string per assistant message (`null` when absent).

**Write timing:** once per run, at the end, as an upsert that only touches the row it wrote:
`(AuthorId, SessionId)` is updated when the stored `createdOn` equals this run's start time (a
retried write of the same run) and the write is otherwise skipped and logged — a row left by an
earlier run is never overwritten. Not per request: every request is a superset of the last, so
per-request writes would multiply the table for nothing.
A run that throws still writes what the recorder observed. Failure is logged, never thrown.

**No garbage collection.** Row count and bytes grow without bound, one row per run. Explicitly a
non-goal; deleting rows would break forks of old sessions, and the owner asked for context relief,
not storage relief.

### Capturing the real history

`Sessions/SessionHistoryRecorder` (scoped) holds the last list sent and the last response's
messages. `Sessions/SessionHistoryChatClient` is a `DelegatingChatClient` inserted **inside**
`TurnTrackerChatClient`, i.e. closest to the provider:

```
FunctionInvokingChatClient( TurnTrackerChatClient( SessionHistoryChatClient( provider ) ) )
```

That position is what makes it see the framework's accumulated list rather than
`ChatAssistantContext.Messages`. Each `GetResponseAsync`/`GetStreamingResponseAsync` call records the
final outgoing list (the substituted one, after a fork) and appends the response's messages, so at
run end the document is *last request list + final response messages*. `ChatAssistant` builds and
upserts the document in its `finally`.

`ai-run-steering` adds a second client at the same seam. The full stack, innermost last, is:

```
FunctionInvokingChatClient(
    SteeringChatClient(            // appends pending steering messages
        TurnTrackerChatClient(     // counts the turn
            SessionHistoryChatClient(   // records what actually goes out
                provider))))
```

The recorder is innermost so it sees the request the provider sees: the forked prefix, the steering
appended after the fork notice, and the turn count both other clients agree on. Both changes edit
the same static `BuildAgent` signature (`Dotto.Ai/Agents/IAiAgentFactory.cs`), which currently takes
no `IServiceProvider`; whichever lands second must add its accessor as an explicit parameter rather
than reaching for DI inside the static.

The notice excludes two things: the fork exchange, and any steering envelope. `SteeringChatClient`
sits above the recorder and re-appends the run's pending steering to every request, so the recorded
list contains it — including it in the notice would duplicate it on the next request. Steering that
arrived before a fork therefore appears after the notice, exactly once, the same place steering that
arrives afterwards appears; the notice describes what the run did, not what was said to it.

Consequences: history contains the run's own system prompt (overviews do not), tool calls with the
provider's call ids and full argument text, tool results, and the final answer. A run cut off by the
framework's iteration cap may end with a tool call whose result never arrived — valid to store, and
restore drops that trailing call because no provider would accept the request.

Rejected: reconstructing from `AgentProgress` (no reasoning, no call ids, clips arguments); reading
`context.Messages` after `RunAsync` (the framework does not write back into it).

### Layering: an interface in `Dotto.Application`, not a DbContext in `Dotto.Ai`

Facts: `Dotto.Ai/Dotto.Ai.csproj` references `Dotto.Application` (plus `Dotto.Common` and
`Dotto.Downloader.Contracts`); `Dotto.Application/Dotto.Application.csproj` references
`Dotto.Database` and `Dotto.Domain`. So `Dotto.Ai` **already** sees `DottoDbContext` transitively,
and `AiCommandHandler` injects it directly. The constraint the request assumed does not exist
mechanically — it is a layering choice.

Chosen: `ISessionHistoryStore` in `Dotto.Application/Abstractions/Ai/ISessionHistoryStore.cs`
(`GetAsync`, `ExistsAsync`, `UpsertAsync`), implemented by
`Dotto.Application/InternalServices/Ai/SessionHistoryStore.cs` with `DottoDbContext` injected —
the same shape as `ConfigurationOverrideStore`
(`Dotto.Application/Configuration/ConfigurationOverrideStore.cs:10-14`). Entity in `Dotto.Domain`,
EF configuration and migration in `Dotto.Database`, registered scoped in
`AddApplication().ConfigureConfiguration`. `Dotto.Ai` consumes only the interface, which is already
a dependency direction it has (`IInteractionConfiguration`).

Rejected: `Dotto.Ai` using `DottoDbContext` directly (compiles today, but puts Npgsql and EF in the
agent library, makes fork/replay tests need Testcontainers, and lets the AI layer's storage bleed
into unrelated features). Also rejected: interface in `Dotto.Ai` implemented in `Dotto.Application` —
that requires `Dotto.Application → Dotto.Ai`, i.e. a cycle.

Because the database is required at startup, the store is registered unconditionally; a store failure
surfaces as a failed `ForkSession` result or a logged history-write failure, not a missing service.

### Fork mechanics

1. **Tool call.** `Sessions/ForkSessionTools` (scoped, added to `ToolClasses` and
   `ConfigureChatAssistant`) validates: non-empty id, no fork already pending or applied, row exists
   for `context.CallerId`. The running session needs no exclusion check — its row is written at run
   end, so its own id cannot resolve. It then **loads and converts** the row into a
   replayable `ChatMessage` list and stores `ForkRequest(SessionId, Explanation, Prepared)` in the
   scoped `SessionForkState`, together with the accepted session id, so the run-end overview header
   can name the session this run was forked from. Loading at tool time is deliberate: a fork that
   cannot be replayed fails before the model is told anything, and the request-time substitution
   becomes pure, allocation-only code that cannot fail. It returns "Fork applied; the context is replaced on the next model
   request." Failures throw `ToolFailureException`, which `TurnLimitedAIFunction` already records as a
   failed result.
2. **Substitution.** On the next request the client sees `SessionForkState` with a prepared list and
   no applied prefix. It builds:
   `current system message (if any) + prepared history + fork notice`,
   caches it as `AppliedPrefix`, remembers the `FunctionCallContent.CallId` of the `ForkSession` call,
   and sends that instead of the outgoing list. On later requests it sends
   `AppliedPrefix + messages after the matching tool result`, so the framework's rebuilt history is
   ignored while new work (tool calls, tool results, steering) survives. If the anchor call id is
   missing from a later list, it sends the prefix alone and logs — degraded but valid.
3. **One fork per run.** A second `ForkSession` returns a failure. This keeps the substitution
   single-shot and makes "which context am I in" unambiguous.
4. **Last-turn fork.** If the model forks and the run ends without another request, nothing is
   substituted and the fork has no effect. The tool description asks it to fork only when continuing
   is the goal, and the overview still records the call.

Rejected: replacing inside `FunctionInvokingChatClient` (not ours to modify, and its list is
rebuilt each iteration); having the tool mutate `ChatAssistantContext.Messages` (the framework has
already copied it, so the mutation is invisible); keeping the fork exchange (assistant call + result)
after the notice (valid, but leaves a tool call referencing a session the model no longer needs).

### Wholesale replacement, except the system prompt

The plan deliberately does **not** replace everything. The first message stays the **current** run's
system prompt; only messages after it are replaced. Reason: the prompt advertises the current tool
list (fixed when the agent was built), the current UTC time, caller, channel, notes and per-scope
overrides. Installing the forked session's prompt would advertise tools this run does not have (the
model would call them and get "unknown tool"), and stale time/caller/scope data would contradict the
run it is actually serving. The stored history's leading system message(s) are therefore replaced on
restore rather than replayed.

Keeping the current prompt also keeps the request prefix byte-identical to the run's earlier requests
when the continuation happens the same day, in the same guild, under the same caller name, so the
provider's prefix cache still hits.

Rejected alternative: replace everything including the old system prompt. It causes exactly the
failure above, and the model's tool schema (`ChatOptions.Tools`) would still be the current one, so
the prompt would lie about the tools.

### Fork notice content

Rendered from the current invocation's messages (everything after the current system prompt, up to
but excluding the fork exchange and any steering envelope):

```xml
<system>
A fresh invocation has been forked into this session with explanation: {{ Explanation }}.
New messages preceding this invocation:
<message user="alice"><content>trim the video from last night</content></message>
<tool_call name="ExecuteCommand"><arguments>ffprobe …</arguments></tool_call>
<tool_result name="ExecuteCommand">stdout: …</tool_result>
</system>
```

Built with `XElement`, so content is escaped. `Sessions/HistoryXml.cs` provides the element builders
(`Message`, `Simple`) and `AiCommandHandler.BuildSimpleHistoryElement`
(`AiCommandHandler.cs:345`) delegates to it, so the initial history and the notice use one renderer.
Tool arguments and results inside the notice are clipped like the overview, because they are text
here, not protocol structure. No reasoning. Appended as a **user-role** message whose text is the
`<system>` envelope: the session's system prompt is the first message and must stay that way
(`ai-run-observability` pins the session shape), so a mid-run system message would change the shape
both this change and `ai-run-steering` depend on. The envelope text carries the framing.

### Restore is verbatim

The stored document is not a source to be re-rendered — it is the request the provider was about to
receive, saved. Restore emits the stored messages in order with two and only two edits:

1. The stored leading system message is replaced by the current run's system prompt (see above).
2. A *trailing* assistant message whose tool calls have no results is dropped: had a new turn been
   made there and then, the framework would have sent calls the provider rejects, so that message is
   the only thing that cannot be replayed as-is.

Reasoning, tool arguments, call ids, block types and message boundaries are replayed exactly as
recorded: no merging of same-role messages, no stripping of unknown blocks, no clipping. Anything
that needed a rewrite would mean the recorder captured something the provider never accepted.

If the document does not parse, or nothing remains after the system prompt is replaced, the fork
fails as a whole and the run keeps its context.

*Alternatives:* re-render from a normalised form (strip reasoning, merge roles, drop orphaned pairs).
Every one of those rewrites changes the state the model was actually in mid-conversation, which is
exactly what a save-restore must not do.

**Caveat, recorded as a risk rather than handled:** signed reasoning (Anthropic-style thinking
blocks) is only valid for the provider and model that produced it. Because `AiSettings` is per-scope,
a fork can run under a different model than the session was recorded with; the provider then rejects
the restored request. That rejection happens on the next model request, not inside the tool call, so
the visible failure is a failed run rather than a failed tool result.

### Authorization, accounting, configuration, prompt

- **Authorization**: the tool reads `ContextAccessor.Current.CallerId`; the query always includes
  `authorId`, so another author's id looks nonexistent (no distinct "forbidden" answer). No guild or
  channel check — the data belongs to the author, and ids are shown publicly in footers. That
  exposure is a recorded risk, not a policy.
- **Turn accounting**: unchanged. `TurnTrackerChatClient` counts requests above the substitution
  client, so a forked history never spends the current run's budget and the footer reports only this
  run's turns.
- **Configuration**: `Ai:Sandbox:SessionStoreBytes` (1 MiB) and
  `Ai:Sandbox:SessionOverviewMaxBytes` (256 KiB per overview, truncating output with a marker) in
  `Dotto.Bot/appsettings.json`. Under `Ai:Sandbox` because the store is instance-wide storage, next
  to `StorageQuotaMb`; under `Ai:ChatAssistant` it would imply per-guild retention of one shared
  directory.
- **Footer**: `AgentProgress.FormatFooter(turns, duration, fileCount, sessionId)` renders
  `-# 6 turns · 41s · 2 file(s) · ahs72k`. Six characters need no abbreviation, so the previous
  "abbreviate the long id" rule is dropped.
- **Prompt**: one paragraph inside `{% if ToolsEnabled %}` next to the `/storage/` notes
  (`Dotto.Ai/Resources/ChatAssistant.liquid:28-29`): location, filename scheme, that it is an
  abbreviated overview with the full conversation elsewhere, that old files are pruned, and that the
  footer id names the file.

## Risks / Trade-offs

- [Six-character ids are guessable and shown in public channels] → author scoping is the control; an
  id alone yields nothing, and there is deliberately no cross-author path. Accepted exposure.
- [The database holds full conversations, including secrets that appeared in tool output, per author
  across guilds, with no deletion path] → same trust boundary as the runs themselves (the bot's own
  database, one operator), documented as a non-goal; a manual `DELETE` remains possible.
- [A fork can run under a different model than the session was recorded with] → signed reasoning
  and provider-specific blocks may be rejected; the fork fails visibly and the run keeps its
  context. Same-model restore is the promise, not cross-model restore.
- [Forking destroys the current run's work] → the tool description, the spec and the notice all say
  so; one fork per run; the fork only happens if the model asks for it.
- [Overview and DB diverge] → accepted: pruning an overview leaves the row forkable, and deleting a
  row is assumed to be deliberate; the model only knows an id it saw in a footer or a filename.
- [Fork growth: each fork copies its source's history] → accepted, no deduplication. A chain of
  forks stores the whole prefix at every link.
- [`dd-mm-yyyy` was rejected for the filenames] → `yyyy-mm-dd` keeps name order chronological, so
  retention sorts by name and any listing the model does is already ordered.
- [A run that forks with no further request sees no effect] → the tool result says the replacement
  happens on the next request; the description steers the model to fork when continuing.
- [History capture retains a second reference to the message list] → only references to content the
  framework already holds; serialization happens once, at run end.
- [A run cut off by the iteration cap ends with a tool call that has no result] → restore drops that
  trailing call, because no provider accepts the resulting request; the rest of the session resumes.
- [The session in progress is not in the store until it ends] → forking it resolves as unknown, and a
  hard process death leaves nothing to fork; the row is written at run end, on both outcomes.

## Migration Plan

1. `dotnet ef migrations add AddSessionHistories -s ../../Dotto.Bot` from `Dotto.Database` (per
   `Dotto.Database/README.md`); it runs automatically through `MigrateDatabase` at startup.
2. Deploy order: sandbox image (it gains `ripgrep`) → bot. The new table is created on boot; overview
   directories appear on the first run.
3. Rollback: revert code and `dotnet ef database update <previous migration>`; leftover overviews are
   inert and can be deleted by hand, leftover rows are unread by the old code.
