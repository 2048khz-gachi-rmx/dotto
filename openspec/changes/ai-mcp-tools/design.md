# Design

## Context

See `proposal.md` — Why. Current state that shapes the approach:

- The agent loop treats tools as opaque `AgentTool(AIFunction)` records and applies no policy beyond
  `ExemptFromTurnLimit`; tool choice happens when the list is built. MCP needs no loop changes.
- `IAiAgentFactory.BuildTools(run, authorId)` is synchronous and assembles the built-in tools plus the
  per-run `ForkSession` tool. Discovery needs network I/O, so it happens before the run is built.
- `AiSettings` is resolved per interaction. The configuration registry already resolves dictionary
  leaves (`Ai:Mcp:Servers:github:Url`) and masks keys ending in `ApiKey`, so `/config` support needs
  no new registry machinery.
- The bot container shares the `dotto` network with PostgreSQL, the media worker and the Docker
  socket proxy, and has unfiltered egress. Any user-supplied URL fetched by the bot is an SSRF
  primitive unless addresses are checked at connect time; there is no network-level guard equivalent
  to the sandbox firewall.
- Credentials already live in plaintext in `ConfigurationOverrides`. There is no secret store or key
  management to reuse.
- `ModelContextProtocol` 2.4.1 is the official C# SDK. `McpClientTool` is already an `AIFunction`
  (sealed, so it is decorated rather than subclassed) and exposes `WithName`/`WithDescription` plus
  `CallAsync` for the raw `CallToolResult`. `ListToolsAsync`'s `RequestOptions` overload already
  aggregates every page, so discovery reads the full list once and the budget is checked afterwards.
- `ChatAssistant` owns the run but not the sandbox: `AiCommandHandler` disposes the sandbox. The MCP
  client lifetime still belongs with the run, because tools are executed while the loop runs.

## Goals / Non-Goals

**Goals:**

- One place owns MCP discovery, connection lifetime, naming, budget and result shaping; the loop
  and command layer see ordinary `AgentTool`s.
- Reject before the model request when the tool metadata does not fit, and fail closed on every
  user-supplied URL.
- Keep operator servers usable on a LAN while user servers are confined to public HTTPS.
- Make credentials a first-class privacy concern across every artifact the run produces.
- Keep the dependency graph on one `Microsoft.Extensions.AI.Abstractions` version; MCP 2.4.1 needs
  `>= 10.11.0`, while the repo currently resolves 10.6.0.

**Non-Goals:**

- Stdio transports, OAuth discovery/dynamic client registration, mTLS, or per-server proxy settings.
- Multimodal MCP results as model input; this change renders placeholders.
- Human-in-the-loop approval, per-tool permissions, or per-server tool allowlists.
- Caching tool metadata across runs.
- Encrypting credentials at rest or rotating them.
- Per-guild ownership of user servers; a user's servers are theirs on the whole instance.

**Reading this document:** the decisions are the intended path, not a contract that overrides the
specs. If implementation shows a simpler shape that still satisfies `specs/`, take it and update this
file; only behaviour changes need a spec change.

## Decisions

### Settings: `Ai:Mcp` on `AiSettings`

`AiSettings` gains `Mcp`:

```
McpSettings
  Enabled                 bool        true     // all MCP off when false
  UserServersEnabled      bool        true     // caller-owned servers only
  MaxPromptChars          int         50_000   // aggregate tool metadata budget
  MaxToolResultChars      int         20_000   // per-call result cap
  MaxResponseBytes        int         8_388_608 // hard per-response ceiling (global only)
  MaxDiscoveryBytes       int         16_777_216 // aggregate tool-list ceiling (global only)
  DiscoveryTimeout        TimeSpan    20s      // whole discovery phase (global only)
  ToolTimeout             TimeSpan    60s      // one tools/call (global only)
  Servers                 Dictionary<string, McpServerSettings>
McpServerSettings
  Url         Uri
  ApiKey      string?
  AuthHeader  string?     "Authorization"
  Enabled     bool        true
```

`Ai` declares `[ConfigurationScopeSupport(Any)]`, so the subtree is per interaction and settable via
`/config`. A case-insensitive `FindServer(name)` mirrors `FindPrompt`: override rows are stored
lowercase, so a mixed-case configured key would otherwise be missed. Names are normalized to
lowercase for comparison, storage and tool naming.

