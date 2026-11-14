using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// Where messages that arrive while a run is in flight wait until the loop can deliver them.
/// The loop takes at most one per turn, after that turn's tool results and before the next
/// request, so a burst of messages is delivered over several turns instead of all at once.
/// </summary>
public interface ISteeringSource
{
    /// <summary>Takes the next pending message, or returns <c>false</c> when none is waiting.</summary>
    bool TryTake([MaybeNullWhen(false)] out ChatMessage message);
}
