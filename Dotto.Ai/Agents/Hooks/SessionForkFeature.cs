using System.Collections.Immutable;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.Agents.Hooks;

/// <summary>
/// The fork parked by the <c>ForkSession</c> tool and applied by <see cref="ForkHooks"/> at the
/// start of the next turn. Lives on <see cref="AgentLoop.AgentRun.Features"/> so the tool — which
/// cannot see the run — and the hook can share it without an ambient DI scope.
/// </summary>
public sealed class SessionForkFeature
{
    public string? PendingSessionId { get; set; }

    /// <summary>The restored conversation, verbatim, including the stored system message.</summary>
    public ImmutableArray<ChatMessage> PendingMessages { get; set; } = [];

    public string? Explanation { get; set; }

    /// <summary>The session this run has already forked to, if any — a run accepts one fork.</summary>
    public string? AppliedSessionId { get; private set; }

    public bool HasPending => PendingSessionId is not null;

    public bool HasForked => AppliedSessionId is not null;

    public void MarkApplied()
    {
        AppliedSessionId ??= PendingSessionId;
        PendingSessionId = null;
        PendingMessages = [];
        Explanation = null;
    }
}
