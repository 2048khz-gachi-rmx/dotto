using System.Collections.Concurrent;
using System.Xml.Linq;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// Messages that arrived while a run was in flight. The queue knows nothing about the loop: a
/// steering hook drains it in <c>OnTurnCompleted</c> and appends what it finds.
/// </summary>
public sealed class SteeringQueue
{
    private readonly ConcurrentQueue<ChatMessage> _pending = new();

    public int Count => _pending.Count;

    public void Enqueue(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        _pending.Enqueue(message);
    }

    /// <summary>
    /// Convenience for the common case: a participant's message, framed the way the rest of the
    /// conversation frames history (<see cref="ChatRole.User"/> holding a system envelope with an
    /// attributed message), so a steered run reads it as a late-arriving turn input rather than as
    /// a new instruction block.
    /// </summary>
    public void EnqueueFrom(string authorName, string text) =>
        Enqueue(new ChatMessage(ChatRole.User, new XElement(
            "system",
            new XElement("message",
                new XAttribute("user", authorName),
                new XElement("content", text))).ToString()));

    /// <summary>Everything waiting, in arrival order. Delivered as one batch, not one per turn.</summary>
    public IReadOnlyList<ChatMessage> DrainAll()
    {
        var drained = new List<ChatMessage>();
        while (_pending.TryDequeue(out var message))
            drained.Add(message);

        return drained;
    }
}
