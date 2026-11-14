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

    public bool StopRequested { get; set; }

    /// <summary>Set by whichever hook decides why the run ended; the loop only fills it in when nobody did.</summary>
    public AgentStopReason? StopReason { get; set; }

    public void Append(ChatMessage message) => Messages = Messages.Add(message);

    public void AppendRange(IEnumerable<ChatMessage> messages) => Messages = Messages.AddRange(messages);

    /// <summary>Replaces the whole conversation — a fork, or any wholesale rewrite.</summary>
    public void ReplaceMessages(IEnumerable<ChatMessage> messages) =>
        Messages = [.. messages];
}
