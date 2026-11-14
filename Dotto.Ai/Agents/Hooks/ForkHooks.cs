using System.Text;
using System.Xml.Linq;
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
public sealed class ForkHooks(SessionForkFeature feature) : IAgentLoopHooks
{
    /// <summary>Room kept for the notice listing what the fork discarded.</summary>
    private const int NoticeBudget = 4000;

    public HookStep? OnRequest(IReadOnlyAgentRun run, AgentRequest request, CancellationToken ct)
    {
        if (!feature.HasPending)
            return null;

        var sessionId = feature.PendingSessionId!;
        var restored = feature.PendingMessages;
        var currentSystem = run.Messages.FirstOrDefault(message => message.Role == ChatRole.System);
        var notice = BuildNotice(sessionId, feature.Explanation, run.Messages);

        return Hook.Sync(mutable =>
        {
            mutable.ReplaceMessages(Splice(currentSystem, notice, restored));
            feature.Clear();
        });
    }

    private static IEnumerable<ChatMessage> Splice(
        ChatMessage? currentSystem, ChatMessage notice, IEnumerable<ChatMessage> restored)
    {
        if (currentSystem is not null)
            yield return currentSystem;

        yield return notice;

        // The stored system prompt is dropped: the run keeps its own.
        foreach (var message in restored)
        {
            if (message.Role != ChatRole.System)
                yield return message;
        }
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

            listing.Append(new XElement("message",
                new XAttribute("role", message.Role.Value),
                text).ToString()).Append('\n');

            if (listing.Length >= NoticeBudget)
            {
                listing.Append("(earlier messages omitted)\n");
                break;
            }
        }

        var envelope = new XElement("system",
            new XElement("note",
                $"The conversation was replaced with stored session {sessionId} at the user's request."),
            new XElement("replaced",
                listing.Length > 0 ? listing.ToString() : "(nothing of substance)"));

        if (!string.IsNullOrWhiteSpace(explanation))
            envelope.Add(new XElement("explanation", explanation));

        return new ChatMessage(ChatRole.User, envelope.ToString());
    }
}
