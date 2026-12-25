using System.Collections.Immutable;
using System.Text;
using System.Xml.Linq;
using Dotto.Ai.Agents.Base;
using Dotto.Ai.AgentLoop;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.Agents.Hooks;

/// <summary>
/// Applies a fork at the start of the next turn: the conversation becomes the restored session,
/// with the stored system prompt replaced by the current one (a fork is today's run with an older
/// conversation, not an older run) and a notice describing the messages it replaced.
/// <para>
/// Deferred on purpose. The tool runs in the middle of a turn whose assistant message and tool
/// result are already in the conversation; swapping there would leave a dangling tool call. At
/// <c>OnRequest</c> the fork replaces everything, including that exchange, which is what "fork"
/// means.
/// </para>
/// </summary>
public sealed class ForkHooks(
    SessionForkFeature feature,
    Func<string, CancellationToken, Task>? restoreWork = null) : IAgentLoopHooks
{
    /// <summary>Room kept for the notice listing what the fork discarded.</summary>
    private const int NoticeBudget = 4000;

    /// <summary>Marked at the point the listing was cut, which is always its newest end.</summary>
    private const string OmittedMarker = "(later messages omitted)";

    public HookStep? OnRequest(IReadOnlyAgentRun run, AgentRequest request, CancellationToken ct)
    {
        if (!feature.HasPending)
            return null;

        var sessionId = feature.PendingSessionId!;
        var restored = feature.PendingMessages;
        var currentSystem = run.Messages.FirstOrDefault(message => message.Role == ChatRole.System);
        var notice = BuildNotice(sessionId, feature.Explanation, run.Messages);
        var workTask = restoreWork?.Invoke(sessionId, ct);

        return async (mutable, token) =>
        {
            if (workTask is not null)
                await workTask;

            mutable.ReplaceMessages(Splice(currentSystem, notice, restored));
            feature.MarkApplied();
        };
    }

    private static IEnumerable<ChatMessage> Splice(
        ChatMessage? currentSystem, ChatMessage notice, ImmutableArray<ChatMessage> restored)
    {
        if (currentSystem is not null)
            yield return currentSystem;

        // Restored history drops the stored leading system prompt (this run keeps its own) and a
        // trailing unanswered tool call; later system messages remain part of what the provider saw.
        foreach (var message in StoredConversation.Restore(restored))
            yield return message;

        // After the restored history: it describes the messages this run had before the fork.
        yield return notice;
    }

    /// <summary>
    /// A user-role message (never a system message mid-conversation) holding the same envelope the
    /// rest of the history uses, listing what the model saw before the fork.
    /// </summary>
    private static ChatMessage BuildNotice(
        string sessionId, string? explanation, IEnumerable<ChatMessage> replaced)
    {
        var listing = new StringBuilder();
        foreach (var message in replaced)
        {
            var text = message.Text;
            if (string.IsNullOrWhiteSpace(text))
                continue;

            var element = new XElement("message",
                new XAttribute("role", message.Role.Value),
                text).ToString();

            // Stop before overrunning the budget, and say which end was cut: the list runs oldest
            // to newest, so what is missing is the tail.
            if (listing.Length + element.Length + OmittedMarker.Length > NoticeBudget)
            {
                listing.Append(OmittedMarker).Append('\n');
                break;
            }

            listing.Append(element).Append('\n');
        }

        var envelope = new XElement("system",
            new XElement("note",
                $"The conversation was replaced with stored session {sessionId} at the user's request."),
            new XElement("sandbox",
                "The sandbox /work/ was replaced with a hardlink view of the stored session's files. " +
                "If that workspace was pruned, /work/ is empty; check with ls rather than assuming " +
                "files exist. /storage/ is shared across your sessions."),
            new XElement("replaced",
                listing.Length > 0 ? listing.ToString() : "(nothing of substance)"));

        if (!string.IsNullOrWhiteSpace(explanation))
            envelope.Add(new XElement("explanation", explanation));

        return new ChatMessage(ChatRole.User, envelope.ToString());
    }
}
