using System.Globalization;
using System.Text;
using Dotto.Ai.Mcp;
using Dotto.Ai.Tools;

namespace Dotto.Ai.Agents.Base;

/// <summary>
/// Per-run record of tool calls: what the agent did, whether it failed, how much of the
/// turn budget was used, and what (if anything) the user should be told about it.
/// Created by the caller before the run and shared with the tool wrapper through
/// <see cref="AgentContext.Progress"/>.
/// </summary>
public sealed class AgentProgress(int maxTurns)
{
    /// <summary>Characters kept from a tool argument in the activity line and transcript.</summary>
    public const int ArgumentPreviewLength = 120;

    /// <summary>Characters kept from a tool result in the activity line and transcript.</summary>
    public const int ResultPreviewLength = 180;

    /// <summary>Appended when a preview had to be cut.</summary>
    public const char TruncationMarker = '…';

    /// <summary>How many recent calls the live activity line shows.</summary>
    public const int ActivityLines = 5;

    /// <summary>Default character budget for the transcript block.</summary>
    public const int TranscriptBudget = 1200;

    public const string ApproachingLimitWarning =
        "Turn limit warning: you are approaching the tool-call limit for this run. " +
        "Start wrapping up and prepare to answer with the information you have.";

    public const string LastTurnWarning =
        "Turn limit warning: this is your last turn. " +
        "Respond now with the information you have; further tool calls will be refused.";

    public const string TurnLimitNotice =
        "Turn limit reached: no further tool calls will be executed. " +
        "Answer now with the information you have.";

    private readonly object _gate = new();
    private readonly List<ToolCall> _calls = [];
    private readonly List<string> _warnings = [];
    private int _turn;

    /// <summary>Maximum number of turns (model responses) this run may use to call tools.</summary>
    public int MaxTurns { get; } = Math.Max(1, maxTurns);

    /// <summary>Raised whenever a call starts, completes or is refused.</summary>
    public event Action? Changed;

    /// <summary>
    /// The model response currently being produced. Tools run inside the turn that asked for
    /// them, so every call the model requested in one response shares a turn number. A run
    /// without a tracking chat client (unit tests, direct invocation) counts as turn one.
    /// </summary>
    public int Turns
    {
        get
        {
            lock (_gate)
                return _turn == 0 ? 1 : _turn;
        }
    }

    /// <summary>Called by the chat client before each model request; returns the new turn.</summary>
    public int BeginTurn()
    {
        int turn;
        lock (_gate)
            turn = ++_turn;

        Changed?.Invoke();
        return turn;
    }

    /// <summary>Tool calls the run was asked to make after the budget was exhausted.</summary>
    public int RefusedCalls
    {
        get
        {
            lock (_gate)
                return _calls.Count(call => !call.Executed);
        }
    }

    /// <summary>Executed tool calls (a turn may contain several).</summary>
    public int CallCount
    {
        get
        {
            lock (_gate)
                return _calls.Count(call => call.Executed);
        }
    }

    public IReadOnlyList<ToolCall> Calls
    {
        get
        {
            lock (_gate)
                return _calls.ToArray();
        }
    }

    public IReadOnlyList<string> Warnings
    {
        get
        {
            lock (_gate)
                return _warnings.ToArray();
        }
    }

    /// <summary>
    /// Records a call as started. Returns <c>null</c> when the turn budget is exhausted,
    /// in which case the caller must refuse the call instead of executing it. Every call in a
    /// turn is allowed, however many the model asks for, until the turn itself is past the limit.
    /// A call that is <paramref name="exemptFromTurnLimit"/> always executes: delivery tools must
    /// not lose a file the model already produced.
    /// </summary>
    public ToolCall? StartCall(
        string toolName,
        string argumentPreview,
        string? arguments = null,
        bool exemptFromTurnLimit = false)
    {
        ToolCall call;
        lock (_gate)
        {
            var turn = _turn == 0 ? 1 : _turn;
            call = turn > MaxTurns && !exemptFromTurnLimit
                ? ToolCall.Refused(toolName, argumentPreview, arguments, TurnLimitNotice)
                : ToolCall.Pending(toolName, argumentPreview, arguments, turn);

            _calls.Add(call);
        }

        Changed?.Invoke();
        return call.Executed ? call : null;
    }

