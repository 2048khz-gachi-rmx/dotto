namespace Dotto.Ai.AgentLoop;

/// <summary>
/// One or more hooks failed at a point. Every other hook's step still ran, so the run's state is
/// consistent; the failures are kept together rather than letting the first one hide the rest.
/// </summary>
public sealed class AgentLoopHookException(IReadOnlyList<Exception> failures)
    : Exception(
        $"Agent loop hook failed at {failures.Count} point(s): " +
        string.Join("; ", failures.Select(failure => failure.Message)),
        failures[0])
{
    public IReadOnlyList<Exception> Failures { get; } = failures;
}
