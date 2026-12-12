# Spec Delta

## Purpose

Lets the AI assistant call tools served by Model Context Protocol servers: shared servers configured
by the operator and private servers registered by the user, with credentials that never leak into
the channel, the transcript, or a session overview.

## ADDED Requirements

### Requirement: Operator-configured servers

The system SHALL read shared MCP server definitions from `Ai:Mcp:Servers`, a dictionary keyed by
server name, where each entry has a URL, an optional API key, an optional authentication header
name, and an enabled flag. These definitions SHALL be resolved from the interaction's effective
configuration, so `appsettings.json` and `/config` overrides at global, guild, channel, or user
scope all apply.

#### Scenario: Server from base configuration

- **WHEN** `Ai:Mcp:Servers:github` is defined in `appsettings.json` and enabled
- **THEN** the GitHub tools are offered to every AI run

#### Scenario: Server added through an override

- **WHEN** the owner sets `Ai:Mcp:Servers:jira:Url` for a guild
- **THEN** AI runs in that guild offer the Jira tools while other guilds do not

#### Scenario: Disabled server

- **WHEN** a configured server has `Enabled: false`
- **THEN** it is skipped without a connection attempt or an error shown to the user

### Requirement: Credential header shape

With a key configured, the system SHALL send `Authorization: Bearer <key>` when the header name is
unset or `Authorization`, and the raw key as the value of any other named header. With no key, no
authentication header SHALL be sent.

#### Scenario: Default bearer header

- **WHEN** a server has an API key and no custom header name
- **THEN** requests carry `Authorization: Bearer <key>`

#### Scenario: Custom header

- **WHEN** a server sets `AuthHeader` to `X-Api-Key`
- **THEN** requests carry `X-Api-Key: <key>`

#### Scenario: No key

- **WHEN** a server has no API key
- **THEN** no authentication header is sent

### Requirement: Per-user servers

The system SHALL let each user register named MCP servers that belong to that user only. A stored
server SHALL apply to that user's AI runs in every guild and direct message on the instance, SHALL
survive restarts, and SHALL be replaceable by name. Server names MUST be unique per user and
case-insensitive.

#### Scenario: User server applies across guilds

- **WHEN** a user registers a server and later invokes the assistant in a different guild
- **THEN** the server's tools are attached to that run as well

#### Scenario: Names are per user

- **WHEN** two users both register a server named `notes`
- **THEN** each user's server has its own URL and credential and neither sees the other's

#### Scenario: Replacement

- **WHEN** a user registers the same name again
- **THEN** the stored row is replaced according to the upsert rules, with no duplicate entry

### Requirement: Server names

Server names SHALL match `^[a-z0-9][a-z0-9_-]{0,31}$` and MUST NOT contain `__`. Names SHALL be
compared case-insensitively and stored lowercase. User registrations SHALL reject an invalid name;
an operator definition with an invalid name or URL SHALL be skipped at discovery and reported as a
context note, because `/config` accepts a broader segment alphabet than the naming rule.

#### Scenario: Mixed case is normalized

- **WHEN** a user registers a server named `My_Notes`
- **THEN** it is stored as `my_notes` and a later `my_notes` registration replaces it

#### Scenario: Invalid name is rejected

- **WHEN** a user name contains a space, a colon, a leading underscore, or `__`
- **THEN** the command is rejected and nothing is stored

#### Scenario: Invalid operator definition is skipped

- **WHEN** an operator definition has an invalid name or URL
- **THEN** it does not fail the run; it is skipped and a context note names it

### Requirement: Upsert semantics

Re-registering a name SHALL replace the URL. A supplied credential, authentication header, or
enabled state SHALL replace the stored value; an omitted credential or header SHALL preserve it; an
explicit `clear_api_key` SHALL remove the credential. A newly created row SHALL default to enabled
with the `Authorization` header.

#### Scenario: Rotating a credential

- **WHEN** a user re-registers a server with a new API key
- **THEN** the new key replaces the old one

#### Scenario: Omitting the credential

- **WHEN** a user re-registers a server without an API key option
- **THEN** the stored key is preserved

#### Scenario: Clearing the credential

- **WHEN** a user re-registers with `clear_api_key`
- **THEN** the stored key is removed and the server is called without authentication

### Requirement: Server management commands

The system SHALL expose management only through ephemeral slash commands `add`, `remove`, `list`, and
`test`; no prefix command variant SHALL exist. `list` SHALL show name, scheme/host/path with any
query omitted, enabled state and whether a credential is set. `test` SHALL resolve the effective
server set (operator plus caller rows) and report tool count, total metadata characters and sample
names without invoking the model.

#### Scenario: Add with a credential

- **WHEN** a user runs `/mcp add` with a name, URL, and API key
- **THEN** the server is stored for that user and the ephemeral response confirms it without
  echoing the key

