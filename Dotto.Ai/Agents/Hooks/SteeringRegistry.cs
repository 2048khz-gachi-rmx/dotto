using System.Collections.Concurrent;
using Dotto.Ai.AgentLoop;

namespace Dotto.Ai.Agents.Hooks;

/// <summary>
/// Finds the run that is currently in flight in a channel, so a gateway event — which runs in its
/// own DI scope — can hand a message to that run's <see cref="SteeringQueue"/>.
/// <para>
/// Singleton, and the only piece of cross-scope state in the steering path: the queue itself
/// belongs to the run, the registry only points at it while it exists.
/// </para>
/// <para>
/// One run per channel is steering's working assumption: a second concurrent <c>/ai</c> run in the
/// same channel takes the channel's queue over, and the first run stops receiving fresh messages
/// (it keeps whatever it already drained). That is the intended trade — a channel conversation
/// steers the run the user is talking to.
/// </para>
/// </summary>
public sealed class SteeringRegistry
{
    private readonly ConcurrentDictionary<ulong, SteeringQueue> _runs = new();

    /// <summary>Publishes <paramref name="queue"/> for the channel until the returned handle is disposed.</summary>
    public IDisposable Register(ulong channelId, SteeringQueue queue)
    {
        _runs[channelId] = queue;
        return new Registration(this, channelId, queue);
    }

    /// <summary>Adds a participant's message to the channel's run, if one is in flight.</summary>
    public bool TrySteer(ulong channelId, string authorName, string text)
    {
        if (!_runs.TryGetValue(channelId, out var queue))
            return false;

        queue.EnqueueFrom(authorName, text);
        return true;
    }

    private sealed class Registration(SteeringRegistry registry, ulong channelId, SteeringQueue queue)
        : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            // Remove only our queue: a later run that already replaced it must keep steering.
            registry._runs.TryRemove(new KeyValuePair<ulong, SteeringQueue>(channelId, queue));
        }
    }
}
