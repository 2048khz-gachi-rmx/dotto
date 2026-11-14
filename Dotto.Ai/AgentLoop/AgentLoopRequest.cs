using Dotto.Ai.Agents.Base;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// Everything one run needs. The loop takes the message list by reference and mutates it as it
/// goes, so the caller ends up holding the exact conversation the provider saw — which is what
/// a session recorder or a fork needs, without a second client in the pipeline.
/// </summary>
public sealed class AgentLoopRequest
{
    public required IChatClient Client { get; init; }

    /// <summary>
    /// The conversation to run. Owned by the loop: assistant messages and tool results are
    /// appended to this list, and a caller that swaps its contents mid-run (a fork) changes
    /// the context of the next request.
    /// </summary>
    public required List<ChatMessage> Messages { get; init; }

    /// <summary>Per-run bookkeeping: turn counter, call transcript, warnings, budget.</summary>
    public required AgentProgress Progress { get; init; }

    public IReadOnlyList<AgentTool> Tools { get; init; } = [];

    /// <summary>Messages arriving mid-run; absent when the run cannot be steered.</summary>
    public ISteeringSource? Steering { get; init; }

    /// <summary>Caller options (temperature, model…). The loop owns a clone per request.</summary>
    public ChatOptions? Options { get; init; }

    public ILogger? Logger { get; init; }
}
