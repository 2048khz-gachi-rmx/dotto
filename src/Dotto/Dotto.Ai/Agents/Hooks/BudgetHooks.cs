using System.Globalization;
using System.Text.Json;
using Dotto.Ai.AgentLoop;
using Dotto.Ai.Agents.Base;
using Dotto.Ai.Tools;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.Agents.Hooks;

/// <summary>
/// Enforces the turn budget and records every call for the activity line and transcript.
/// <para>
/// A turn is one request to the model, so a model that batches several calls into one response is
/// not penalised for it: every call in an allowed turn runs. Past the limit, calls are refused with
/// the notice instead of failing the run — the model still has a turn to answer with what it has.
/// Delivery tools (<see cref="ToolAttribute.ExemptFromTurnLimit"/>) always run.
/// </para>
/// <para>
/// Per-run state, and therefore scoped or created per run: the calls it is tracking live in
/// <see cref="AgentProgress"/>, but the mapping from call id to entry is this hook's own.
/// </para>
/// </summary>
public sealed class BudgetHooks(Func<AgentProgress?> progress) : IAgentLoopHooks
{
    /// <summary>
    /// How many turns in a row may contain a refused call before the run is ended. One refusal
    /// turn is normal (the model reads the notice and answers); two means it is arguing. A turn
    /// where an exempt delivery tool still ran counts, because the model is still asking for
    /// refused work.
    /// </summary>
    private const int RefusedTurnStrikes = 2;

    private readonly Dictionary<string, ToolCall> _calls = [];
    private int _refusedTurns;
    private bool _refusedThisTurn;

    public HookStep? OnRequest(IReadOnlyAgentRun run, AgentRequest request, CancellationToken ct)
    {
        _refusedThisTurn = false;

        return progress() is { } budget
            ? Hook.Sync(_ => budget.BeginTurn())
            : null;
    }

    public HookStep? OnToolCallStarting(IReadOnlyAgentRun run, AgentToolCall call, CancellationToken ct)
    {
        if (progress() is not { } budget)
            return null;

        var entry = budget.StartCall(
            call.Name,
            DescribeArguments(call.Arguments),
            DescribeArgumentsJson(call.Arguments),
            call.Tool?.ExemptFromTurnLimit ?? false);

        if (entry is null)
        {
            call.Refusal = AgentProgress.TurnLimitNotice;
            _refusedThisTurn = true;
            return null;
        }

        _calls[call.CallId] = entry;
        return null;
    }

    public HookStep? OnToolCallCompleted(IReadOnlyAgentRun run, AgentToolCall call, CancellationToken ct)
    {
        if (!_calls.Remove(call.CallId, out var entry))
            return null;

        var result = call.TypedResult as IToolResult
                     ?? new TextToolResult(call.Result ?? string.Empty);

        return Hook.Sync(_ =>
        {
            var warning = progress()?.CompleteCall(entry, result) ?? string.Empty;
            if (warning.Length > 0)
                call.Result = $"{warning}\n\n{call.Result}";
        });
    }

    public HookStep? OnTurnCompleted(IReadOnlyAgentRun run, CancellationToken ct)
    {
        if (!_refusedThisTurn)
        {
            _refusedTurns = 0;
            return null;
        }

        if (++_refusedTurns < RefusedTurnStrikes)
            return null;

        return Hook.Sync(mutable => mutable.Stop(AgentStopReason.TurnLimit));
    }

    /// <summary>
    /// Every argument as compact JSON, for the session overview. Values the model sent are
    /// JSON-shaped already, so this stays readable and unambiguous without inventing a format.
    /// </summary>
    internal static string DescribeArgumentsJson(IDictionary<string, object?> arguments)
    {
        if (arguments.Count == 0)
            return string.Empty;

        try
        {
            return JsonSerializer.Serialize(arguments);
        }
        catch (Exception)
        {
            // A provider-specific or cyclic value; losing one argument copy is not worth failing
            // the run, and this hook must not throw.
            return string.Empty;
        }
    }

    /// <summary>
    internal static string DescribeArguments(IDictionary<string, object?> arguments)
    {
        foreach (var (_, value) in arguments)
        {
            var text = value switch
            {
                null => null,
                string s => s,
                bool b => b ? "true" : "false",
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString()
            };

            if (!string.IsNullOrWhiteSpace(text))
                return AgentProgress.Preview(text);
        }

        return string.Empty;
    }
}
