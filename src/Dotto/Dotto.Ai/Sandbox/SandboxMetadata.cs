namespace Dotto.Ai.Sandbox;

/// <summary>
/// Session ID, owning caller, host directory bind-mounted as /storage, and the source session to
/// hardlink-fork /work from when this is a cross-user continuation.
/// </summary>
public sealed record SandboxMetadata(
    string SessionId,
    ulong CallerId,
    string HostStorageDir,
    string? ForkFromSessionId = null);
