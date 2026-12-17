# Tasks

## 1. Settings and configuration surface

- [x] 1.1 Add `McpSettings` and `McpServerSettings` to `Dotto.Ai/Settings/AiSettings.cs` (defaults
  `Enabled=true`, `UserServersEnabled=true`, `MaxPromptChars=50_000`, `MaxToolResultChars=20_000`,
  `MaxResponseBytes=8_388_608`, `MaxDiscoveryBytes=16_777_216`, `DiscoveryTimeout=20s`,
  `ToolTimeout=60s`, empty `Servers`), attach `Mcp` to `AiSettings`, and add a case-insensitive
  `FindServer` helper. Mark the resource guards global-only. Verify unit tests for defaults, lowercase
  normalization, lookup of a lowercase key for a mixed-case configured name, and the global-only scope
  of the guards.
- [x] 1.2 Add annotations to the new scalar settings and make startup validation recursive with an
  explicit options validator for `Mcp` and `ChatAssistant`. `[ValidateObjectMembers]` is not a
  working alternative here: `AddOptions<AiSettings>()` uses `Validator.TryValidateObject`, which
  ignores that attribute. Add `.ValidateDataAnnotations()` plus the explicit nested checks so
  invalid `appsettings.json` values fail startup. Extend the configuration tests: the `/config` write
  validator accepts `Ai:Mcp:Servers:github:Url`, rejects a bad bool/range, and masks
  `Ai:Mcp:Servers:github:ApiKey`; an invalid nested appsettings value fails startup.
- [x] 1.3 Add a commented `Ai:Mcp` block (one disabled example server) to
  `Dotto.Bot/appsettings.json`. Verify a fresh startup binds with no servers configured and `/ai`
  behaves as before.

## 2. Per-user server persistence

- [x] 2.1 Add `Dotto.Domain/Entities/McpServer.cs` (`UserId`, lowercase `Name`, `Url`, `ApiKey`,
  `AuthHeader`, `Enabled`, `CreatedOn`, `UpdatedOn`), the `DbSet`, and an EF configuration with the
  `(UserId, Name)` key and the design's length limits. Verify `dotnet build` and that the model has no
  pending changes via `dotnet ef migrations has-pending-model-changes`.
- [x] 2.2 Add `McpServerCatalog` (the effective operator+user server set, EF over
  `DottoDbContext.McpServers`) and read/write the rows directly from `McpCommandHandler` and the
  catalog. Implement the upsert (`ExecuteUpdateAsync`, insert when no row matched, retry the update
  on a unique violation). Verify integration tests cover per-user isolation, case-insensitive
  replacement, credential preservation on update, and deletion.
- [x] 2.3 Generate the `AddMcpServers` migration and verify `MigrateDatabase()` creates the table on
  an empty Testcontainers database. Confirm the test fixture's model-based truncation includes
  `McpServers` (no per-table list to edit).

## 3. Dependencies, transport, and address policy

- [x] 3.1 Bump `Microsoft.Extensions.AI` and `Microsoft.Extensions.AI.Abstractions` to 10.11.1 in
  `Dotto.Ai` and add `ModelContextProtocol` 2.4.1. Verify the restored graph reports 10.11.1 for both
  the package and assembly versions (not a 10.6/10.11 split) and the existing AI tests pass.
- [x] 3.2 Implement `McpConnectionFactory` over `HttpClientTransport` with
  `HttpTransportMode.StreamableHttp` only (legacy SSE refused), `Authorization: Bearer` for the
  default header or the raw key for a custom header, `ownsHttpClient: true`, and no client
  capabilities advertised. Wrap user-server responses in a counting stream with the
  `MaxResponseBytes` ceiling and track the discovery-wide `MaxDiscoveryBytes` total. Verify with a
  test transport/fake server that initialize + `tools/list` succeed over Streamable HTTP, the auth
  header is sent exactly once, an SSE-only server is refused, an oversized body fails only that
  server, and the aggregate ceiling rejects discovery.
- [x] 3.3 Implement `McpConnectionPolicy`: scheme/host validation, user URLs rejecting userinfo/query/
  fragment, the per-family address classifier, the `ConnectCallback` that resolves and connects to a
  validated address, `UseProxy=false`/`Proxy=null` for user servers, and a redirect handler that
  allows at most three same-origin hops and refuses any scheme/host/port change. Verify table-driven
  tests for every IPv4 and IPv6 range in the design table, the IPv4-mapped recheck, and that no headers are
  logged.
- [x] 3.4 Apply the policy per source: user servers require public `https`; operator servers may be
  `http` and private; an operator definition with an invalid name or URL is skipped with a context
  note. Verify tests show `http://192.168.1.10:8080/mcp` accepted for an operator server and rejected
  for a user server, `https://127.0.0.1/mcp` rejected for a user server, and a cross-origin redirect
  rejected with no credential sent.

## 4. Tool discovery and shaping

- [x] 4.1 Implement `McpPromptBudget`: `Name.Length + (Description?.Length ?? 0) +
  JsonSchema.GetRawText().Length`, running totals and per-server breakdown. Discovery collects the
  full list once (`ListToolsAsync` aggregates pages), then the budget is checked before the model
  request. Verify unit tests cover the formula, a schema-heavy tool, a null description, and the
  default cap.
- [x] 4.2 Implement `McpToolNameMapper`: lowercase `mcp__{server}__{tool}`, sanitize to
  `[a-z0-9_-]`, collapse repeats, cap at 64 preserving the prefix, and resolve collisions with a
  stable 8-hex-character suffix derived from the original `server + "\0" + tool`. Map only after all
  discovery has finished, in a total order (source, server name, tool name). Verify tests cover
  punctuation, a 200-character tool name, duplicate derived names, order independence, and the
  `mcp__` prefix guarantee.
