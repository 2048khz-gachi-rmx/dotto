using System.Collections.Immutable;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// The run as a hook sees it before any of the point's steps have run: readable, never writable.
/// A hook that needs to change something returns a <see cref="HookStep"/>, which receives the
/// mutable <see cref="AgentRun"/>.
/// <para>
/// Read-only, not immutable: the values here are live. A background task that starts in the hook
/// body must take what it needs before its first <c>await</c> — message objects are still mutable
/// and <see cref="AgentRun.Options"/> is still a live object. The message <em>list</em> is a
/// snapshot (see <see cref="AgentRun.Messages"/>), so iterating it later is safe.
/// </para>
/// </summary>
public interface IReadOnlyAgentRun
{
    ImmutableArray<ChatMessage> Messages { get; }

    IReadOnlyList<AgentTool> Tools { get; }

    ChatOptions? Options { get; }

    /// <summary>
    /// Per-run features shared with tools, readable here and writable only through a
    /// <see cref="HookStep"/>. A tool reaches the same instance by closing over the run when it is
    /// built, which is why the invoker builds tools per run.
    /// </summary>
    IFeatureCollection Features { get; }

    /// <summary>Requests made so far, counting the one this point belongs to.</summary>
    int Turn { get; }

    /// <summary>Non-null once the run has been stopped by a hook or by the loop.</summary>
    AgentStopReason? StopReason { get; }

    bool StopRequested => StopReason is not null;
}
