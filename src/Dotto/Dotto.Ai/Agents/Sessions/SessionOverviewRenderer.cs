using System.Globalization;
using Dotto.Ai.Mcp;

namespace Dotto.Ai.Agents.Sessions;

/// <summary>
/// Renders an <see cref="SessionOverview"/> as the markdown file a later run reads. Presentation
/// only: the clipping lengths are fixed here rather than configured, and nothing from the model's
/// reasoning is ever passed in, so none of it can reach the file.
/// </summary>
public static class SessionOverviewRenderer
{
    /// <summary>Characters kept from one call's arguments.</summary>
    public const int ArgumentsClip = 500;

    /// <summary>Characters kept from one call's output.</summary>
    public const int OutputClip = 1000;

    private const string Clipped = "\n[truncated]";

    public static string Render(SessionOverview overview)
    {
        var lines = new List<string>
        {
            $"# Session {overview.SessionId}",
            string.Empty,
            $"- Caller: {overview.CallerName} ({overview.CallerId})",
            $"- Channel: {overview.ChannelId}",
            $"- Guild: {Guild(overview.GuildId)}",
            $"- Started: {Timestamp(overview.StartedUtc)} UTC",
            $"- Duration: {overview.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s",
            $"- Turns: {overview.Turns}",
            $"- Outcome: {Describe(overview.Outcome)}"
        };

        if (overview.SourceSessionId is { } source)
            lines.Add($"- Source session: {source}");
        if (overview.Error is { } error)
            lines.Add($"- Error: {OnOneLine(error)}");
        if (overview.Warnings.Count > 0)
        {
            lines.Add("- Warnings:");
            lines.AddRange(overview.Warnings.Select(warning => $"  - {OnOneLine(warning)}"));
        }

        lines.AddRange(
        [
            string.Empty,
            // Stated before the body: a per-file cap truncates the tail, and the reader must still
            // learn that the full conversation is not in this file.
            "This is an abbreviated overview; the session's full conversation is not stored in this file.",
            $"It is in the bot's database and can be continued when a user replies to one of this session's answers in Discord, or restored with the ForkSession tool using ID `{overview.SessionId}`.",
            string.Empty,
            "## Prompt",
            string.Empty,
            overview.Prompt.Trim(),
            string.Empty,
            "## Answer",
            string.Empty,
            overview.Answer.Trim(),
            string.Empty,
            $"## Tool calls ({overview.Calls.Count})"
        ]);

        if (overview.Calls.Count == 0)
            lines.AddRange([string.Empty, "None."]);
        else
            lines.AddRange(overview.Calls.SelectMany((call, index) => CallLines(call, index)));

        return string.Join('\n', lines) + '\n';
    }

    private static IEnumerable<string> CallLines(SessionOverviewCall call, int index)
    {
        var title = $"### {index + 1}. {McpToolNameMapper.DisplayName(call.ToolName)}";
        if (call.Turn > 0)
            title += $" (turn {call.Turn})";
        if (!call.Executed)
            title += " — refused: turn limit";
        else if (call.Failed)
            title += " — failed";

        yield return string.Empty;
        yield return title;
        foreach (var line in BlockLines("Arguments", Clip(call.Arguments, ArgumentsClip)))
            yield return line;
        foreach (var line in BlockLines("Output", Clip(call.Output, OutputClip)))
            yield return line;
    }

    private static IEnumerable<string> BlockLines(string label, string content)
    {
        yield return string.Empty;
        yield return $"{label}:";
        yield return string.Empty;

        if (content.Length == 0)
        {
            yield return "(empty)";
            yield break;
        }

        var fence = FenceFor(content);
        yield return $"{fence}text";
        yield return content;
        yield return fence;
    }

    private static string Guild(ulong guildId) =>
        guildId == 0 ? "direct message" : guildId.ToString(CultureInfo.InvariantCulture);

    private static string Timestamp(DateTime utc) =>
        utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string Describe(SessionOverviewOutcome outcome) => outcome switch
    {
        SessionOverviewOutcome.Answered => "ok",
        SessionOverviewOutcome.TurnLimit => "turn limit exhausted",
        SessionOverviewOutcome.ProviderError => "provider error",
        SessionOverviewOutcome.Cancelled => "cancelled",
        SessionOverviewOutcome.HookFailure => "hook failure",
        _ => "error"
    };

    /// <summary>A fence longer than any backtick run in the content, so the block cannot close early.</summary>
    private static string FenceFor(string content)
    {
        var longest = 0;
        var run = 0;
        foreach (var c in content)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return new string('`', Math.Max(3, longest + 1));
    }

    private static string Clip(string content, int maxLength) =>
        content.Length <= maxLength
            ? content
            : string.Concat(content.AsSpan(0, maxLength).TrimEnd(), Clipped);

    private static string OnOneLine(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
