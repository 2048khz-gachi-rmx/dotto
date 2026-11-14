using System.Runtime.ExceptionServices;
using Dotto.Ai.Tools;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// The agent loop, owned by us rather than by a wrapped chat client.
/// <para>
/// Modelled on pi's loop (<c>pi-agent-core/dist/agent-loop.js</c>): one iteration is one provider
/// request plus the tools that request asked for, and the message list is a single list this loop
/// appends to, never a copy rebuilt per iteration. Owning it is what makes the two things this app
/// needs possible: replacing the conversation mid-run (a fork) and injecting a message mid-run
/// (steering). <c>FunctionInvokingChatClient</c> rebuilds its history every iteration and offers
/// neither.
/// </para>
/// <para>
/// The loop knows nothing about forks, budgets or Discord. Everything app-specific arrives as an
/// <see cref="IAgentLoopHooks"/>: its methods run in registration order before the point's
/// <see cref="HookStep"/>s, and the steps run in that same order afterwards.
/// </para>
/// </summary>
public sealed class AgentLoopRunner(IChatClient client, AgentRun run, IReadOnlyList<IAgentLoopHooks> hooks)
{
    /// <summary>
    /// A safety net, not a policy: compositions supply their own budget hook. If one is forgotten
    /// or misconfigured, a run cannot spin forever.
    /// </summary>
    public const int HardTurnLimit = 200;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        Exception? failure = null;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (run.Turn >= HardTurnLimit)
                {
                    run.Stop(AgentStopReason.TurnLimit);
                    break;
                }

                run.Turn++;

                var request = new AgentRequest(run.Tools, run.Options?.Clone() ?? new ChatOptions());
                await PointAsync(request, cancellationToken, (hook, view, args, ct) => hook.OnRequest(view, args, ct));

                // Lookup uses what this turn advertised, not the registry: a tool withheld by a
                // hook must not be executable when the model asks for it anyway. The provider is
                // told the same list; advertising is only ever expressed through AgentRequest.Tools,
                // so an Options.Tools a hook set earlier is overwritten here.
                var tools = request.Tools;
                request.Options.Tools = [.. tools.Select(tool => (AITool)tool.Function)];

                // Reset after the request is built: input added here is already part of this
                // request, so it must not also force another turn. Only later additions do.
                run.ContinueRequested = false;

                var response = await RequestAsync(run.Messages, request.Options, cancellationToken);
                var assistant = response.Messages.LastOrDefault();
                if (assistant is null)
                {
                    run.Stop(AgentStopReason.ProviderError);
                    break;
                }

                await PointAsync(response, cancellationToken, (hook, view, args, ct) => hook.OnResponse(view, args, ct));
                run.Append(assistant);

                if (assistant.Contents.OfType<ErrorContent>().Any())
                {
                    run.Stop(AgentStopReason.ProviderError);
                    break;
                }

                var calls = assistant.Contents.OfType<FunctionCallContent>().ToArray();
                if (calls.Length > 0)
                    run.Append(await ExecuteBatchAsync(calls, tools, cancellationToken));

                await PointAsync(cancellationToken, (hook, view, ct) => hook.OnTurnCompleted(view, ct));

                if (run.StopRequested)
                    break;

