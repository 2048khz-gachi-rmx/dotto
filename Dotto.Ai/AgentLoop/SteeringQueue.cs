using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// The default <see cref="ISteeringSource"/>: a thread-safe queue, because messages arrive from
/// a gateway event handler while the run is executing on another thread.
/// </summary>
public sealed class SteeringQueue : ISteeringSource
{
    private readonly ConcurrentQueue<ChatMessage> _pending = new();

    public int Count => _pending.Count;

    public void Enqueue(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        _pending.Enqueue(message);
    }

    /// <summary>Convenience for the common case: a participant's text, attributed in the text itself.</summary>
    public void EnqueueFrom(string authorName, string text) =>
        Enqueue(new ChatMessage(ChatRole.User, $"{authorName}: {text}"));

    public bool TryTake([MaybeNullWhen(false)] out ChatMessage message) =>
        _pending.TryDequeue(out message);
}