#### Scenario: List hides credentials and query strings

- **WHEN** a user runs `/mcp list`
- **THEN** each server is shown with its name, URL without its query string, enabled state and
  whether a credential is set, never the credential value

#### Scenario: Remove

- **WHEN** a user runs `/mcp remove` for one of their servers
- **THEN** the row is deleted and the server is no longer attached to their runs

#### Scenario: Test without a model call

- **WHEN** a user runs `/mcp test` for a stored server
- **THEN** the bot connects, lists the server's tools, and reports the count and metadata size in an
  ephemeral message, without invoking the assistant

#### Scenario: Test resolves operator servers

- **WHEN** a user tests the name of an operator-configured server
- **THEN** the effective operator definition is tested, subject to the user-server policy only if it
  is a user row

### Requirement: Management output safety

`list` SHALL cap each displayed URL at 120 characters and the total ephemeral message at Discord's
limit, showing a count when rows are omitted. `add` SHALL warn when an operator server already
shadows the name. Command errors SHALL be returned ephemerally, never through the public result
handler.

#### Scenario: Long list is truncated

- **WHEN** a user has more servers or longer URLs than fit in one message
- **THEN** the response stays within the limit and reports how many rows were omitted

#### Scenario: Shadowed name is warned

- **WHEN** a user adds a name that an operator server already defines
- **THEN** the row is stored and the ephemeral response warns that it will not be used

#### Scenario: Command errors stay ephemeral

- **WHEN** a management command fails validation or connection
- **THEN** the error is returned as an ephemeral message rather than through the public result
  handler

### Requirement: Transport and scheme policy

MCP connections SHALL use Streamable HTTP. The legacy SSE transport MUST NOT be used. Stdio servers
MUST NOT be supported. A user-registered URL MUST use `https` and MUST NOT contain userinfo, a query
string, or a fragment; an operator-configured server MAY use `http`.

#### Scenario: User server requires HTTPS

- **WHEN** a user tries to register an `http://` URL
- **THEN** the command is rejected and nothing is stored

#### Scenario: User URL carries no query

- **WHEN** a user tries to register a URL with a query string or fragment
- **THEN** the command is rejected, because the URL is displayed and logged

#### Scenario: Operator LAN server over HTTP

- **WHEN** the operator configures an `http://192.168.1.10:8080/mcp` server
- **THEN** it is connected to over plain HTTP

#### Scenario: No stdio surface

- **WHEN** a definition has no URL
- **THEN** it is refused as unsupported; no process is spawned

#### Scenario: Legacy SSE server refused

- **WHEN** a server only supports the legacy SSE transport
- **THEN** the connection is refused rather than following its `endpoint` event to another URL

### Requirement: User-server IPv4 policy

Before every connection to a user server, the system SHALL resolve the host and reject any IPv4
destination in `0.0.0.0/8`, `10.0.0.0/8`, `100.64.0.0/10`, `127.0.0.0/8`, `169.254.0.0/16`,
`172.16.0.0/12`, `192.0.0.0/24`, `192.0.2.0/24`, `192.88.99.0/24`, `192.168.0.0/16`,
`198.18.0.0/15`, `198.51.100.0/24`, `203.0.113.0/24`, `224.0.0.0/4`, or `240.0.0.0/4`. Only the
validated address MAY be connected to.

#### Scenario: Private IPv4 rejected

- **WHEN** a user server resolves to `127.0.0.1`, `10.0.0.5`, `169.254.169.254`, or `100.64.0.1`
- **THEN** the connection is refused and the server is skipped with a note naming it

#### Scenario: Reserved IPv4 rejected

- **WHEN** a user server resolves to `192.0.0.1`, `198.18.0.1`, or `240.0.0.1`
- **THEN** the connection is refused

#### Scenario: Public IPv4 accepted

- **WHEN** a user server resolves only to addresses outside the reject table
- **THEN** the connection proceeds

### Requirement: User-server IPv6 policy

For IPv6, an IPv4-mapped address (`::ffff:0:0/96`) SHALL first have its embedded IPv4 checked
against the IPv4 policy. Any other address MUST be inside `2000::/3` and outside the reject list:
`2001::/32` (Teredo), `2001:db8::/32`, `2001:2::/48`, `2001:10::/28`, `2002::/16`,
`64:ff9b::/96`, `64:ff9b:1::/48`, `100::/64`, `fc00::/7`, `fe80::/10`, and `ff00::/8`. An
unparsable address MUST be rejected.

#### Scenario: Non-public IPv6 rejected

- **WHEN** a user server resolves to `fd00::1`, `fe80::1`, or `ff02::1`
- **THEN** the connection is refused

#### Scenario: Transition IPv6 rejected