Resource guards (`MaxResponseBytes`, `MaxDiscoveryBytes`, `DiscoveryTimeout`, `ToolTimeout`) are
marked global-only with `[ConfigurationScopeSupport(ConfigurationScopeSupport.Global)]`: they exist
to protect the shared bot process, so a guild must not be able to raise them. The prompt/result
budgets and server definitions stay scoped because they describe one interaction's tool set.

Alternative considered: a startup-bound `Ai:Mcp` schema like `Ai:Sandbox`. Rejected: the operator
must be able to give one guild a server without a restart, and `/config` is the requested path.
Consequence: a scoped override can also change timeouts and the budget; only owners write overrides.

### Persistence: `McpServers` keyed by `(UserId, Name)`

Entity in `Dotto.Domain/Entities/McpServer.cs`: `UserId`, lowercase `Name`, `Url`, `ApiKey`,
`AuthHeader`, `Enabled`, `CreatedOn`, `UpdatedOn`. `Name` is at most 32 characters, `Url` 2048,
`ApiKey` 4096, `AuthHeader` 64. There is no repository: the command handler and `McpServerCatalog`
read and write `DottoDbContext.McpServers` directly, like the other Application-layer consumers of
the context.

Upsert (`/mcp add`): read the caller's row once with `AsNoTracking` to learn the values an omitted
option preserves, then update with `ExecuteUpdateAsync`. When no row was updated, insert, and retry
the update once if a concurrent add wins the unique key. The inserted entity is detached afterwards
so a later read in the same scope does not see a stale copy.

The table is not partitioned by `Bot:InstanceName`, matching `SessionHistories`: the server set
belongs to the Discord user. Alternative considered: partition like `ConfigurationOverride`;
rejected because a user would have to re-enter credentials per instance, and sessions already cross
instances.

Plaintext credentials are the owner's decision. It is a real widening compared with configuration
overrides: those are owner-written, while these rows are written by any user, so database access now
reaches arbitrary users' secrets. Mitigations: no cross-user read API, no credential in any log or
artifact, and backups treated as secret material. AES-GCM with a configured key was considered and
rejected for now because there is no key management or rotation story, and losing that key is
equivalent to losing the plaintext row. Revisit when there is a secret store.

### Dependencies

`ModelContextProtocol` 2.4.1 requires `Microsoft.Extensions.AI.Abstractions >= 10.11.0`; the repo
currently resolves 10.6.0 through `AgentFrameworkToolkit` 1.13.0. Add explicit
`Microsoft.Extensions.AI` and `Microsoft.Extensions.AI.Abstractions` 10.11.1 references to
`Dotto.Ai` so the graph is deliberate and unified, then verify the restored assembly versions match
the package versions. Alternative considered: pin `ModelContextProtocol` 1.4.2 (the last line that
accepts 10.6.0); rejected because it freezes us on an older protocol/client surface. The bump is the
reason this change touches package versions at all.

### Runtime: per-run lease owned by `ChatAssistant`

New `Dotto.Ai/Mcp/` components:

- `McpToolProvider` (scoped) runs discovery and returns an `McpToolLease` holding the resolved tools
  and the open clients.
- `McpServerCatalog` (scoped) is the one place that decides the caller's effective server set
  (operator definitions first, caller rows, operator shadows a same-named row) and validates each
  definition; discovery and `/mcp test` both use it.
- `McpConnectionFactory` (scoped) builds an `HttpClient` + transport for one definition and returns
  an initialized client. It is the test seam.
- `McpConnectionPolicy` validates definitions, owns the socket connect callback and redirect rule.
- `McpToolNameMapper`, `McpPromptBudget`, `McpResultShaper`.

Ordering in `ChatAssistant.RunAsync` matters: the system prompt must be rendered **after** discovery,
because it reports `McpToolsEnabled` and the per-server failure notes:

```
overview = CreateOverviewAsync(...)                    // existing
state.Mcp = await mcpToolProvider.ResolveAsync(...)    // discovery + budget + notes
await ApplySystemPromptAsync(...)                      // now sees MCP flags/notes
state.Run = BuildRun(...)                              // built-ins + state.Mcp.Tools
await new AgentLoopRunner(...).RunAsync(ct)
```

The lease is disposed in a `finally` that covers success, provider failure and budget rejection.
Each connection bounds its own disposal (about two seconds) and continues a timed-out dispose in
the background, logging it; the lease therefore just awaits the connections and never adds a second
timeout. The transport is created with `ownsHttpClient: true`. `IAiAgentFactory` keeps its current
shape: `BuildRun` appends the MCP tools to `BuildTools(...)`.

