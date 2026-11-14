using Dotto.Ai.Agents.Base;
using Dotto.Ai.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// Runs the tool calls of one assistant message, in the order the model asked for them, and turns
/// each outcome into the text the model reads next.
/// <para>
/// Sequential on purpose: the tools here have side effects that read better in order (posting a
/// message, uploading a file), and the framework this replaces was sequential too
/// (<c>AllowConcurrentInvocation</c> defaults to false). Parallel batches belong here later,
/// behind a per-tool opt-in — not as a default.
/// </para>
/// </summary>
internal sealed class ToolDispatcher(
    IReadOnlyList<AgentTool> tools,
    AgentProgress progress,
    ILogger? logger)
{
    /// <summary>
    /// A failed tool is a normal outcome the model can react to: <see cref="ToolFailureException"/>
    /// is reported as written, and any other exception is logged and reported as text so one broken
    /// tool cannot end the run. Cancellation is never swallowed.
    /// </summary>
    public async Task<ToolBatchResult> ExecuteAsync(
        IReadOnlyList<FunctionCallContent> calls, CancellationToken cancellationToken)
    {
        var results = new FunctionResultContent[calls.Count];
        var executed = 0;

        for (var index = 0; index < calls.Count; index++)
        {
            var (result, ran) = await ExecuteOneAsync(calls[index], cancellationToken);
            results[index] = result;
            if (ran)
                executed++;
        }

        return new ToolBatchResult(results, executed);
    }

    private async Task<(FunctionResultContent Result, bool Executed)> ExecuteOneAsync(
        FunctionCallContent call, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var arguments = call.Arguments is null
            ? new AIFunctionArguments()
            : new AIFunctionArguments(call.Arguments);

        var tool = tools.FirstOrDefault(candidate => candidate.Name == call.Name);
        var recorded = progress.StartCall(
            tool?.Name ?? call.Name ?? "unknown",
            TurnLimitedAIFunction.BuildArgumentPreview(arguments),
            tool?.ExemptFromTurnLimit ?? false);

        if (recorded is null)
            return (Result(call, AgentProgress.TurnLimitNotice), false);

        if (tool is null)
            return (Result(call, Fail(recorded, $"Unknown tool '{call.Name}'.")), false);

        try
        {
            var value = await tool.Function.InvokeAsync(arguments, cancellationToken);
            var toolResult = value switch
            {
                IToolResult typed => typed,
                null => new TextToolResult(string.Empty),
                _ => new TextToolResult(value.ToString() ?? string.Empty)
            };

            var warning = progress.CompleteCall(recorded, toolResult);
            return (Result(call, Compose(warning, toolResult.Text)), true);
        }
        catch (OperationCanceledException)
        {
            // The run is being torn down; nothing the model could read is still relevant.
            progress.CompleteCall(recorded, new TextToolResult("Cancelled", Failed: true));
            throw;
        }
        catch (ToolFailureException failure)
        {
            var warning = progress.CompleteCall(recorded, new TextToolResult(failure.Message, Failed: true));
            return (Result(call, Compose(warning, failure.Message)), true);
        }
        catch (Exception exception)
        {
            logger?.LogError(exception, "Tool {Tool} threw", tool.Name);
            return (Result(call, Fail(recorded, $"Tool '{tool.Name}' failed: {exception.Message}")), true);
        }
    }

    private string Fail(ToolCall call, string message)
    {
        var warning = progress.CompleteCall(call, new TextToolResult(message, Failed: true));
        return Compose(warning, message);
    }

    private static FunctionResultContent Result(FunctionCallContent call, string text) =>
        new(call.CallId ?? string.Empty, text);

    /// <summary>Turn-limit warnings ride along with the result; the model never sees anything else.</summary>
    private static string Compose(string warning, string text) =>
        warning.Length == 0 ? text : $"{warning}\n\n{text}";
}

/// <summary>The results of one batch, plus how many calls were actually allowed to run.</summary>
internal readonly record struct ToolBatchResult(FunctionResultContent[] Results, int Executed);
