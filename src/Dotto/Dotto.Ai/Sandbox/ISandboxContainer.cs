namespace Dotto.Ai.Sandbox;

/// <summary>
/// Execution and file streaming through sandboxd. Implementations talk to the
/// sidecar; no in-sandbox control plane exists.
/// </summary>
public interface ISandboxContainer
{
    string ContainerId { get; }

    /// <summary>
    /// Executes a shell command in the sandbox via sandboxd.
    /// </summary>
    Task<SandboxExecuteResult> ExecuteAsync(
        string command,
        string cwd = "",
        string timeout = "",
        CancellationToken ct = default);

    /// <summary>
    /// Streams a file out of the sandbox. The returned stream stays open until
    /// disposal and must be consumed before the container is stopped.
    /// </summary>
    Task<SandboxFile> GetFileAsync(string sandboxPath, CancellationToken ct);

    /// <summary>
    /// Streams a file into the sandbox. When <paramref name="dedupe"/> is set
    /// sandboxd appends a numeric suffix on collision; the effective sandbox
    /// path is returned.
    /// </summary>
    Task<string> PutFileAsync(
        string sandboxPath,
        Stream content,
        long length,
        bool dedupe,
        CancellationToken ct);
}
