namespace Dotto.Domain.Entities;

/// <summary>
/// Maps a delivered Discord AI answer message to the stored transcript it was produced by,
/// so a human reply to that message can continue the same conversation.
/// </summary>
public record AiSessionMessage
{
    /// <summary>Discord message id of the delivered AI answer.</summary>
    public required ulong MessageId { get; init; }

    /// <summary>Owner of the transcript the answer was stored under.</summary>
    public required ulong TranscriptOwnerId { get; init; }

    /// <summary>Six-character session id of the transcript the answer was stored under.</summary>
    public required string TranscriptSessionId { get; init; }
}
