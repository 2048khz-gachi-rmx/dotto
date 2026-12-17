# Proposal

## Why

`/ai` can currently only call the bot's built-in tools (`DownloadMedia`, `UploadFile`,
`ExecuteCommand`, `ForkSession`). Users who want the assistant to work with their own systems —
GitHub, Jira, a home-lab API — have no way to bring those tools, and the operator has no way to
offer a shared set. MCP is the existing standard for exactly this, and the agent loop already
treats tools as opaque `AIFunction`s, so the integration point is narrow.

The awkward part is credentials. MCP servers usually need an API key, and a Discord command that
stores or displays one must not leak it into the channel, the activity message, the transcript, or
a session overview. Today nothing in `/ai` handles user-owned secrets at all.

## What Changes

- Add an `Ai:Mcp` settings section: an on/off switch, a per-user-servers switch, per-server
  definitions (name → URL, optional API key/header, enabled), connect/tool timeouts, a tool-result
  size cap, and a prompt-size budget (`MaxPromptChars`, default 50,000). Because `Ai` is resolved
  per interaction, operator-defined servers can be set in `appsettings.json` or through `/config`
  at global, guild, channel, or user scope.
- Add a per-user, instance-shared `McpServers` table (owner + name → URL, optional credential,
  enabled, timestamps) and an application-layer store. Credentials are stored in plaintext: the
  same treatment `ConfigurationOverride` gets, but now written by arbitrary users rather than only
  the owner, so database access is explicitly part of the credential trust boundary.
- Add slash-only `/mcp add|remove|list|test` commands. Every response is ephemeral; there are no
  prefix variants, because a prefix command would post the key into the channel. `test` connects
  and lists the server's tools and metadata size without running a model.
- Connect to MCP servers over Streamable HTTP only, using the official `ModelContextProtocol`
  client; the legacy SSE transport is refused because its server-controlled `endpoint` event would
  bypass the origin rule. Stdio servers are explicitly out of scope: spawning arbitrary processes is
  how the bot gets owned.
- Attach all enabled servers — operator-defined plus the caller's own — to every `/ai` run
  automatically, under one overall discovery deadline. If the combined model-visible tool metadata
  (names, descriptions and the raw JSON schema, which carries the parameter descriptions) exceeds
  `MaxPromptChars`, the run is rejected before any model request. The public response stays generic;
  the per-server breakdown is sent as an ephemeral followup so a user's private server names are not
  announced in the channel.
- Enforce an address policy: user-registered servers must be `https` and resolve only to globally
  routable unicast addresses on every connection (loopback, private, link-local, CGNAT, metadata,
  documentation/benchmarking ranges, IPv6 ULA/link-local, and IPv4-embedding transition prefixes
  such as NAT64/6to4/Teredo are rejected). User-server connections bypass proxies and do not follow
  cross-origin redirects, so credentials never travel to another host. Operator-registered servers
  may use `http` and private addresses so a home-lab server stays reachable. User-server responses
  are read through a hard per-response ceiling (8 MiB) and a discovery-wide aggregate ceiling
  (16 MiB), so one or many hostile tool lists cannot make the bot process allocate unbounded memory.
- Expose MCP tools as ordinary `AgentTool`s: names are stable (`mcp__<server>__<tool>`), calls
  count against `MaxTurns`, per-call timeouts and failures become tool results the model can react
  to, results are text with non-text blocks replaced by placeholders, and output is truncated at a
  configurable cap.
- Keep credentials in the bot control plane. Only the MCP transport sees a key; the bot never places
  it in the prompt, a tool schema, tool arguments, the model conversation, session history, an
  overview, or an answer. Tool results are relayed as received, with no redaction pass: a server that
  echoes its own credential exposes it by its own behaviour. `/mcp list` reports only whether a
  credential is set and strips URL query strings.
- Mention MCP tools in the chat assistant prompt when any are attached, so the model does not
  assume the numbered built-in list is exhaustive.
- Sessions and forks keep working unchanged: an MCP tool call is recorded like any other, and a
  forked run advertises whatever servers the caller has at fork time.

## Capabilities

### New Capabilities

- `ai-mcp`: the MCP integration contract — operator and per-user server configuration, credential
  confinement, URL/transport policy, tool discovery and naming, the prompt-size budget, call
  semantics, result shaping and failure reporting.

### Modified Capabilities

- `dynamic-configuration`: the "AI assistant uses effective configuration" requirement is extended
  to cover `Ai:Mcp` server definitions, so operator MCP servers resolve from the interaction
  snapshot and can be set per scope like the rest of `Ai`.

## Impact

- **Code:** new `Dotto.Ai/Mcp/` (settings, client factory, tool provider, name mapping, budget,
  result shaping), `Dotto.Ai/Settings/AiSettings.cs`,
  `Dotto.Ai/Agents/ChatAssistant/ChatAssistant.cs`,
  `Dotto.Ai/Resources/ChatAssistant.liquid`, new
  `Dotto.Discord/Commands/Mcp/` + `Dotto.Discord/CommandHandlers/Mcp/`, registration in
  `Dotto.Discord/DependencyInjection.cs`, `Dotto.Domain/Entities/McpServer.cs`,
  `Dotto.Database` entity configuration, and one EF migration.
- **Dependencies:** `ModelContextProtocol` 2.4.1 (and its `ModelContextProtocol.Core`) in
  `Dotto.Ai`, which requires `Microsoft.Extensions.AI.Abstractions >= 10.11.0`; the repo currently
  resolves 10.6.0, so `Microsoft.Extensions.AI`/`Abstractions` are bumped to 10.11.1 explicitly. No
  new container or network.
- **Deployment:** `appsettings.json` gains an `Ai:Mcp` example. The bot container has unfiltered
  egress (only the sandbox is firewalled), which is exactly why user-server connections need the
  in-process address guard; no new container or network is added. No breaking change: with no
  servers configured, `/ai` behaves exactly as before.
- **Tests:** command-handler and URL-policy unit tests; integration tests for the store and
  migration; tool-provider tests with a fake MCP server; budget-rejection and credential-boundary
  tests.
