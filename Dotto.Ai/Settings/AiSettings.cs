using System.ComponentModel.DataAnnotations;
using Dotto.Ai.Prompts;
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