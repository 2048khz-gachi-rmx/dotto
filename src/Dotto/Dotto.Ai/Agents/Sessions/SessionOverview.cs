namespace Dotto.Ai.Agents.Sessions;

/// <summary>
/// Everything an overview file states about one run. Filled while the run proceeds (the command
/// handler persists it after the sandbox is gone), so a run that throws still has a record.
/// </summary>
public sealed class SessionOverview
{
    public required string SessionId { get; init; }

    public required ulong CallerId { get; init; }

    public required string CallerName { get; init; }

    public required ulong ChannelId { get; init; }

    public required ulong GuildId { get; init; }

    public required DateTime StartedUtc { get; init; }

    public TimeSpan Duration { get; set; }

    public int Turns { get; set; }

    /// <summary>The user request that started the run.</summary>
    public string Prompt { get; set; } = string.Empty;

    /// <summary>The complete answer, not the excerpt Discord received.</summary>
    public string Answer { get; set; } = string.Empty;

    public SessionOverviewOutcome Outcome { get; set; } = SessionOverviewOutcome.Answered;

    /// <summary>Exception type and message when the run ended by throwing.</summary>
    public string? Error { get; set; }

    /// <summary>The session this run was forked from, if any.</summary>
    public string? SourceSessionId { get; set; }

    /// <summary>
    /// A same-author continuation overwrites the existing overview file for its session id even
    /// when the stored row's original start time drifted from the filename's timestamp.
    /// </summary>
    public bool OverwriteExistingFile { get; set; }

    public IReadOnlyList<string> Warnings { get; set; } = [];

    public IReadOnlyList<SessionOverviewCall> Calls { get; set; } = [];
}

/// <summary>How a run ended, in the overview's own terms rather than the loop's.</summary>
public enum SessionOverviewOutcome
{
    /// <summary>The model answered.</summary>
    Answered,

    /// <summary>Tool calls were refused because the turn budget was spent.</summary>
    TurnLimit,

    /// <summary>The provider failed, or returned no assistant message.</summary>
    ProviderError,

    /// <summary>The caller cancelled the run.</summary>
    Cancelled,

    /// <summary>A hook threw.</summary>
    HookFailure,

    /// <summary>The run threw before reaching any of the above.</summary>
    Failed
}

/// <summary>One tool call as the overview shows it: complete arguments and output, clipped when
/// rendered.</summary>
public sealed record SessionOverviewCall(
    string ToolName,
    string Arguments,
    string Output,
    int Turn,
    bool Failed,
    bool Executed);
