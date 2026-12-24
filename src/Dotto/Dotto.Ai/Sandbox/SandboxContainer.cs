namespace Dotto.Ai.Sandbox;

/// <summary>
/// The lazily-started container segment of a sandbox session. Delegates every
/// operation to sandboxd; the bot holds no Docker API client.
/// </summary>
public sealed class SandboxContainer(
    SandboxDaemonClient daemon,
    string sessionId,
    string containerId) : ISandboxContainer
{
    public string ContainerId { get; } = containerId;

    public string SessionId { get; } = sessionId;

    public Task<SandboxExecuteResult> ExecuteAsync(
        string command,
        string cwd = "",
        string timeout = "",
        CancellationToken ct = default)
        => daemon.ExecuteAsync(SessionId, command, cwd, timeout, ct);

    public Task<SandboxFile> GetFileAsync(string sandboxPath, CancellationToken ct)
        => daemon.GetFileAsync(SessionId, sandboxPath, ct);

    public Task<string> PutFileAsync(
        string sandboxPath,
        Stream content,
        long length,
        bool dedupe,
        CancellationToken ct)
        => daemon.PutFileAsync(SessionId, sandboxPath, content, length, dedupe, ct);
}

/// <summary>The parsed result of a <c>POST /sessions/{id}/execute</c> call.</summary>
public sealed record SandboxExecuteResult(int ExitCode, string Stdout, string Stderr);

/// <summary>A file streamed out of the sandbox, with the length sandboxd announced.</summary>
public sealed record SandboxFile(Stream Stream, long Length);

/// <summary>Thrown when sandboxd returns a non-success HTTP status.</summary>
public sealed class SandboxHttpException(int statusCode, string body)
    : Exception($"Sandbox error (HTTP {statusCode}): {body}")
{
    public int StatusCode { get; } = statusCode;
}
