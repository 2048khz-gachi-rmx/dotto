using System.Collections.Immutable;
using Dotto.Ai.Agents.Base;
using Dotto.Ai.AgentLoop;
using Dotto.Application.Abstractions.Ai;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Dotto.Ai.Agents.Hooks;

/// <summary>
/// Writes the run's conversation to the session store once, when the run ends — on failure and
/// cancellation too, since a partial session is still worth restoring. Same-author continuations
/// update their existing row in place through the conditional guard.
/// </summary>
public sealed class SessionHistoryHooks(
    ISessionHistoryStore store,
    ulong authorId,
    string sessionId,
    DateTime createdOn,
    ILogger logger,
    DateTime? continuationOriginalCreatedOn = null) : IAgentLoopHooks
{
    public HookStep? OnRunCompleted(IReadOnlyAgentRun run, CancellationToken ct)
    {
        // A run that never reached the assistant has nothing to restore.
        if (!run.Messages.Any(message => message.Role == ChatRole.Assistant))
            return null;

        ImmutableArray<ChatMessage> messages = run.Messages;

        return Hook.Seq(async (_, token) =>
        {
            try
            {
                // Inside the try: a message the JSON contract cannot express must cost the
                // stored row, not turn an answer that already exists into a failed run.
                var data = SessionHistorySerializer.Serialize(messages);
                if (continuationOriginalCreatedOn is { } originalCreatedOn)
                {
                    await store.UpdateContinuationAsync(
                        authorId, sessionId, data, originalCreatedOn, token);
                }
                else
                {
                    await store.SaveAsync(authorId, sessionId, data, createdOn, token);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The answer already exists; a failed write must not turn a good run into a crash.
                logger.LogWarning(
                    exception, "Could not store session {SessionId} of {AuthorId}", sessionId, authorId);
            }
        });
    }
}
