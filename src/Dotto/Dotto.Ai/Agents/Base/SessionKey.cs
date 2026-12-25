namespace Dotto.Ai.Agents.Base;

/// <summary>
/// The composite identity of one stored AI transcript: its owner and its six-character session id.
/// </summary>
public readonly record struct SessionKey(ulong OwnerId, string SessionId)
{
    /// <summary>sandboxd session id: <c>{ownerId}-{sessionId}</c>.</summary>
    public string SandboxId => $"{OwnerId}-{SessionId}";

    public override string ToString() => SandboxId;
}
