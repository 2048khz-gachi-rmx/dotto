using Microsoft.Extensions.AI;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// Everything a hook does <em>after</em> the point's hooks have all started their work, in
/// registration order. Mutations, logging and throwing belong here — the hook's own method body
/// is only for kicking off background tasks against the state as it entered the point.
/// </summary>
public delegate ValueTask HookStep(AgentRun run, CancellationToken cancellationToken);

/// <summary>Shorthand for the two common shapes a <see cref="HookStep"/> takes.</summary>
public static class Hook
{
    /// <summary>A synchronous mutation; sees every earlier hook's step applied.</summary>
    public static HookStep Sync(Action<AgentRun> mutate) =>
        (run, _) =>
        {
            mutate(run);
            return ValueTask.CompletedTask;
        };

    /// <summary>An asynchronous mutation that starts its work when its turn comes, not earlier.</summary>
    public static HookStep Seq(Func<AgentRun, CancellationToken, ValueTask> mutate) => new(mutate);
}
