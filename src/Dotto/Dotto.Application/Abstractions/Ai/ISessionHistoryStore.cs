namespace Dotto.Application.Abstractions.Ai;

/// <summary>One stored AI session as loaded for a continuation or fork.</summary>
public sealed record StoredSessionHistory(
    ulong AuthorId,
    string SessionId,
    string Data,
    DateTime CreatedOn);

/// <summary>
/// Stores the conversation of a finished AI run, keyed by its author and short session id.
/// The payload is opaque here: the AI layer owns its format, this layer owns the row.
/// </summary>
public interface ISessionHistoryStore
{
    /// <summary>Whether the author already has a session with this id (id minting avoids collisions).</summary>
    Task<bool> ExistsAsync(ulong authorId, string sessionId, CancellationToken ct = default);

    /// <summary>The stored session including its transcript key and creation time, or null when absent.</summary>
    Task<StoredSessionHistory?> LoadAsync(ulong authorId, string sessionId, CancellationToken ct = default);

    /// <summary>
    /// Inserts the session. Returns false without failing the run when the row already exists —
    /// a duplicate id must never overwrite another session.
    /// </summary>
    Task<bool> SaveAsync(
        ulong authorId, string sessionId, string data, DateTime createdOn, CancellationToken ct = default);

    /// <summary>
    /// Replaces the data of an existing row only while its creation time still equals
    /// <paramref name="originalCreatedOn"/>. Used by same-author continuations so a row that was
    /// deleted and reused by another run is never overwritten.
    /// </summary>
    Task<bool> UpdateContinuationAsync(
        ulong authorId,
        string sessionId,
        string data,
        DateTime originalCreatedOn,
        CancellationToken ct = default);
}
