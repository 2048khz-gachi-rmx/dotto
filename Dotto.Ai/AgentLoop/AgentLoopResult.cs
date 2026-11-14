using Microsoft.Extensions.AI;

namespace Dotto.Ai.AgentLoop;

/// <summary>The finished run: the conversation it produced and why it stopped.</summary>
public sealed record AgentLoopResult(
    IReadOnlyList<ChatMessage> Messages,
    AgentStopReason StopReason,
    int Turns,
    int RefusedCalls)
{
    /// <summary>The last assistant message, which is the run's answer when there is one.</summary>
    public ChatMessage? FinalMessage =>
        Messages.LastOrDefault(message => message.Role == ChatRole.Assistant);

    public string Text => FinalMessage?.Text ?? string.Empty;
}
