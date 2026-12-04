using Dotto.Ai.AgentLoop;

namespace Dotto.Ai.Agents.Hooks;

/// <summary>
/// Delivers messages that arrived while a run was in flight, at the start of the next turn.
/// <para>
/// Steering never forces a turn: it shapes a request that is already going to happen (the model
/// called tools, so there is another turn). A message that arrives after the model answered waits
/// for the next invocation — otherwise a busy channel would keep re-prompting the model in a loop.
/// </para>
/// </summary>
public sealed class SteeringHooks(SteeringQueue queue) : IAgentLoopHooks
{
    public HookStep? OnRequest(IReadOnlyAgentRun run, AgentRequest request, CancellationToken ct) =>
        // Drained in the step, not the body: anything that arrives between the two phases is
        // still delivered to this request rather than to a turn that may never happen.
        Hook.Sync(mutable => mutable.AppendRange(queue.DrainAll()));
}