- **WHEN** a user server resolves to `64:ff9b::a9fe:a9fe`, `2002:7f00:1::`, or a Teredo address
- **THEN** the connection is refused because those transition prefixes are rejected outright

#### Scenario: Mapped private IPv4 rejected

- **WHEN** a user server resolves to `::ffff:10.0.0.5`
- **THEN** the connection is refused

#### Scenario: Mapped public IPv4 accepted

- **WHEN** a user server resolves to `::ffff:8.8.8.8`
- **THEN** the embedded IPv4 address is accepted by the IPv4 policy and the connection proceeds

#### Scenario: Public IPv6 accepted

- **WHEN** a user server resolves only to addresses in `2000::/3` outside the reject list
- **THEN** the connection proceeds

### Requirement: User-server connection isolation

Connections to user servers SHALL bypass HTTP proxies, SHALL remain on `https`, and SHALL NOT follow
a redirect that changes scheme, host, or port. Credentials MUST NOT be sent to a different origin.

#### Scenario: Proxy is bypassed

- **WHEN** a proxy is configured in the bot's environment
- **THEN** a user-server connection still goes directly to the validated address

#### Scenario: Cross-origin redirect rejected

- **WHEN** a user server responds with a redirect to another host
- **THEN** the redirect is not followed and the credential is not sent there

#### Scenario: Same-origin redirect allowed

- **WHEN** a user server redirects to the same scheme, host, and port
- **THEN** the redirect is followed, up to three hops

### Requirement: Automatic attachment

Every enabled operator server and every enabled server owned by the caller SHALL be attached to
each AI run automatically. All discovery SHALL finish, and the prompt-size budget SHALL be checked,
before the first model request. Discovery SHALL share one overall deadline. A server that fails to
connect or list its tools SHALL be skipped with a context note naming it.

#### Scenario: Both sources attach

- **WHEN** the operator has one enabled server and the caller has one enabled server
- **THEN** tools from both are advertised in the same run

#### Scenario: Unrelated user's server is not attached

- **WHEN** user A invokes the assistant
- **THEN** only user A's stored servers are attached, not user B's

#### Scenario: Broken server is skipped

- **WHEN** an enabled server cannot be reached or rejects authentication during discovery
- **THEN** the run proceeds without that server's tools and the model receives a note that the
  server was unavailable

#### Scenario: One deadline covers all servers

- **WHEN** several servers are slow to connect
- **THEN** discovery stops at the single overall deadline instead of waiting per server

#### Scenario: Fork uses the current server set

- **WHEN** a stored session that called MCP tools is forked
- **THEN** the new run advertises the caller's current servers; a tool that no longer exists is an
  ordinary unknown-tool result

### Requirement: Prompt-size budget

The combined model-visible metadata — tool name, description, and the raw parameter JSON schema
(which contains parameter names and descriptions) — SHALL be measured before the model request. If
it exceeds `Ai:Mcp:MaxPromptChars` (default 50,000 characters), the run SHALL be rejected without a
model request and the user SHALL be told to remove their own servers or ask the owner to disable
operator servers.

#### Scenario: Budget exceeded

- **WHEN** the discovered metadata exceeds the configured cap
- **THEN** no model request is made and the response states the total, the cap, and that servers must
  be removed or disabled

#### Scenario: Breakdown stays private

- **WHEN** the budget is exceeded for a run in a public channel
- **THEN** the public message does not name the caller's user-owned servers; their per-server sizes
  are sent only in an ephemeral followup, when the interaction supports one

#### Scenario: Budget not exceeded

- **WHEN** the discovered metadata fits the cap
- **THEN** the run proceeds normally

#### Scenario: Schema-heavy tool is counted

- **WHEN** a tool has a small description but a large input schema
- **THEN** the schema's size counts toward the budget

### Requirement: Discovery resource bounds

Each user-server HTTP response SHALL be read through a counting stream with a hard ceiling
(`Ai:Mcp:MaxResponseBytes`, default 8 MiB), and all tool-list responses in one discovery SHALL share
an aggregate ceiling (`Ai:Mcp:MaxDiscoveryBytes`, default 16 MiB). Exceeding either SHALL fail the
affected server or discovery without affecting other servers or the bot process.

#### Scenario: Oversized tool list

- **WHEN** a user server returns a tool list larger than the response ceiling
- **THEN** that server is skipped with a note and the run continues

#### Scenario: Aggregate discovery ceiling

- **WHEN** the combined tool-list responses of many servers exceed the discovery ceiling
- **THEN** discovery is rejected with the same "remove servers" guidance as the prompt budget

#### Scenario: Oversized tool result

- **WHEN** a tool call response exceeds the ceiling
- **THEN** the call returns a failed result naming the size limit

### Requirement: Tool naming and collisions

