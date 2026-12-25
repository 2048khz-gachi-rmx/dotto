namespace Dotto.Domain.Entities;

/// <summary>
/// One stored AI session: the conversation as it was when the run ended, keyed by the author who
/// owns it and the short id the answer carried. Written once per run and only updated in place by
/// same-author continuations of that session — restoring it is what "forking" a session does.
/// </summary>
public record SessionHistory
{
    /// <summary>Discord user the session belongs to; a session is only visible to its author.</summary>
    public required ulong AuthorId { get; init; }

    /// <summary>Six-character base62 id, unique per author.</summary>
    public required string SessionId { get; init; }

    /// <summary>
    /// Serialized conversation (jsonb on PostgreSQL). Same-author continuations replace this in
    /// place through the conditional update guarded by <see cref="CreatedOn"/>.
    /// </summary>
    public required string Data { get; init; }

    /// <summary>
    /// Original creation time, preserved across same-author continuation updates; also the guard
    /// that prevents a stale continuation from overwriting a deleted and reused row.
    /// </summary>
    public required DateTime CreatedOn { get; init; }
}