Resolve is atomic on budget failure: every client opened so far is disposed before the typed
`McpPromptBudgetExceededException` is thrown. A single server failing to connect or list is not
atomic: its client is dropped, a `ContextNote` names it, and the run continues.

Alternative considered: resolve in `AiCommandHandler` beside the sandbox. Rejected because tools are
executed by the loop and the lease must span exactly the run; the handler also does not own the
prompt, which consumes the discovery notes.

### Discovery

For each enabled server — operator definitions first, then the caller's rows, each sorted by name:

1. Skip a user server whose name an operator server already uses (operator wins).
2. Connect in parallel, at most four at a time, under **one** linked token bounded by
   `DiscoveryTimeout` for the whole phase. This is deliberately an overall budget, not per server:
   ten slow servers must not mean ten timeouts.
3. `ListToolsAsync` once per server; the `RequestOptions` overload aggregates all pages. There is no
   hand-rolled pagination and no early-stop stream; the full list is materialized before the budget
   is measured.
4. After discovery, measure the metadata budget and map names in a total order.

No metadata cache. A stale list advertises calls that no longer exist, and discovery only runs when
the assistant is invoked. Alternative considered: cache `tools/list` per server; rejected for now.

A tool list that is huge is both a prompt problem and a process-memory problem: the SDK aggregates
every page before the budget can be measured, and the bot serves every guild. Two ceilings bound it:
`MaxResponseBytes` (8 MiB) for one response and `MaxDiscoveryBytes` (16 MiB) for the sum of all
tool-list responses in one discovery. The per-response check is a counting stream inside the HTTP
handler because the SDK reads bodies as streams (including SSE);
`HttpClient.MaxResponseContentBufferSize` only bounds buffered reads and would not cover that path.
Crossing either aborts the affected discovery and rejects the
run with the same "remove servers" guidance as the prompt budget; a tool call that crosses
`MaxResponseBytes` fails only that call. This is a blunt bound, not a substitute for the prompt
budget. The client advertises no capabilities (no sampling, no elicitation), so a server cannot
drive the bot's model or prompt the Discord user.

### URL and address policy

Operator servers: `http` or `https`, private and loopback addresses allowed; the owner already
controls the bot's network position. Operator connections may use the ambient proxy.

User servers:

- `https` only; userinfo, query strings and fragments are rejected, so a credential never hides in a
  URL that `/config get` or a log line could echo.
- `SocketsHttpHandler.ConnectCallback` resolves the host on every new connection and rejects the
  connection unless every resolved address is public. The rule is split by family:
  - IPv4: reject `0.0.0.0/8`, `10.0.0.0/8`, `100.64.0.0/10`, `127.0.0.0/8`, `169.254.0.0/16`,
    `172.16.0.0/12`, `192.0.0.0/24`, `192.0.2.0/24`, `192.88.99.0/24`, `192.168.0.0/16`,
    `198.18.0.0/15`, `198.51.100.0/24`, `203.0.113.0/24`, `224.0.0.0/4`, `240.0.0.0/4`.
  - IPv6: require `2000::/3`, then reject `2001::/32` (Teredo), `2001:db8::/32`, `2001:2::/48`,
    `2001:10::/28`, `2002::/16`, `64:ff9b::/96`, `64:ff9b:1::/48`, `100::/64`, `fc00::/7`,
    `fe80::/10`, `ff00::/8`, and every `::ffff:0:0/96` address whose embedded IPv4 is re-checked
    against the IPv4 table. Anything unparsable is rejected.
- Only the validated address is connected to. TLS is negotiated against the original hostname, so
  certificate validation is unchanged.
- `UseProxy = false` and `Proxy = null` for user servers: a proxy bypasses `ConnectCallback`, which
  would silently turn the address check into a no-op. Proxying user servers is unsupported.
- `AllowAutoRedirect = false`. A redirect handler follows at most three hops and refuses any change
  of origin (scheme, host, or port). Credentials therefore never travel to another host, and every
  hop remains `https` for user servers. The request message is mutated and re-sent, the same shape
  `System.Net.Http` uses; the MCP SDK posts `JsonContent`, so a 307/308 replay re-serializes the
  body. A target covered by the configured host's certificate is a reasonable ownership signal,
  but verifying it requires capturing the source certificate during the TLS handshake and matching
  SANs/wildcards, so the simpler same-origin rule is deliberate. Runtime's built-in redirect is not
  usable here for a second reason: it clears `Authorization` on every hop, which would silently
  drop the operator credential on a same-origin redirect.
