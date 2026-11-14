namespace Dotto.Ai.AgentLoop;

/// <summary>Why a run stopped, from the loop's point of view.</summary>
public enum AgentStopReason
{
    /// <summary>The model answered without asking for further tools.</summary>
    Answered,

    /// <summary>The turn budget was spent, so calls were refused. May still end with an answer.</summary>
    TurnLimit,

    /// <summary>The provider reported an error, or produced no assistant message at all.</summary>
    ProviderError,

    /// <summary>The caller cancelled the run. Any partial assistant message is kept.</summary>
    Cancelled,

    /// <summary>A hook failed; the exception still propagates after cleanup.</summary>
    HookFailure
}