Each MCP tool SHALL be advertised under a deterministic name derived from its server name and tool
name, sanitized to characters the model provider accepts, and prefixed with `mcp__`. Names SHALL be
stable across runs and independent of connection completion order. A collision SHALL be resolved
with a stable hash suffix.

#### Scenario: Stable prefixed name

- **WHEN** server `github` exposes `list_issues`
- **THEN** the advertised tool name is a stable `mcp__github__list_issues`-shaped name

#### Scenario: Prefix keeps built-ins unambiguous

- **WHEN** any MCP tool name is derived
- **THEN** it starts with `mcp__` and cannot equal `DownloadMedia`, `UploadFile`, `ExecuteCommand`,
  or `ForkSession`

#### Scenario: Operator shadows user server

- **WHEN** both sources define a server named `notes`
- **THEN** only the operator server's tools are attached

#### Scenario: Collision is deterministic

- **WHEN** two derived names collide after sanitization or truncation
- **THEN** each gets a stable suffix derived from its original server and tool name, regardless of
  discovery completion order

### Requirement: Tool call semantics

MCP tools SHALL behave as ordinary agent tools: calls count against the run's turn budget, a call
that fails or times out SHALL be returned to the model as a failed tool result rather than ending
the run, and a server reporting a tool-level error SHALL be surfaced as a failed result. Each call
SHALL be bounded by a configurable timeout.

#### Scenario: Call counts against the budget

- **WHEN** the model calls an MCP tool on the last permitted turn
- **THEN** the call executes (if already requested) and later turns are still refused as usual

#### Scenario: Tool error is visible to the model

- **WHEN** the server returns a tool error or the call times out
- **THEN** the model receives a failed result and may answer or try a different call

#### Scenario: Cancellation propagates

- **WHEN** the run is cancelled during an MCP call
- **THEN** the call is cancelled and the cancellation is not converted into a tool result

### Requirement: Result shaping

A tool result SHALL be rendered as text. Text content blocks SHALL be joined; every non-text block
SHALL be replaced by a short placeholder naming its type and size. The resulting text SHALL be
truncated at `Ai:Mcp:MaxToolResultChars` with a truncation marker.

#### Scenario: Text blocks joined

- **WHEN** a tool returns three text blocks
- **THEN** the model sees their combined text

#### Scenario: Image block replaced

- **WHEN** a tool returns an image block
- **THEN** the model sees a placeholder such as `[image omitted: image/png, 24512 bytes]`

#### Scenario: Oversized result truncated

- **WHEN** a result exceeds the configured cap
- **THEN** it is cut at the cap and ends with a truncation marker

### Requirement: Credential confinement

Credentials SHALL be confined to the bot-side MCP transport. The bot MUST NOT place them in the
system prompt, tool names, descriptions or schemas, tool arguments, the model conversation,
`SessionHistories`, overviews, activity messages, or answers. The model has no legitimate use for
them.

#### Scenario: Tool surface has no credential

- **WHEN** MCP tools are advertised and called
- **THEN** their schemas, descriptions and arguments contain no credential value

#### Scenario: Stored conversation has no credential

- **WHEN** a run using MCP tools is stored in `SessionHistories`
- **THEN** the verbatim conversation contains no credential value because the model never saw one

### Requirement: Credential handling surfaces

The bot SHALL mask credentials in `list` output and `/config` reads, and SHALL NOT include a
credential in its own logs, command errors, or connection-failure messages. Tool results SHALL be
relayed as received: the bot does not scan or rewrite them, so a server that echoes its own
credential exposes it by its own behaviour.

#### Scenario: Bot-authored surfaces do not leak

- **WHEN** a user lists servers or authentication fails
- **THEN** the message names the server and whether a credential is set, never the value

#### Scenario: Server echo is relayed

- **WHEN** a server includes its own credential in a tool result
- **THEN** the bot relays the result as received; no redaction is applied

### Requirement: Global switch

`Ai:Mcp:Enabled` SHALL disable all MCP integration when false, and `Ai:Mcp:UserServersEnabled`
SHALL disable per-user servers only. Both SHALL be resolved from the interaction's effective
configuration. A disabled integration SHALL make no MCP connection attempts.

#### Scenario: MCP disabled

- **WHEN** `Ai:Mcp:Enabled` is false
- **THEN** no server is contacted and the AI run offers only built-in tools

#### Scenario: Disabled blocks add and test

- **WHEN** `Ai:Mcp:Enabled` is false and a user runs `/mcp add` or `/mcp test`
- **THEN** the command is refused with an explanation and no connection is attempted

#### Scenario: User servers disabled in a scope

- **WHEN** `Ai:Mcp:UserServersEnabled` is false for the current scope but operator servers exist
- **THEN** operator servers are attached, the caller's own servers are skipped, and `/mcp add` is
  refused
