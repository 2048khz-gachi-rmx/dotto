# Spec Delta

## Purpose

Lets the AI assistant call tools served by Model Context Protocol servers: shared servers configured
by the operator and private servers registered by the user, with credentials confined to the bot's
MCP transport.

## ADDED Requirements

### Requirement: Operator-configured servers

The system SHALL read shared MCP servers from `Ai:Mcp:Servers`, keyed by name, each with a URL, an
optional API key/header and an enabled flag. Definitions SHALL resolve from the interaction's
effective configuration, so `appsettings.json` and `/config` overrides at global, guild, channel or
user scope apply. A key SHALL be sent as `Authorization: Bearer` or as the named header's raw value.

#### Scenario: Server from base configuration

- **WHEN** `Ai:Mcp:Servers:github` is defined and enabled
- **THEN** its tools are offered to AI runs

#### Scenario: Server added through an override

- **WHEN** the owner sets `Ai:Mcp:Servers:jira:Url` for a guild
- **THEN** runs in that guild offer Jira while other guilds do not

#### Scenario: Disabled server

- **WHEN** a configured server has `Enabled: false`
- **THEN** it is skipped without a connection attempt

#### Scenario: Credential header

- **WHEN** a server has a key and no custom header name, or names a custom header
- **THEN** the request carries `Authorization: Bearer <key>` or that header with the raw key

### Requirement: Per-user servers

Each user SHALL be able to register named MCP servers owned by that user. A stored server SHALL apply
to that user's runs in every guild and DM on the instance, survive restarts, and be replaceable by
name. Names SHALL match `^[a-z0-9][a-z0-9_-]{0,31}$`, contain no `__`, and compare
case-insensitively.

#### Scenario: User server applies across guilds

- **WHEN** a user registers a server and invokes the assistant in a different guild
- **THEN** the server's tools are attached to that run

#### Scenario: Names are per user

- **WHEN** two users both register a server named `notes`
- **THEN** each has its own URL and credential and neither sees the other's

#### Scenario: Invalid name is rejected

- **WHEN** a user name contains a space, colon, leading underscore, `__`, or exceeds 32 characters
- **THEN** the command is rejected and nothing is stored

#### Scenario: Replacement

- **WHEN** a user re-registers a name
- **THEN** the URL is replaced, an omitted credential/header/enabled state is preserved, and
  `clear_api_key` removes the credential

### Requirement: Server management commands

The system SHALL manage servers only through ephemeral slash commands `add`, `remove`, `list`,
`test`; no prefix variant SHALL exist. `list` SHALL show name, URL without query, enabled state and
whether a credential is set. `test` SHALL resolve a name from the effective operator+user set and
report tool count and metadata size without invoking the model. Failures SHALL be returned
ephemerally.

#### Scenario: Add with a credential

- **WHEN** a user runs `/mcp add` with a name, URL and API key
- **THEN** the server is stored and the ephemeral response never echoes the key

#### Scenario: List hides credentials and query strings

- **WHEN** a user runs `/mcp list`
- **THEN** each row shows name, URL without query, enabled state and `credential: set/not set`

#### Scenario: Remove

- **WHEN** a user runs `/mcp remove` for one of their servers
- **THEN** the row is deleted and the server is no longer attached

#### Scenario: Test without a model call

- **WHEN** a user runs `/mcp test` for a name
- **THEN** the bot connects, lists tools, and reports count and metadata size ephemerally

#### Scenario: Command errors stay ephemeral

- **WHEN** a management command fails validation or connection
- **THEN** the error is ephemeral, not posted through the public result handler

### Requirement: Transport and scheme policy

MCP connections SHALL use Streamable HTTP. The legacy SSE transport and stdio servers MUST NOT be
supported. A user-server URL MUST use `https` and contain no userinfo, query string or fragment; an
operator server MAY use `http`.

#### Scenario: User server requires HTTPS

- **WHEN** a user tries to register an `http://` URL, a query string, or a fragment
- **THEN** the command is rejected and nothing is stored

#### Scenario: Operator LAN server over HTTP

- **WHEN** the operator configures an `http://192.168.1.10:8080/mcp` server
- **THEN** it is connected to over plain HTTP

#### Scenario: No SSE or stdio

- **WHEN** a definition has no URL or a server only supports legacy SSE
- **THEN** it is refused; no process is spawned and no server-chosen endpoint is followed

### Requirement: User-server address and connection policy

Before every connection to a user server, the system SHALL resolve the host and reject any address
that is not public: loopback, private, link-local, CGNAT, metadata, multicast/reserved, IPv6
ULA/link-local, or an IPv4-embedding transition address. The validated address SHALL be the one
connected to. User connections SHALL bypass proxies and SHALL NOT follow cross-origin redirects.

#### Scenario: Private address rejected

- **WHEN** a user server resolves to `127.0.0.1`, `10.0.0.5`, `169.254.169.254`, or `fd00::1`
- **THEN** the connection is refused and the server is skipped with a note

#### Scenario: Transition address rejected

- **WHEN** a user server resolves to a NAT64, 6to4, Teredo, or IPv4-mapped non-public address
- **THEN** the connection is refused

#### Scenario: Cross-origin redirect rejected

- **WHEN** a user server redirects to another scheme, host or port
- **THEN** the redirect is not followed and no credential is sent there

#### Scenario: Proxy is bypassed

- **WHEN** a proxy is configured in the bot's environment
- **THEN** the user-server connection still goes directly to the validated address

#### Scenario: Public address accepted

- **WHEN** a user server resolves only to public addresses
- **THEN** the connection proceeds

### Requirement: Automatic attachment

Every enabled operator server and every enabled server owned by the caller SHALL attach to each AI
run automatically. Discovery SHALL finish and the budget checked before the first model request,
under one overall deadline. A server that fails SHALL be skipped with a context note; a forked run
SHALL use the caller's current server set.

