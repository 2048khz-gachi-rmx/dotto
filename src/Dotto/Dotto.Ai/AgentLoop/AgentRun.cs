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

    /// <summary>
    /// The tool-to-hook channel. The invoker fills this before the run starts (a fork's restored
    /// history, a budget's running total); the loop never looks inside it.
    /// </summary>
    public FeatureCollection Features { get; } = new();

    IFeatureCollection IReadOnlyAgentRun.Features => Features;

    public int Turn { get; internal set; }

    /// <summary>Non-null once the run has been stopped; the first caller wins and it cannot be undone.</summary>
    public AgentStopReason? StopReason { get; private set; }

    public bool StopRequested => StopReason is not null;

    /// <summary>
    /// Set by <see cref="RequestContinue"/>; cleared once a request has been built, so only a
    /// request made after this turn can consume it.
    /// </summary>
    internal bool ContinueRequested { get; set; }

    /// <summary>Ends the run with <paramref name="reason"/> unless something already ended it.</summary>
    public void Stop(AgentStopReason reason) => StopReason ??= reason;

    /// <summary>
    /// Asks for another turn even though the model answered without calling a tool. Rare and
    /// explicit: steering does not use it, because a busy channel must not keep re-prompting the
    /// model after it has finished.
    /// </summary>
    public void RequestContinue() => ContinueRequested = true;

    public void Append(ChatMessage message) => Messages = Messages.Add(message);

    public void AppendRange(IEnumerable<ChatMessage> messages) => Messages = Messages.AddRange(messages);

    /// <summary>Replaces the whole conversation — a fork, or any wholesale rewrite.</summary>
    public void ReplaceMessages(IEnumerable<ChatMessage> messages) =>
        Messages = [.. messages];
}
