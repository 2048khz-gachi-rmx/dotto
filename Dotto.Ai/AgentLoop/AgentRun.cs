using System.Collections.Immutable;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// Per-run state, owned by the invoker and mutated exclusively through <see cref="HookStep"/>s.
/// <para>
/// <see cref="Messages"/> is an immutable array for a reason: a hook may start async work against
/// the run before any step runs, and an enumerate-while-modified race between that task and a later
/// step's append is the one failure mode this design cannot catch at compile time. Appending swaps
/// the array, so a task that captured the old value keeps reading a consistent snapshot.
/// </para>
/// </summary>
public sealed class AgentRun : IReadOnlyAgentRun
{
    public ImmutableArray<ChatMessage> Messages { get; set; } = [];

    public IReadOnlyList<AgentTool> Tools { get; set; } = [];

    public ChatOptions? Options { get; init; }

    public int Turn { get; internal set; }

    /// <summary>Non-null once the run has been stopped; the first caller wins and it cannot be undone.</summary>
    public AgentStopReason? StopReason { get; private set; }

    public bool StopRequested => StopReason is not null;

    /// <summary>
    /// Whether anything was added since the turn's request went out (steering). The loop uses this
    /// instead of comparing message counts, so a hook that compacts history cannot hide an injected
    /// message from the continue decision.
    /// </summary>
    internal bool ContinueRequested { get; set; }

    /// <summary>Ends the run with <paramref name="reason"/> unless something already ended it.</summary>
    public void Stop(AgentStopReason reason) => StopReason ??= reason;

    /// <summary>Asks for another turn, for messages that are not appended with <see cref="Inject"/>.</summary>
    public void RequestContinue() => ContinueRequested = true;

    public void Append(ChatMessage message) => Messages = Messages.Add(message);

    public void AppendRange(IEnumerable<ChatMessage> messages) => Messages = Messages.AddRange(messages);

    /// <summary>Appends input that arrived mid-run and keeps the loop going so it gets answered.</summary>
    public void Inject(ChatMessage message)
    {
        Append(message);
        RequestContinue();
    }

    /// <summary>
    /// Injects several messages (a steering burst) in one turn. An empty batch is a no-op: a
    /// steering hook drains every turn, and an empty drain must not keep the loop alive.
    /// </summary>
    public void InjectRange(IEnumerable<ChatMessage> messages)
    {
        var batch = messages as IReadOnlyCollection<ChatMessage> ?? messages.ToArray();
        if (batch.Count == 0)
            return;

        AppendRange(batch);
        RequestContinue();
    }

    /// <summary>Replaces the whole conversation — a fork, or any wholesale rewrite.</summary>
    public void ReplaceMessages(IEnumerable<ChatMessage> messages) =>
        Messages = [.. messages];
}