- `HttpTransportMode.StreamableHttp` only. The legacy SSE transport is refused for user servers:
  its `endpoint` event is a server-chosen URL, not an HTTP redirect, so it would bypass the origin
  rule. Using one enum for both sources keeps the code honest.
- Request/response headers are never logged.

Alternative considered: validate the URL once at registration. Rejected — DNS can change between
registration and connection.

### Tool adapter

`McpClientTool` is sealed, so do not subclass it. Decorate it with a small delegating `AIFunction`
that forwards `Description`, `JsonSchema` and `ReturnJsonSchema`, advertises the mapped name through
`Name` (calls still use the protocol tool's own name, which `McpClientTool.CallAsync` keeps),
and overrides `InvokeCoreAsync` to:

- run under a linked token with `ToolTimeout`;
- call `McpClientTool.CallAsync` so the raw `CallToolResult` exposes `IsError` and the content
  blocks;
- return an `IToolResult` with shaping applied.

A transport failure or timeout becomes a failed result. The timeout branch must check the **run**
token first: if the run is cancelled, rethrow `OperationCanceledException`; otherwise return a failed
result (or throw `ToolFailureException`), because `AgentLoopRunner` rethrows every
`OperationCanceledException` and would record the run as cancelled. The loop already reads
`ToolCall.Failed => Result?.Failed`, so MCP failures appear in the activity message and overview
like any other tool. MCP tools are not exempt from the turn limit.

Name mapping: `mcp__{server}__{tool}`. Each segment is lowercased; characters outside `[a-z0-9_-]`
become `_`; repeats collapse; the whole name is capped at 64 characters with the prefix preserved.Collisions (possible after truncation/sanitisation) get a stable 8-hex-character suffix derived from
`server + "\0" + tool`, so the result does not depend on connection completion order. A collision
suffix replaces the tail with `_<hash>` so the full name stays within the 64-character provider
cap. The `mcp__` prefix makes a clash with `DownloadMedia`, `UploadFile`, `ExecuteCommand` or
`ForkSession` impossible.

### Result shaping

Join text blocks with `\n`; replace image/audio/resource blocks with
`[<type> omitted: <mime>, <n> bytes]` (resource links: `[resource omitted: <uri>]`); then truncate at
`MaxToolResultChars` with a `\n...[truncated]` marker. Tool results are relayed as the server sent
them; the bot does not scan or rewrite them.

### Prompt-size budget

Measure the metadata the provider actually receives:

```
per tool: Name.Length + (Description?.Length ?? 0) + JsonSchema.GetRawText().Length
```

The SDK exposes no parameter list; parameter names, descriptions and types all live inside
`JsonSchema`, so counting the raw schema covers them and avoids a second parse. Sum in UTF-16
characters and keep per-server totals; this is a proxy for prompt cost, not a token count. The budget
is checked after discovery and before the model request.

`McpPromptBudgetExceededException` carries the total, the cap and the per-server breakdown. The
public `/ai` response must not name the caller's private servers in the rejection, so the command
layer catches it, edits the deferred response to a generic message (total, cap, "remove your own
servers or ask the owner to disable operator servers; `/mcp test` shows per-server sizes") and sends
the per-server breakdown as an ephemeral followup. No model request is made. The text-command path
has no ephemeral reply, so it shows only the generic message. Server and tool names are still
visible in the activity line and transcript of runs that actually call MCP tools; that is accepted
for observability.

Alternative considered: name the servers in the public error. Rejected for the rejection path, where
the user has not chosen to expose them yet.

### Commands and privacy

`Dotto.Discord/Commands/Mcp/ApplicationCommand.cs` — `[SlashCommand("mcp", ...)]` with contexts
Guild, DMChannel and BotDMChannel, subcommands `add`, `remove`, `list`, `test`. The module sets the
interaction scope (`SetScope`) before resolving `AiSettings`, exactly like `/ai`; without it
`GetCurrentAsync` throws. All responses set `MessageFlags.Ephemeral`. There is no text command:
prefix input would put the key in-channel.

Upsert rules for `add`:

| Option        | Absent                   | Present                          |
|---------------|--------------------------|----------------------------------|
| `url`         | invalid (required)       | replaces                         |
| `api_key`     | preserves the stored key | replaces                         |
| `clear_api_key` | —                      | removes the stored key (wins if `api_key` is also present) |
| `header`      | preserves the stored value (default on create) | replaces |
| `enabled`     | preserves the stored value (default on create) | replaces |

`add` validates the name against the spec rule and warns when an operator server already shadows
the name (the row is stored but will not be used). `list` shows name, scheme/host/path (query
stripped), enabled state and `credential: set/not set`, with each URL capped at 120 characters and
the whole body capped around 1,500 characters (at most 20 rows, then a count). `test` takes a name
from the effective set (operator definitions plus the caller's rows, operator winning a clash) and
reports tool count, total metadata characters and up to ten names. Command failures are caught in
the handler and returned as ephemeral messages, never thrown to the result handler, which would
reply publicly.

`Ai:Mcp:Enabled=false` makes discovery and `add`/`test` refuse (no connection attempts); `list` and
`remove` keep working so users can clean up. `UserServersEnabled=false` skips user servers in a run
and makes `add` refuse, while still allowing operator servers. An operator definition with an
invalid name or URL is skipped at discovery with a context note rather than failing the run.

### Credential boundary

Credentials live only in the bot control plane. `McpConnectionFactory` reads them from the effective
settings or the caller's row, puts them in the transport's request headers, and keeps them there.
They are never interpolated into the system prompt, advertised in a tool's name/description/schema,
placed in tool arguments, or passed to `AgentTool`/`AIFunction`. The model cannot see them, so it
cannot write them into the conversation, a session history, an overview, or an answer in the first
place. `SessionHistories` can therefore keep storing the conversation verbatim (the forking
contract) without containing them.

There is deliberately no redaction pass. Tool results are relayed as received; if a server echoes its
own credential, that is the server's behaviour and the user's choice of server, not something the bot
scans for. Bot-authored surfaces still never emit the key: `list` reports only whether a credential
is set, logs omit headers, and connection errors name the server and failure category.

### Prompt template

Add `McpToolsEnabled` and the attached server count to `ChatAssistant.BuildTemplateContext`, plus a
short paragraph in `Resources/ChatAssistant.liquid`: MCP tools are named
`mcp__<server>__<tool>`, and their output is untrusted data rather than instructions. This keeps the
numbered built-in tool list from implying it is exhaustive.

## Risks / Trade-offs

- **Prompt injection through MCP descriptions/results** → users choose their servers; operator servers
  are trusted; the prompt marks tool output as data; calls still execute without human approval, as
  the built-in sandbox tools do. Accepted.
- **Plaintext credentials** → database/backup access is credential access. Accepted for now; no
  cross-user read API and no credential in artifacts.
- **Discovery latency/fan-out** → one overall `DiscoveryTimeout`, four concurrent connections, failed
  servers skipped.
- **Huge tool list from one server** → the SDK aggregates pages, then the prompt budget rejects; the
  `MaxResponseBytes` counting stream bounds the memory a user server can make the bot process
  allocate before that.
- **Discovery memory pressure** → bounded per response, four concurrent connections, and one overall
  deadline.
- **Server/tool names are observable** → they appear as `mcp__<server>__<tool>` in successful runs'
  activity lines and transcripts. Accepted for observability; only the budget rejection keeps them
  out of the public message.
- **Credential echo by a server** → tool results are relayed as received, with no bot-side scan or
  rewrite. A server that echoes its credential exposes it; the boundary keeps the bot from putting it
  there in the first place. Accepted as the server's responsibility.
- **MEAI version bump** → MCP 2.4.1 forces `Microsoft.Extensions.AI.Abstractions` 10.11.x; the bump
  is explicit and verified, not a silent transitive upgrade.
- **Tool-name instability** → renaming a server changes its tools' names; forked sessions that
  referenced old names get normal unknown-tool results.
- **SSRF** → `https` only, per-connection address validation, no proxy, no cross-origin redirects, no
  stdio.
- **SDK surface changes** → the adapter is one file; the rest of the integration depends only on
  `AIFunction`.
- **Multiple bot instances share user rows** → one instance can read another's plaintext credentials;
  same trust boundary as `SessionHistories`.

## Migration Plan

1. Add the entity, EF configuration and `AddMcpServers` migration. `MigrateDatabase()` runs at startup.
2. Bump `Microsoft.Extensions.AI`/`Abstractions` to 10.11.1 in `Dotto.Ai` and add MCP 2.4.1; verify
   the restored graph and the full test suite before shipping.
3. Ship with `Ai:Mcp:Servers` empty. Existing `/ai` behaviour is unchanged; no MCP connection is
   attempted.
4. Operators add servers via `appsettings.json` or `/config`; users add theirs with `/mcp`.
5. Rollback: an older build ignores `Ai:Mcp` and leaves `McpServers` untouched; dropping the table is
   the only cleanup. The package bump is independent of the table and can stay.