#### Scenario: Both sources attach

- **WHEN** the operator has one enabled server and the caller has one
- **THEN** tools from both are advertised in the same run

#### Scenario: Other users' servers stay out

- **WHEN** user A invokes the assistant
- **THEN** only user A's stored servers are attached

#### Scenario: Broken server is skipped

- **WHEN** an enabled server cannot be reached or rejects authentication
- **THEN** the run proceeds without it and the model receives a note naming it

#### Scenario: Fork uses the current set

- **WHEN** a stored session is forked after a server was removed
- **THEN** the new run advertises the current servers and the removed tool is unknown

### Requirement: Budget and resource bounds

Before the first model request, the combined tool metadata (names, descriptions and raw input
schemas) MUST fit `Ai:Mcp:MaxPromptChars` (default 50,000). An over-budget run SHALL be rejected
without a model request; the public message SHALL state total and cap without naming the caller's
servers, with per-server sizes in an ephemeral followup. Response and discovery sizes SHALL be
hard-capped.

#### Scenario: Budget exceeded

- **WHEN** the discovered metadata exceeds the cap
- **THEN** no model request is made and the response states total, cap, and what to remove

#### Scenario: Breakdown stays private

- **WHEN** the budget is exceeded in a public channel
- **THEN** the public message does not name user-owned servers; their sizes go in an ephemeral
  followup

#### Scenario: Budget fits

- **WHEN** the metadata fits the cap
- **THEN** the run proceeds normally

#### Scenario: Oversized response

- **WHEN** one tool list exceeds the per-response ceiling, or many together exceed the discovery
  ceiling
- **THEN** the affected server/discovery fails without touching the bot process or other servers

### Requirement: Tool naming

Each MCP tool SHALL be advertised as a deterministic `mcp__<server>__<tool>` name, sanitized to
provider-safe characters, independent of connection order, and never equal to a built-in tool. A
collision SHALL receive a stable suffix. An operator server SHALL shadow a same-named user server.

#### Scenario: Stable prefixed name

- **WHEN** server `github` exposes `list_issues`
- **THEN** the advertised name is a stable `mcp__github__list_issues`-shaped name

#### Scenario: Prefix keeps built-ins unambiguous

- **WHEN** any MCP name is derived
- **THEN** it starts with `mcp__` and cannot equal `DownloadMedia`, `UploadFile`, `ExecuteCommand`
  or `ForkSession`

#### Scenario: Operator shadows user server

- **WHEN** both sources define a server named `notes`
- **THEN** only the operator server's tools are attached

#### Scenario: Collision is deterministic

- **WHEN** two derived names collide after sanitization or truncation
- **THEN** each gets a stable suffix independent of discovery completion order

### Requirement: Tool execution and results

MCP tools SHALL be ordinary agent tools: calls consume the turn budget, failures and timeouts return
a failed result instead of ending the run, and run cancellation propagates. Results SHALL be text:
text blocks joined, non-text blocks replaced by a short placeholder, and the result truncated at
`Ai:Mcp:MaxToolResultChars` with a marker.

#### Scenario: Calls consume turns

- **WHEN** the model calls an MCP tool
- **THEN** the call counts against the turn budget like a built-in tool

#### Scenario: Failure is visible to the model

- **WHEN** the server returns an error or the call times out
- **THEN** the model receives a failed result and may answer or try another call

#### Scenario: Cancellation propagates

- **WHEN** the run is cancelled during an MCP call
- **THEN** the call is cancelled and not converted into a tool result

#### Scenario: Result is shaped

- **WHEN** a tool returns text and non-text blocks, or an oversized result
- **THEN** text is joined, non-text blocks become placeholders, and the text is truncated with a
  marker

### Requirement: Credential boundary

Credentials SHALL exist only in the bot-side MCP transport. The bot MUST NOT place them in the
prompt, tool names/descriptions/schemas, arguments, model conversation, `SessionHistories`,
overviews, activity messages or answers. Bot-authored surfaces (`list`, `/config` reads, logs,
errors) SHALL mask or omit them. Tool results SHALL be relayed as received; a server echoing its own
credential is its own behaviour.

#### Scenario: Tool surface has no credential

- **WHEN** MCP tools are advertised and called
- **THEN** schemas, descriptions and arguments contain no credential

#### Scenario: Stored conversation has no credential

- **WHEN** an MCP-backed run is stored
- **THEN** the verbatim conversation contains no credential because the model never saw one

#### Scenario: Bot-authored surfaces do not leak

- **WHEN** a user lists servers or authentication fails
- **THEN** the message shows `set/not set` or the failure category, never the value

#### Scenario: Server echo is relayed

- **WHEN** a server includes its own credential in a tool result
- **THEN** the bot relays it; no redaction is applied

### Requirement: Global switch

`Ai:Mcp:Enabled=false` SHALL disable all MCP integration and `Ai:Mcp:UserServersEnabled=false`
SHALL disable per-user servers only, both resolved from the interaction's effective configuration. A
disabled integration SHALL make no connection attempts; `add` and `test` SHALL be refused while
`list` and `remove` still work.

#### Scenario: MCP disabled

- **WHEN** `Ai:Mcp:Enabled` is false
- **THEN** no server is contacted and the run offers only built-in tools

#### Scenario: Disabled blocks add and test

- **WHEN** MCP is disabled and a user runs `/mcp add` or `/mcp test`
- **THEN** the command is refused and no connection is attempted

#### Scenario: User servers disabled in a scope

- **WHEN** `UserServersEnabled` is false but operator servers exist
- **THEN** operator servers attach, the caller's servers are skipped, and `/mcp add` is refused