    /// <summary>
    /// Records the outcome of a call and returns the turn-limit warning that must be
    /// prepended to the tool result (empty when none applies). The warning is emitted once per
    /// turn, on the first call to complete in it.
    /// </summary>
    public string CompleteCall(ToolCall call, IToolResult? result)
    {
        string? warning;
        lock (_gate)
        {
            call.Result = result;
            call.Completed = true;

            warning = call.Executed ? SelectWarning(call.Turn, MaxTurns) : null;
            if (warning != null && _warnings.Contains(warning))
                warning = null;
            else if (warning != null)
                _warnings.Add(warning);
        }

        Changed?.Invoke();
        return warning ?? string.Empty;
    }

    /// <summary>
    /// Whether the final answer should carry the tool transcript. Unset means the turn
    /// limit, so only runs that spent their whole budget dump their history.
    /// </summary>
    public bool ShouldShowTranscript(int? transcriptTurns, bool verbose) =>
        verbose || Turns >= (transcriptTurns ?? MaxTurns);

    /// <summary>
    /// Renders the newest calls as the live activity line. Pending calls have no result part.
    /// </summary>
    public static string RenderActivity(IEnumerable<ToolCall> calls, int maxLines = ActivityLines) =>
        string.Join('\n', calls.TakeLast(Math.Max(1, maxLines)).Select(RenderLine));

    /// <summary>An activity line: subtext, so it reads as dimmed chatter above the answer.</summary>
    public static string RenderLine(ToolCall call) => "-# " + RenderCore(call);

    /// <summary>
    /// The call without its subtext marker, for lists that already supply their own bullet
    /// (a <c>-#</c> only renders as subtext at the start of a line).
    /// </summary>
    private static string RenderCore(ToolCall call)
    {
        var line = $"{McpToolNameMapper.DisplayName(call.ToolName)}: {Code(call.ArgumentPreview)}";
        if (call is not { Completed: true, Result: { } result })
            return line;

        var rendered = RenderResult(result);
        return rendered.Length == 0 ? line : $"{line} **#>** {rendered}";
    }

    /// <summary>
    /// Formats a result for the activity line: the exit status when it was non-zero, then the
    /// stream worth showing or the tool's own text, both as inline code.
    /// </summary>
    private static string RenderResult(IToolResult result)
    {
        if (result is CommandToolResult command)
        {
            var status = command.ExitCode != 0 ? $"[{command.ExitCode}] " : string.Empty;
            var output = Preview(command.Output, ResultPreviewLength);

            return status + (output.Length > 0 ? Code(output) : string.Empty);
        }

        var text = Preview(result.Text, ResultPreviewLength);
        return text.Length > 0 ? Code(text) : string.Empty;
    }

    /// <summary>
    /// Wraps text in an inline code span so tool arguments and output render verbatim.
    /// Discord neither nests nor escapes backticks inside a span, so a literal backtick is
    /// swapped for a visually similar grave accent instead of breaking the formatting.
    /// </summary>
    public static string Code(string text) => $"`{text.Replace('`', 'ˋ')}`";

