using System.ComponentModel;
using System.Reflection;
using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.Hooks;
using Dotto.Ai.AgentLoop;
using Dotto.Application.Abstractions.Ai;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.Tools;

/// <summary>
/// The model-facing half of a fork. It only validates and parks the restored conversation; the
/// swap happens in <see cref="ForkHooks"/> at the start of the next turn.
/// <para>
/// Built per run rather than resolved from the container: it needs the run's feature, and the run
/// does not exist when the scope is created. Available even with the sandbox disabled — it is a
/// database-backed tool, not a process.
/// </para>
/// </summary>
internal sealed class ForkSessionTool(
    SessionForkFeature feature,
    ISessionHistoryStore store,
    ulong authorId)
{
    private static readonly MethodInfo ForkMethod =
        typeof(ForkSessionTool).GetMethod(nameof(ForkSession))!;

    public static AIFunction Create(
        SessionForkFeature feature, ISessionHistoryStore store, ulong authorId) =>
        AIFunctionFactory.Create(
            ForkMethod,
            new ForkSessionTool(feature, store, authorId),
            new AIFunctionFactoryOptions { Name = nameof(ForkSession), ExcludeResultSchema = true });

    [Description(
        "Replace this conversation with the stored history of one of your earlier sessions. " +
        "Use it when the user asks to continue or resume an earlier session. Everything this run " +
        "produced is discarded — only the stored session and a notice of these messages remain — " +
        "and the swap happens at the start of your next turn. This run's /work/ is replaced with a " +
        "hardlink view of the stored session's files (empty if that workspace was pruned); /storage/ " +
        "is shared across your sessions.")]
    public async Task<string> ForkSession(
        [Description("The six-character session id from the earlier answer's footer.")]
        string sessionId,
        [Description("Optional note to your future self explaining why the session was forked.")]
        string? explanation = null,
        CancellationToken cancellationToken = default)
    {
        if (feature.HasForked)
            return "This run has already forked a session; a run accepts only one fork.";

        if (feature.HasPending)
            return "A session has already been forked in this run; the conversation will be replaced " +
                   "at the start of the next turn.";

        sessionId = sessionId.Trim();
        if (sessionId.Length != SessionIds.Length)
            return $"`{sessionId}` is not a session id; ids are {SessionIds.Length} characters.";

        StoredSessionHistory? stored;
        try
        {
            stored = await store.LoadAsync(authorId, sessionId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return $"Could not read stored sessions: {exception.Message}";
        }

        if (stored is null)
            return $"No stored session `{sessionId}` for this user.";

        if (!SessionHistorySerializer.TryDeserialize(stored.Data, out var messages))
            return $"Stored session `{sessionId}` could not be read back; nothing was restored.";

        feature.PendingSessionId = sessionId;
        feature.PendingMessages = messages;
        feature.Explanation = explanation;

        return $"Forking session `{sessionId}`. The conversation is replaced at the start of your " +
               "next turn; the messages from this run are listed in the notice that replaces them.";
    }
}
