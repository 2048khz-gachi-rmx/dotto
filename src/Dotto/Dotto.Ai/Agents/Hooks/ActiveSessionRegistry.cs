using System.Collections.Concurrent;
using Dotto.Ai.Agents.Base;

namespace Dotto.Ai.Agents.Hooks;

/// <summary>
/// Tracks which transcript keys currently have a run in flight or an id reservation. Singleton
/// because gateway events run in their own DI scopes; one run per <c>(ownerId, sessionId)</c> key
/// is allowed at a time.
/// </summary>
public sealed class ActiveSessionRegistry
{
    private readonly ConcurrentDictionary<SessionKey, byte> _active = new();

    /// <summary>Atomically claims a key. False when a run or reservation already holds it.</summary>
    public bool TryClaim(ulong ownerId, string sessionId) =>
        _active.TryAdd(new SessionKey(ownerId, sessionId), 0);

    /// <summary>Atomically claims a key. False when a run or reservation already holds it.</summary>
    public bool TryClaim(SessionKey key) => _active.TryAdd(key, 0);

    /// <summary>Releases a claim. Idempotent.</summary>
    public void Release(ulong ownerId, string sessionId) => _active.TryRemove(new SessionKey(ownerId, sessionId), out _);

    /// <summary>Releases a claim. Idempotent.</summary>
    public void Release(SessionKey key) => _active.TryRemove(key, out _);

    /// <summary>Whether a run or reservation currently holds the key.</summary>
    public bool IsActive(ulong ownerId, string sessionId) =>
        _active.ContainsKey(new SessionKey(ownerId, sessionId));

    /// <summary>Whether a run or reservation currently holds the key.</summary>
    public bool IsActive(SessionKey key) => _active.ContainsKey(key);

    /// <summary>Snapshot of currently claimed keys (test/diagnostic seam).</summary>
    internal IReadOnlyCollection<SessionKey> ActiveKeys => [.. _active.Keys];
}