- [x] 4.3 Decorate `McpClientTool` (it is sealed) with a delegating `AIFunction`: forward
  `Name`/`Description`/`JsonSchema`/`ReturnJsonSchema`, use `WithName` for the mapped name, and
  override `InvokeCoreAsync` to call `CallAsync` under the tool timeout, map `isError` to `Failed`,
  and shape the result. Check the run token before treating an `OperationCanceledException`
  as a timeout; rethrow run cancellation, return a failed result for a timeout. Verify text joining,
  non-text placeholders, truncation, `isError`, timeout-vs-cancellation, and that MCP tools are not
  turn-limit exempt (a last-turn call is refused).
- [x] 4.4 Implement `McpToolProvider.ResolveAsync`: merge operator and caller servers (operator
  shadows a same-named user server), connect with at most four concurrent connections under one
  overall `DiscoveryTimeout`, skip a failed server into a context note, throw
  `McpPromptBudgetExceededException` with per-server sizes, and dispose every client on success and
  failure. Bound lease disposal to roughly two seconds, continue a timed-out dispose in the
  background, and log it instead of blocking the answer. Verify with fake-factory tests: both
  sources, shadowing, a broken server, the deadline (including queued gate waiters), the budget
  rejection and its client disposal. Transport/session disposal and the hung-dispose bound are
  covered by `McpConnectionTests`.
- [x] 4.5 Prove the credential boundary: the system prompt, tool schemas, tool arguments,
  `AgentTool`/`AIFunction` objects and stored `SessionHistories` contain no credential value for an
  MCP-backed run. Verify a server-echoed result is relayed as received (no redaction), while `list`
  and connection errors expose only `set/not set` and the failure category.

## 5. Run integration

- [x] 5.1 Reorder `ChatAssistant.RunAsync` to create the overview, resolve the MCP lease, render the
  system prompt, then build the run; append the lease's tools in `BuildRun` and dispose the lease in a
  `finally` covering success, provider failure and budget rejection. Verify tests with a fake provider
  confirm the prompt sees `McpToolsEnabled`/failure notes, the tools reach `AgentRun.Tools`, and a
  successful run disposes the lease.
- [x] 5.2 Add `McpToolsEnabled` and the attached server count to `ChatAssistant.BuildTemplateContext`
  and a short MCP paragraph to `Resources/ChatAssistant.liquid` that names the
  `mcp__<server>__<tool>` convention and treats tool output as untrusted data. Verify a Liquid
  rendering test shows the paragraph only when MCP tools are attached.

## 6. `/mcp` commands

- [x] 6.1 Implement `McpCommandHandler` (add/remove/list/test) using `IMcpServerStore`, the connection
  factory and the connection policy. Implement the upsert table: URL required; `api_key` absent
  preserves, present replaces; `clear_api_key` removes; `header` absent preserves; `enabled` absent
  preserves. Validate the name rule (`^[a-z0-9][a-z0-9_-]{0,31}$`, no `__`) and reject an invalid
  one. If both `api_key` and `clear_api_key` are supplied, `clear_api_key` wins. `test` takes a name
  from the effective operator+user set and reports tool count, total metadata characters and sample
  names. `list` strips URL query strings, shows `credential: set/not set`, and caps each URL at 120
  characters and the body around 1,500. `add` warns when an operator server shadows the name. Verify
  handler unit tests cover every rule and that no response contains the key, query string, or an
  over-limit body.
- [x] 6.2 Add `Dotto.Discord/Commands/Mcp/ApplicationCommand.cs` with the four subcommands and
  contexts Guild/DMChannel/BotDMChannel, set the interaction scope before resolving `AiSettings`, flag
  every response `MessageFlags.Ephemeral`, and register the handler transiently in
  `AddCommandHandlers`. Catch every handler exception and return an ephemeral error so nothing falls
  through to the public result handler. Verify `dotnet build`, a DI resolution test, and a manual
  slash invocation confirming the response is ephemeral.
- [x] 6.3 Enforce the global switches: `Ai:Mcp:Enabled=false` refuses `add`/`test` (no connection
  attempts), and `UserServersEnabled=false` refuses `add` and skips user servers in a run. Verify
  tests for both, and that `list`/`remove` still work when MCP is disabled.
- [x] 6.4 Handle `McpPromptBudgetExceededException` in the AI command modules: edit the public
  deferred response to the generic total/cap message ("remove your own servers or ask the owner to
  disable operator servers") and send the per-server breakdown as an ephemeral followup (slash only);
  the text command shows the generic message only. Verify the public text never names a user-owned
  server.
- [x] 6.5 Ensure no prefix/text MCP command exists and `/ai` never accepts credentials as arguments.
  Verify `rg -n "Command\\(\"mcp"` finds nothing and the AI slash/text options are unchanged.

## 7. Integration verification

- [x] 7.1 Add an in-process test MCP server (test-only dependency such as
  `ModelContextProtocol.AspNetCore`) exposing two tools, one returning text and one returning an
  error, registered as an **operator** server (loopback is intentionally rejected for user servers).
  Verify a tool-provider integration test discovers both, calls them through the adapter, and
  reports the error as a failed result; keep a separate policy test asserting loopback is refused for
  user servers.
- [x] 7.2 Run the full `dotnet test` suite and `openspec validate ai-mcp-tools --strict`; fix any
  regressions. Verify the change reports no validation errors and existing AI/sandbox tests still
  pass with an empty `Ai:Mcp:Servers`.

## Workflow follow-up

- Documentation lives in OpenSpec; the legacy `FEATURE.md` files were removed. Archive the change
  after review.
