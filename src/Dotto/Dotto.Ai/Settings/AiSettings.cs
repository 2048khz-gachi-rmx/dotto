using System.ComponentModel.DataAnnotations;
using Dotto.Ai.Prompts;
using Microsoft.Extensions.AI;
using Dotto.Common.Configuration;

namespace Dotto.Ai.Settings;

/// <summary>
/// Resolved per interaction, so every key below may be overridden at guild, channel, or user
/// scope. <c>Ai:Sandbox</c> is its own section and stays startup-bound (infrastructure and
/// egress settings must not vary by requester).
/// </summary>
[ConfigurationScopeSupport(ConfigurationScopeSupport.Any)]
public class AiSettings
{
    public required Uri BaseUrl { get; set; }

    public required string ApiKey { get; set; }

    public required string AssistantModel { get; set; }

    public Dictionary<string, PromptSource> Prompts { get; set; } = [];

    /// <summary>
    /// Finds a prompt by name, ignoring case. Configuration keys are case-insensitive, but the
    /// binder writes a dictionary key with the casing of the provider that supplied it: an
    /// override row is stored lowercase, so an override of the built-in prompt arrives as
    /// <c>chatassistant</c> and an exact lookup would miss it. Callers must not depend on the
    /// casing of a configured prompt name.
    /// </summary>
    public PromptSource? FindPrompt(string key)
    {
        if (Prompts.TryGetValue(key, out var exact))
            return exact;

        foreach (var prompt in Prompts)
        {
            if (prompt.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                return prompt.Value;
        }

        return null;
    }

    /// <summary>
    /// Per-assistant overrides. Falls back to the top-level AiSettings values
    /// when a property is null.
    /// </summary>
    [Required]
    public ChatAssistantSettings ChatAssistant { get; set; } = null!;

    /// <summary>
    /// Model Context Protocol integration. Resolved per interaction like the rest of
    /// <see cref="AiSettings"/>; the resource guards under it are global-only so a guild cannot
    /// raise the limits that protect the shared bot process.
    /// </summary>
    public McpSettings Mcp { get; set; } = new();
}

public class McpSettings
{
    /// <summary>All MCP integration is off when false; no server is contacted.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Per-user servers are skipped (and <c>add</c> is refused) when false.</summary>
    public bool UserServersEnabled { get; set; } = true;

    /// <summary>Aggregate budget for tool names, descriptions and input schemas.</summary>
    [Range(1_000, int.MaxValue)]
    public int MaxPromptChars { get; set; } = 50_000;

    /// <summary>Per-call cap on the text handed back to the model.</summary>
    [Range(100, int.MaxValue)]
    public int MaxToolResultChars { get; set; } = 20_000;

    /// <summary>Hard ceiling for one HTTP response body. Global-only.</summary>
    [ConfigurationScopeSupport(ConfigurationScopeSupport.Global)]
    [Range(64 * 1024, int.MaxValue)]
    public int MaxResponseBytes { get; set; } = 8_388_608;

    /// <summary>Hard ceiling for all tool-list responses in one discovery. Global-only.</summary>
    [ConfigurationScopeSupport(ConfigurationScopeSupport.Global)]
    [Range(64 * 1024, int.MaxValue)]
    public int MaxDiscoveryBytes { get; set; } = 16_777_216;

    /// <summary>One overall deadline for the whole discovery phase. Global-only.</summary>
    [ConfigurationScopeSupport(ConfigurationScopeSupport.Global)]
    public TimeSpan DiscoveryTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>One tools/call timeout. Global-only.</summary>
    [ConfigurationScopeSupport(ConfigurationScopeSupport.Global)]
    public TimeSpan ToolTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Operator-defined servers, keyed by name.</summary>
    public Dictionary<string, McpServerSettings> Servers { get; set; } = [];

    /// <summary>
    /// Finds a configured server ignoring case. Mirrors <see cref="AiSettings.FindPrompt"/>:
    /// override rows are stored lowercase, so an exact lookup would miss a mixed-case key.
    /// </summary>
    public McpServerSettings? FindServer(string key)
    {
        if (Servers.TryGetValue(key, out var exact))
            return exact;

        foreach (var server in Servers)
        {
            if (server.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                return server.Value;
        }

        return null;
    }
}

public class McpServerSettings
{
    [Required]
    public Uri? Url { get; set; }

    /// <summary>Sent as a bearer token, or as <see cref="AuthHeader"/> when that names another header.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Header used for <see cref="ApiKey"/>; the default is bearer authorization.</summary>
    public string? AuthHeader { get; set; } = "Authorization";

    public bool Enabled { get; set; } = true;
}

public class SteeringSettings
{
    /// <summary>
    /// Default on: a correction mid-run is the whole point. Off makes the run ignore the channel
    /// until it answers.
    /// </summary>
    public bool Enabled { get; set; } = true;
}

public class ChatAssistantSettings
{
    /// <summary>
    /// Overrides <c>AiSettings.AssistantModel</c> for this assistant.
    /// </summary>
    public string? Model { get; set; }

    /// <summary>
    /// Overrides <c>AiSettings.BaseUrl</c> for this assistant.
    /// </summary>
    public Uri? BaseUrl { get; set; }

    /// <summary>
    /// Overrides <c>AiSettings.ApiKey</c> for this assistant.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// How much reasoning effort the model spends per request. Defaults to
    /// <see cref="ReasoningEffort.Low"/>; <see cref="ReasoningEffort.None"/> turns it off.
    /// Providers that do not support reasoning may ignore it.
    /// </summary>
    public ReasoningEffort ReasoningEffort { get; set; } = ReasoningEffort.Low;

    /// <summary>
    /// Number of recent channel messages to include as conversation history.
    /// </summary>
    public int HistoryContextSize { get; set; } = 30;
    
    /// <summary>
    /// Amount of time before the message is excluded from the context.
    /// </summary>
    public TimeSpan HistoryMaxAge { get; set; } = TimeSpan.FromDays(2);

    /// <summary>
    /// Maximum number of attachments the assistant may return per response.
    /// </summary>
    [Range(1, 100)]
    public int MaxAttachments { get; set; } = 10;

    /// <summary>
    /// Maximum number of turns (model responses that may call tools) a single run may use.
    /// A turn may request any number of tool calls; calls in later turns are refused and the
    /// model is told to answer with what it has.
    /// </summary>
    [Range(1, 100)]
    public int MaxTurns { get; set; } = 20;

    /// <summary>Whether a run accepts messages posted in its channel while it is in flight.</summary>
    public SteeringSettings Steering { get; set; } = new();

    /// <summary>
    /// Runs that used at least this many turns include the tool transcript in the
    /// final answer. Leave unset to use <see cref="MaxTurns"/>: the transcript is for runs
    /// that spent the whole budget, which is also when the footer invites the question.
    /// </summary>
    [Range(1, 100)]
    public int? TranscriptTurns { get; set; }
}