using Microsoft.Extensions.AI;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// Per-request overrides: what the provider is told it may call, and with which options. Seeded
/// from the run, replaced or narrowed by <c>OnRequest</c> steps, and used only for this request —
/// the run's own tool registry and options are untouched, so a spent budget can withhold tools for
/// one forced answer.
/// <para>
/// The conversation is deliberately not here. There is one conversation, on
/// <see cref="AgentRun.Messages"/>: a fork replaces it, and the loop always sends it.
/// </para>
/// </summary>
public sealed class AgentRequest(IReadOnlyList<AgentTool> tools, ChatOptions options)
{
    public IReadOnlyList<AgentTool> Tools { get; set; } = tools;

    public ChatOptions Options { get; set; } = options;
}