                // The model answered without asking for tools, so the run is over unless a hook
                // explicitly asked for another turn. Steering deliberately does not: a message
                // that arrives after the answer waits for the next invocation instead of making
                // a busy channel re-prompt the model in a loop.
                if (calls.Length == 0 && !run.ContinueRequested)
                {
                    run.Stop(AgentStopReason.Answered);
                    break;
                }
            }
        }
        catch (Exception exception)
        {
            // Every escaping exception gets a reason, so a finished run always says how it ended.
            run.Stop(exception switch
            {
                OperationCanceledException => AgentStopReason.Cancelled,
                AgentLoopHookException => AgentStopReason.HookFailure,
                _ => AgentStopReason.ProviderError
            });

            failure = exception;
        }

        // Always runs: the recorder/overview hooks write here, and they must do so on the failure
        // path too. A cancelled token would defeat that, so cleanup gets its own.
        try
        {
            await PointAsync(CancellationToken.None, (hook, view, ct) => hook.OnRunCompleted(view, ct));
        }
        catch (AgentLoopHookException) when (failure is not null)
        {
            // The run's own failure is the one worth surfacing; a broken cleanup hook must not mask it.
        }

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// <summary>
    /// Runs one point: every hook's method first (in order, synchronous), then every step it
    /// returned (in order, awaited). A hook that throws contributes no step but does not stop the
    /// others from applying theirs; the failures surface together afterwards.
    /// </summary>
    private async ValueTask PointAsync<TArgs>(
        TArgs args,
        CancellationToken cancellationToken,
        Func<IAgentLoopHooks, IReadOnlyAgentRun, TArgs, CancellationToken, HookStep?> begin)
    {
        List<HookStep>? steps = null;
        List<Exception>? failures = null;

        foreach (var hook in hooks)
        {
            try
            {
                if (begin(hook, run, args, cancellationToken) is { } step)
                    (steps ??= []).Add(step);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (steps is not null)
        {
            foreach (var step in steps)
            {
                try
                {
                    await step(run, cancellationToken);
                }
                catch (Exception exception)
                {
                    (failures ??= []).Add(exception);
                }
            }
        }

        if (failures is { Count: > 0 })
            throw new AgentLoopHookException(failures);
    }

    private ValueTask PointAsync(
        CancellationToken cancellationToken,
        Func<IAgentLoopHooks, IReadOnlyAgentRun, CancellationToken, HookStep?> begin) =>
        PointAsync(NoArgs.Value, cancellationToken, (hook, view, _, ct) => begin(hook, view, ct));

    private readonly record struct NoArgs
    {
        public static readonly NoArgs Value = default;
    }

    private async Task<ChatMessage> ExecuteBatchAsync(
        IReadOnlyList<FunctionCallContent> calls,
        IReadOnlyList<AgentTool> advertised,
        CancellationToken cancellationToken)
    {
        var results = new List<AIContent>(calls.Count);

        foreach (var content in calls)
        {
            var call = new AgentToolCall(content, advertised.FirstOrDefault(tool => tool.Name == content.Name));
            await PointAsync(call, cancellationToken, (hook, view, args, ct) => hook.OnToolCallStarting(view, args, ct));

            if (call.Refusal is not null)
                call.Result = call.Refusal;
            else
                await ExecuteAsync(call, cancellationToken);

            await PointAsync(call, cancellationToken, (hook, view, args, ct) => hook.OnToolCallCompleted(view, args, ct));
            results.Add(new FunctionResultContent(call.CallId, call.Result ?? string.Empty));
        }

        return new ChatMessage(ChatRole.Tool, results);
    }

    /// <summary>
    /// A failing tool is an outcome the model can react to: a reported failure is passed through
    /// as written, and any other exception is reported as text so one broken tool cannot end the
    /// run. Cancellation is never swallowed.
    /// </summary>
    private static async Task ExecuteAsync(AgentToolCall call, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (call.Tool is null)
        {
            call.Result = $"Unknown tool '{call.Name}'.";
            return;
        }

        try
        {
            var value = await call.Tool.Function.InvokeAsync(new AIFunctionArguments(call.Arguments), cancellationToken);
            call.Result = value switch
            {
                IToolResult typed => typed.Text,
                null => string.Empty,
                _ => value.ToString() ?? string.Empty
            };
            call.TypedResult = value as IToolResult;
            call.Executed = true;
        }
        catch (OperationCanceledException)
        {
            call.Result = "Cancelled";
            throw;
        }
        catch (ToolFailureException failure)
        {
            call.Result = failure.Message;
            call.TypedResult = new TextToolResult(failure.Message, Failed: true);
            call.Executed = true;
        }
        catch (Exception exception)
        {
            call.Result = $"Tool '{call.Name}' failed: {exception.Message}";
            call.TypedResult = new TextToolResult(call.Result, Failed: true);
            call.Executed = true;
        }
    }

    /// <summary>
    /// One streaming request, accumulated into a response. Streaming is how the provider is driven;
    /// a cancelled request keeps whatever it had produced so the partial turn is inspectable.
    /// </summary>
    private async Task<ChatResponse> RequestAsync(
        IEnumerable<ChatMessage> messages, ChatOptions options, CancellationToken cancellationToken)
    {
        var updates = new List<ChatResponseUpdate>();
        try
        {
            await foreach (var update in client.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                updates.Add(update);
            }
        }
        catch (OperationCanceledException)
        {
            AppendPartial(updates);
            throw;
        }

        return updates.Count == 0 ? new ChatResponse() : updates.ToChatResponse();
    }

    private void AppendPartial(List<ChatResponseUpdate> updates)
    {
        if (updates.Count == 0)
            return;

        var partial = updates.ToChatResponse().Messages.LastOrDefault();
        if (partial is { Contents.Count: > 0 })
            run.Append(partial);
    }
}
