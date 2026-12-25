namespace Dotto.Ai.Sandbox;

/// <summary>
/// Per-invocation sandbox: owns the caller's storage and the sandboxd session.
/// </summary>
public interface ISandbox : IAsyncDisposable
{
    /// <summary>
    /// Metadata; set by <see cref="InitializeAsync"/>.
    /// </summary>
    SandboxMetadata Metadata { get; }

    /// <summary>
    /// Started container segment, or <c>null</c> before it is created.
    /// </summary>
    ISandboxContainer? Container { get; }

    /// <summary>
    /// Creates the per-caller storage directory and materializes <see cref="Metadata"/>.
    /// </summary>
    Task<SandboxMetadata> InitializeAsync(
        string sessionId, ulong callerId, CancellationToken ct, string? forkFromSessionId = null);

    /// <summary>
    /// Replaces the running session's <c>/work</c> with a hardlink view of a source session's work,
    /// used when a fork is applied mid-run. Sources that were pruned yield an empty <c>/work</c>.
    /// </summary>
    Task ReplaceWorkFromAsync(string forkFromSessionId, CancellationToken ct) =>
        Task.CompletedTask;

    /// <summary>
    /// Starts the container once and returns it.
    /// </summary>
    Task<ISandboxContainer> EnsureStartedAsync(CancellationToken ct);
}
