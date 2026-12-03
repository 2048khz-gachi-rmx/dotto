using System.Globalization;
using System.Text;

namespace Dotto.Ai.Agents.Sessions;

/// <summary>
/// Renders an <see cref="SessionOverview"/> as the markdown file a later run reads. Presentation
/// only: the clipping lengths are fixed here rather than configured, and nothing from the model's
/// reasoning is ever passed in, so none of it can reach the file.
/// </summary>
public static class SessionOverviewRenderer
{
    /// <summary>Characters kept from one call's arguments.</summary>
    public const int ArgumentsClip = 800;

    /// <summary>Characters kept from one call's output.</summary>
    public const int OutputClip = 2000;

    private const string Clipped = "\n[truncated]";

    public static string Render(SessionOverview overview)
    {
        var builder = new StringBuilder();

        builder.Append("# Session ").Append(overview.SessionId).Append('\n').Append('\n');
        builder.Append("- Caller: ").Append(overview.CallerName)
            .Append(" (").Append(overview.CallerId).Append(')').Append('\n');
        builder.Append("- Channel: ").Append(overview.ChannelId).Append('\n');
        builder.Append("- Guild: ").Append(overview.GuildId == 0 ? "direct message" : overview.GuildId)
            .Append('\n');
        builder.Append("- Started: ")
            .Append(overview.StartedUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
            .Append(" UTC\n");
        builder.Append("- Duration: ")
            .Append(Math.Round(overview.Duration.TotalSeconds, 1).ToString(CultureInfo.InvariantCulture))
            .Append("s\n");
        builder.Append("- Turns: ").Append(overview.Turns).Append('\n');
        builder.Append("- Outcome: ").Append(Describe(overview.Outcome)).Append('\n');
        if (overview.SourceSessionId is { } source)
            builder.Append("- Source session: ").Append(source).Append('\n');
        if (overview.Error is { } error)
            builder.Append("- Error: ").Append(OnOneLine(error)).Append('\n');
        if (overview.Warnings.Count > 0)
        {
            builder.Append("- Warnings:\n");
            foreach (var warning in overview.Warnings)
                builder.Append("  - ").Append(OnOneLine(warning)).Append('\n');
        }

        // Stated before the body: a per-file cap truncates the tail, and the reader must still
        // learn that the full conversation is not in this file.
        builder.Append('\n').Append("This is an abbreviated overview; the session's full ")
            .Append("conversation is not stored in this file — it lives in the bot's database ")
            .Append("under the id above and can be continued with the ForkSession tool.\n");

        builder.Append('\n').Append("## Prompt\n\n").Append(overview.Prompt.Trim()).Append('\n');
        builder.Append('\n').Append("## Answer\n\n").Append(overview.Answer.Trim()).Append('\n');

        builder.Append('\n').Append("## Tool calls (").Append(overview.Calls.Count).Append(")\n");
        if (overview.Calls.Count == 0)
            builder.Append('\n').Append("None.\n");

        for (var i = 0; i < overview.Calls.Count; i++)
        {
            var call = overview.Calls[i];
            builder.Append('\n').Append("### ").Append(i + 1).Append(". ").Append(call.ToolName);
            if (call.Turn > 0)
                builder.Append(" (turn ").Append(call.Turn).Append(')');
            if (!call.Executed)
                builder.Append(" — refused: turn limit");
            else if (call.Failed)
                builder.Append(" — failed");
            builder.Append('\n');

            AppendBlock(builder, "Arguments", Clip(call.Arguments, ArgumentsClip));
            AppendBlock(builder, "Output", Clip(call.Output, OutputClip));
        }

        return builder.ToString();
    }

    private static string Describe(SessionOverviewOutcome outcome) => outcome switch
    {
        SessionOverviewOutcome.Answered => "ok",
        SessionOverviewOutcome.TurnLimit => "turn limit exhausted",
        SessionOverviewOutcome.ProviderError => "provider error",
        SessionOverviewOutcome.Cancelled => "cancelled",
        SessionOverviewOutcome.HookFailure => "hook failure",
        _ => "error"
    };

    private static void AppendBlock(StringBuilder builder, string label, string content)
    {
        builder.Append('\n').Append(label).Append(":\n\n");
        if (content.Length == 0)
        {
            builder.Append("(empty)\n");
            return;
        }

        var fence = FenceFor(content);
        builder.Append(fence).Append("text\n").Append(content).Append('\n').Append(fence).Append('\n');
    }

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

    private static string Clip(string content, int maxLength)
    {
        if (content.Length <= maxLength)
            return content;

        return string.Concat(content.AsSpan(0, maxLength).TrimEnd(), Clipped);
    }

    private static string OnOneLine(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
