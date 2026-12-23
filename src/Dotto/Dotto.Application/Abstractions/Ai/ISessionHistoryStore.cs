namespace Dotto.Application.Abstractions.Ai;

/// <summary>
/// Stores the conversation of a finished AI run, keyed by its author and short session id.
/// The payload is opaque here: the AI layer owns its format, this layer owns the row.
/// </summary>
public interface ISessionHistoryStore
{
    /// <summary>Whether the author already has a session with this id (id minting avoids collisions).</summary>
    Task<bool> ExistsAsync(ulong authorId, string sessionId, CancellationToken ct = default);

    /// <summary>The stored payload, or null when the author has no such session.</summary>
    Task<string?> LoadAsync(ulong authorId, string sessionId, CancellationToken ct = default);

    /// <summary>
    /// Inserts the session. Returns false without failing the run when the row already exists —
    /// a duplicate id must never overwrite another session.
    /// </summary>
    Task<bool> SaveAsync(
        ulong authorId, string sessionId, string data, DateTime createdOn, CancellationToken ct = default);
}
