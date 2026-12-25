namespace Dotto.Application.Abstractions.Ai;

/// <summary>The transcript key a delivered AI answer message maps to.</summary>
public sealed record SessionMessageMapping(ulong TranscriptOwnerId, string TranscriptSessionId);

/// <summary>
/// Maps delivered Discord AI answers to the stored transcript they belong to. Recording is
/// best-effort: a failed mapping write is logged and never fails the delivery that produced it.
/// </summary>
public interface ISessionMessageStore
{
    /// <summary>Records a mapping. Duplicate message ids are ignored; failures are logged, not thrown.</summary>
    Task RecordAsync(
        ulong messageId,
        ulong transcriptOwnerId,
        string transcriptSessionId,
        CancellationToken ct = default);

    /// <summary>The mapped transcript key, or null when the message is not a recorded AI answer.</summary>
    Task<SessionMessageMapping?> FindAsync(ulong messageId, CancellationToken ct = default);
}
