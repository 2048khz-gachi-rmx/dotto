using System.Collections.Concurrent;
using Dotto.Ai.AgentLoop;

namespace Dotto.Ai.Agents.Hooks;

/// <summary>
/// Finds the runs currently in flight in a channel, so a gateway event — which runs in its own DI
/// scope — can hand a message to each run's <see cref="SteeringQueue"/>.
/// <para>
/// Singleton, and the only piece of cross-scope state in the steering path: the queues belong to
/// the runs, the registry only points at them while they exist. Every run in the channel receives
/// the message: two people invoking <c>/ai</c> at once share the channel's conversation, and
/// silently steering only one of them would be arbitrary.
/// </para>
/// </summary>
public sealed class SteeringRegistry
{
    private readonly ConcurrentDictionary<ulong, Channel> _channels = new();

    /// <summary>Publishes <paramref name="queue"/> for the channel until the returned handle is disposed.</summary>
    public IDisposable Register(ulong channelId, SteeringQueue queue)
    {
        var channel = _channels.GetOrAdd(channelId, _ => new Channel());
        var node = channel.Add(queue);
        return new Registration(this, channelId, channel, node);
    }

    /// <summary>Adds a participant's message to every run in the channel; false when none is running.</summary>
    public bool TrySteer(ulong channelId, string authorName, string text)
    {
        if (!_channels.TryGetValue(channelId, out var channel))
            return false;

        var queues = channel.Snapshot();
        if (queues.Length == 0)
            return false;

        foreach (var queue in queues)
            queue.EnqueueFrom(authorName, text);

        return true;
    }

    private void Remove(ulong channelId, Channel channel, LinkedListNode<SteeringQueue> node)
    {
        if (channel.Remove(node))
            _channels.TryRemove(new KeyValuePair<ulong, Channel>(channelId, channel));
    }

    private sealed class Channel
    {
        private readonly LinkedList<SteeringQueue> _queues = [];

        public LinkedListNode<SteeringQueue> Add(SteeringQueue queue)
        {
            lock (_queues)
                return _queues.AddLast(queue);
        }

        public SteeringQueue[] Snapshot()
        {
            lock (_queues)
                return [.. _queues];
        }

        public bool Remove(LinkedListNode<SteeringQueue> node)
        {
            lock (_queues)
            {
                _queues.Remove(node);
                return _queues.Count == 0;
            }
        }
    }

    private sealed class Registration(
        SteeringRegistry registry, ulong channelId, Channel channel, LinkedListNode<SteeringQueue> node)
        : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                registry.Remove(channelId, channel, node);
        }
    }
}
