using Dotto.Ai.Agents.Base;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.Agents.ChatAssistant;

/// <summary>
/// Continuation input for a run triggered by a human reply to a delivered AI answer. The run
/// either continues the source author's transcript (same key) or starts a new transcript owned by
/// the replier, restoring the source conversation and optionally forking the source workspace.
/// </summary>
public sealed class SessionContinuation
{
    /// <summary>Transcript key of the answer being replied to.</summary>
    public required SessionKey SourceKey { get; init; }

    /// <summary>
    /// Target transcript key when already decided (same-author continuation). Null for a
    /// different-author continuation, where the run mints a new id owned by the replier.
    /// </summary>
    public SessionKey? RunKey { get; init; }

    /// <summary>Original creation time of the source row, preserved for same-author updates.</summary>
    public required DateTime OriginalCreatedOn { get; init; }

    /// <summary>Stored conversation with the restore rules applied (no leading system, no dangling call).</summary>
    public required IReadOnlyList<ChatMessage> RestoredMessages { get; init; }

    /// <summary>Sandbox session id to hardlink-fork from, for a different-author continuation.</summary>
    public string? ForkFromSessionId { get; init; }
}
