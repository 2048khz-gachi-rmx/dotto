using Dotto.Ai.Agents.Sessions;
using Dotto.Ai.Settings;
using Dotto.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dotto.Ai.Sandbox;

/// <summary>
/// Scoped sandbox for one invocation: caller storage provisioning, lazy
/// container start through sandboxd, dispose-driven teardown.
/// </summary>
internal sealed class Sandbox(IOptions<SandboxOptions> options,
    ILogger<Sandbox> logger,
    SandboxDaemonClient daemon)
    : ISandbox, IDisposable
{
    private readonly SandboxOptions _options = options.Value;
    private readonly SemaphoreSlim _lifecycleGate = new(1);

    private SandboxMetadata? _metadata;
    private bool _containerStarted;
    private bool _disposed;

    public SandboxMetadata Metadata
    {
        get
        {
            ThrowIfDisabled();
            return _metadata
                ?? throw new InvalidOperationException("Sandbox is not initialized. Call InitializeAsync first.");
        }
    }

    public ISandboxContainer? Container { get; private set; }

    public async Task<SandboxMetadata> InitializeAsync(
        string sessionId, ulong callerId, CancellationToken ct, string? forkFromSessionId = null)
    {
        ThrowIfDisabled();

        await using var _ = await _lifecycleGate.CaptureWaitAsync(ct);
        ThrowIfDisposed();

        if (_metadata != null)
            return _metadata;

        var storageDir = Path.Combine(_options.StorageBasePath, callerId.ToString());
        Directory.CreateDirectory(storageDir);

        // Bot is root, sandbox is non-root: widen perms so the sandbox can write here.
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(storageDir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        }

        _metadata = new SandboxMetadata(sessionId, callerId, storageDir, forkFromSessionId);

        SessionOverviewDirectory.Ensure(storageDir);

        logger.LogInformation(
            "Initialized session {SessionId} for caller {CallerId} (storage: {Path})",
            sessionId, callerId, _metadata.HostStorageDir);
        return _metadata;
    }

    public async Task<ISandboxContainer> EnsureStartedAsync(CancellationToken ct)
    {
        ThrowIfDisabled();

        await using var _ = await _lifecycleGate.CaptureWaitAsync(ct);
        ThrowIfDisposed();

        if (Container != null)
            return Container;

        var meta = Metadata;

        try
        {
            var containerId = await daemon.EnsureAsync(
                meta.SessionId,
                meta.CallerId,
                _options.ContainerStartTimeout,
                ct,
                meta.ForkFromSessionId);

            _containerStarted = true;
            Container = new SandboxContainer(daemon, meta.SessionId, containerId);

            logger.LogInformation(
                "Sandbox ready for session {SessionId} (container: {ContainerId})",
                meta.SessionId, containerId);
            return Container;
        }
        catch (SandboxHttpException exception) when (exception.StatusCode == 409)
        {
            // Busy means the source session (or our own key) is already in use; sandboxd refused
            // before starting anything. Disposing by session id here could tear down a target
            // that is legitimately running, so surface the conflict as-is.
            throw;
        }
        catch
        {
            // sandboxd cleans up a container it failed to start; if the failure
            // was on the client side (timeout/disconnect), the container may have
            // been created anyway. Dispose by session id so nothing lingers until
            // the reaper notices.
            await TryDisposeAsync(meta.SessionId);
            throw;
        }
    }

    public async Task ReplaceWorkFromAsync(string forkFromSessionId, CancellationToken ct)
    {
        ThrowIfDisabled();

        await using var _ = await _lifecycleGate.CaptureWaitAsync(ct);
        ThrowIfDisposed();

        var meta = Metadata;
        await daemon.EnsureAsync(
            meta.SessionId, meta.CallerId, _options.ContainerStartTimeout, ct, forkFromSessionId);
    }

    /// <summary>Stops the container through sandboxd. Idempotent.</summary>
    public async ValueTask DisposeAsync()
    {
        await using var _ = await _lifecycleGate.CaptureWaitAsync();

        if (_disposed)
            return;

        _disposed = true;

        if (_containerStarted && _metadata != null)
            await TryDisposeAsync(_metadata.SessionId);
    }

    /// <summary>Blocking fallback for synchronously-disposed scopes.</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private async Task TryDisposeAsync(string sessionId)
    {
        try
        {
            await daemon.DisposeAsync(sessionId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to dispose sandbox container for session {SessionId}", sessionId);
        }
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(_disposed, typeof(Sandbox));

    private void ThrowIfDisabled()
    {
        if (!_options.Enabled)
            throw new SandboxDisabledException();
    }
}