    /// <summary>
    /// Collapses whitespace and truncates to <paramref name="maxLength"/> characters
    /// (plus a truncation marker) so a preview always stays on one line.
    /// </summary>
    public static string Preview(string? text, int maxLength = ArgumentPreviewLength)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length <= maxLength)
            return collapsed;

        return string.Concat(
            collapsed.AsSpan(0, maxLength).TrimEnd(),
            TruncationMarker.ToString());
    }

    /// <summary>
    /// Renders the newest calls that fit into <paramref name="maxChars"/>, noting how many
    /// older calls were dropped.
    /// </summary>
    public string BuildTranscript(int maxChars = TranscriptBudget)
    {
        var calls = Calls;
        if (calls.Count == 0 || maxChars <= 0)
            return string.Empty;

        var header = $"Tool calls ({calls.Count}):";
        // Too small for even one line: report the count instead of blowing the budget.
        if (maxChars <= header.Length + 2)
            return $"{header}\n- (omitted)";

        var lines = new List<string>();
        var used = header.Length + 1;
        var omitted = 0;

        for (var i = calls.Count - 1; i >= 0; i--)
        {
            var line = "- " + RenderCore(calls[i]) + (calls[i].Failed ? " (failed)" : "");
            if (used + line.Length + 1 > maxChars)
            {
                omitted = i + 1;
                break;
            }

            lines.Add(line);
            used += line.Length + 1;
        }

        if (lines.Count == 0)
            return $"{header}\n- ({calls.Count} call(s) omitted)";

        lines.Reverse();

        var builder = new StringBuilder(header);
        if (omitted > 0)
            builder.Append('\n').Append("- ").Append(omitted).Append(" earlier call(s) omitted");

        foreach (var line in lines)
            builder.Append('\n').Append(line);

        return builder.ToString();
    }

    public static string FormatFooter(
        int turns, TimeSpan duration, int fileCount, string? sessionId = null)
    {
        var footer = string.Create(
            CultureInfo.InvariantCulture,
            $"-# {turns} turns · {Math.Round(duration.TotalSeconds)}s · {fileCount} file(s)");

        // The id has to be in the answer for the model to ever be able to fork the session.
        return sessionId is null ? footer : $"{footer} · {sessionId}";
    }

    public string BuildFooter(TimeSpan duration, int fileCount, string? sessionId = null) =>
        FormatFooter(Turns, duration, fileCount, sessionId);

    private static string? SelectWarning(int turn, int maxTurns)
    {
        if (maxTurns >= 2 && turn == maxTurns - 1)
            return LastTurnWarning;

        if (maxTurns > 5 && turn == maxTurns - 5)
            return ApproachingLimitWarning;

        return null;
    }
}

/// <summary>
/// One tool call observed during a run.
/// </summary>
public sealed class ToolCall
{
    public required string ToolName { get; init; }

    /// <summary>The first meaningful argument, one line, for the activity line and transcript.</summary>
    public required string ArgumentPreview { get; init; }

    /// <summary>
    /// Every argument as JSON, uncut. Only the session overview needs it; the Discord surface uses
    /// the preview. Empty when the caller recorded none.
    /// </summary>
    public string Arguments { get; init; } = string.Empty;

    /// <summary>The turn this call ran in; 0 for a refused call.</summary>
    public int Turn { get; init; }

    /// <summary>False when the call was refused because the turn budget was exhausted.</summary>
    public bool Executed { get; init; } = true;

    public bool Completed { get; internal set; }

    /// <summary>The tool's outcome, exactly as the tool handed it back; null until completion.</summary>
    public IToolResult? Result { get; internal set; }

    /// <summary>Whether the result reports a failure. Text results never do on their own.</summary>
    public bool Failed => Result?.Failed ?? false;

    internal static ToolCall Pending(
        string toolName, string argumentPreview, string? arguments, int turn) => new()
    {
        ToolName = toolName,
        ArgumentPreview = argumentPreview,
        Arguments = arguments ?? string.Empty,
        Turn = turn
    };

    internal static ToolCall Refused(
        string toolName, string argumentPreview, string? arguments, string notice) => new()
    {
        ToolName = toolName,
        ArgumentPreview = argumentPreview,
        Arguments = arguments ?? string.Empty,
        Executed = false,
        Completed = true,
        Result = new TextToolResult(notice)
    };
}
