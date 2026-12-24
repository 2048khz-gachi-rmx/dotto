using System.Collections.Immutable;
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

        return Hook.Sync(mutable =>
        {
            mutable.ReplaceMessages(Splice(currentSystem, notice, restored));
            feature.MarkApplied();
        });
    }

    private static IEnumerable<ChatMessage> Splice(
        ChatMessage? currentSystem, ChatMessage notice, ImmutableArray<ChatMessage> restored)
    {
        if (currentSystem is not null)
            yield return currentSystem;

        // Only the stored leading system prompt is dropped — the run keeps its own. A later
        // system message in stored history is part of what the provider originally saw.
        var history = restored.Length > 0 && restored[0].Role == ChatRole.System
            ? restored[1..]
            : restored;

        // A run stored mid-batch ends with an assistant message asking for tools that never ran;
        // restoring it would send a request with a dangling call, which the provider rejects.
        if (history.Length > 0
            && history[^1].Role == ChatRole.Assistant
            && history[^1].Contents.OfType<FunctionCallContent>().Any())
        {
            history = history[..^1];
        }

        foreach (var message in history)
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
                "The sandbox is still this run's: /work/ from the earlier session was wiped when that " +
                "session ended, and only /storage/ persists, so files under /work/ mentioned in the " +
                "restored history no longer exist unless recreated. Check with ls or recreate them " +
                "instead of assuming they are there."),
            new XElement("replaced",
                listing.Length > 0 ? listing.ToString() : "(nothing of substance)"));

        if (!string.IsNullOrWhiteSpace(explanation))
            envelope.Add(new XElement("explanation", explanation));

        return new ChatMessage(ChatRole.User, envelope.ToString());
    }
}
