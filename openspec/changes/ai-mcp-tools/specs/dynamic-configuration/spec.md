# Spec Delta

## MODIFIED Requirements

### Requirement: AI assistant uses effective configuration

The AI assistant SHALL resolve its base URL, API key, model, history limits, turn limit, transcript threshold, attachment limit, prompt sources, and MCP server definitions from the interaction's effective snapshot, and SHALL build its chat client and tool list from those values. Sandbox infrastructure settings are not part of this surface: they are read once at startup and may only be set globally.

#### Scenario: Guild-specific model

- **WHEN** a guild has an override for `Ai:ChatAssistant:Model`
- **THEN** assistant runs in that guild use the overridden model while other guilds keep their own effective model

#### Scenario: User-specific key

- **WHEN** a user has an override for `Ai:ApiKey`
- **THEN** assistant runs invoked by that user use the overridden key

#### Scenario: Prompt source is scoped

- **WHEN** a guild has an override for `Ai:Prompts:ChatAssistant:Path`
- **THEN** assistant runs in that guild render that prompt while other guilds keep the base one

#### Scenario: MCP server definitions are scoped

- **WHEN** a guild has an override for `Ai:Mcp:Servers:jira:Url` and `Ai:Mcp:Servers:jira:ApiKey`
- **THEN** assistant runs in that guild attach the Jira server while other guilds do not, and the stored key is masked by `get` and `list`

#### Scenario: Sandbox settings are instance-wide

- **WHEN** the owner tries to set `Ai:Sandbox:MemoryMb` for a guild
- **THEN** the command fails and explains that the key is read once at startup
