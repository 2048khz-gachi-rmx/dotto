using System.Collections.Immutable;
using Dotto.Ai.AgentLoop;
using Dotto.Ai.Agents.Base;
using Dotto.Application.Abstractions.Ai;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.Agents.Hooks;

/// <summary>
/// Writes the run's conversation to the session store once, when the run ends — on failure and
/// cancellation too, since a partial session is still worth restoring.
/// </summary>
public sealed class SessionHistoryHooks(
    ISessionHistoryStore store,
    ulong authorId,
    string sessionId,
    DateTime createdOn) : IAgentLoopHooks
{
    public HookStep? OnRunCompleted(IReadOnlyAgentRun run, CancellationToken ct)
    {
        // A run that never reached the assistant has nothing to restore.
        if (!run.Messages.Any(message => message.Role == ChatRole.Assistant))
            return null;

        ImmutableArray<ChatMessage> messages = run.Messages;
        var data = SessionHistorySerializer.Serialize(messages);

        return Hook.Seq((_, token) =>
            new ValueTask(store.SaveAsync(authorId, sessionId, data, createdOn, token)));
    }
}
