namespace Dotto.Ai.Agents.Sessions;

/// <summary>
/// Persists one run's overview to the caller's storage. Called after the sandbox is disposed, so
/// nothing it does can affect the run's answer; every failure is the caller's to log and swallow.
/// </summary>
public interface ISessionOverviewWriter
{
    /// <summary>Writes and prunes. Does nothing when the sandbox (and therefore storage) is off.</summary>
    Task WriteAsync(SessionOverview overview, CancellationToken cancellationToken);
}
