using Microsoft.Extensions.AI;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// The loop's extension points. Each method is called <em>synchronously</em> for every hook in
/// registration order, and may return a <see cref="HookStep"/> to be run later, in that same order.
/// <para>
/// The two-phase shape is for overlap, not for observing before and after: a hook that wants to
/// start I/O early starts it in the method body and returns a step that awaits it; a hook that just
/// mutates returns <see cref="Hook.Sync"/>. Observers that need to run before or after other hooks
/// achieve that by their position in the list, not by choosing a phase.
/// </para>
/// <para>
/// A step may rely on every earlier step and on every hook's body, never on a later step: a body
/// that awaits another hook's step deadlocks, because the bodies all run before the steps do.
/// </para>
/// <para>
/// Hooks are called one at a time and steps run one at a time, so a hook may keep per-run state in
/// its own fields — but only if the implementation itself is per-run (scoped or transient). A
/// singleton hook would share that state across concurrent runs. "Parallel" here means the awaits
/// a hook starts in its body overlap; callbacks never run concurrently.
/// </para>
/// <para>
/// A step receives only the run. Per-point payloads (<see cref="AgentRequest"/>,
/// <see cref="AgentToolCall"/>) are captured by the body's closure and mutated in its step —
/// <see cref="Hook.Sync"/> cannot reach them. Treat the payload as read-only in the body for the
/// same reason the run is: later bodies are promised the state as it entered the point.
/// </para>
/// </summary>
public interface IAgentLoopHooks
{
    HookStep? OnRequest(IReadOnlyAgentRun run, AgentRequest request, CancellationToken ct) => null;

    HookStep? OnResponse(IReadOnlyAgentRun run, ChatResponse response, CancellationToken ct) => null;

    HookStep? OnToolCallStarting(IReadOnlyAgentRun run, AgentToolCall call, CancellationToken ct) => null;

    HookStep? OnToolCallCompleted(IReadOnlyAgentRun run, AgentToolCall call, CancellationToken ct) => null;

    HookStep? OnTurnCompleted(IReadOnlyAgentRun run, CancellationToken ct) => null;

    HookStep? OnRunCompleted(IReadOnlyAgentRun run, CancellationToken ct) => null;
}
