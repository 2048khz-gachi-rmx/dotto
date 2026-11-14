using Microsoft.Extensions.AI;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// The agent loop, owned by us rather than by a wrapped chat client.
/// <para>
/// Modelled on pi's loop (<c>pi-agent-core/dist/agent-loop.js</c>): one iteration is one provider
/// request plus the tools that request asked for; the message list is a single list this loop
/// appends to, never a copy rebuilt per iteration; and pending steering messages take part in the
/// continue/stop decision, so a message that arrives while the model was answering still gets
/// delivered.
/// </para>
/// <para>
/// Owning the loop is what makes the two features this app needs possible without wrapping
/// clients: replacing the conversation mid-run (a fork is a write to <see cref="AgentLoopRequest.Messages"/>)
/// and injecting a message mid-run (a drain at a defined point). <c>FunctionInvokingChatClient</c>
/// rebuilds its history every iteration and offers neither.
/// </para>
/// </summary>
public static class AgentLoopRunner
{
    /// <summary>
    /// Requests allowed past the turn budget before the loop gives up. The budget itself is spent
    /// per turn and enforced by refusing calls, so the overrun exists only to let the model answer
    /// after a refusal and to stop a model that keeps calling exempt (delivery) tools forever.
    /// </summary>
    public const int OverrunAllowance = 5;

    public static async Task<AgentLoopResult> RunAsync(
        AgentLoopRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var messages = request.Messages;
        var progress = request.Progress;
        var dispatcher = new ToolDispatcher(request.Tools, progress, request.Logger);

        var turns = 0;
        var stopReason = AgentStopReason.Answered;
        var forcedFinalRequest = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            turns = progress.BeginTurn();

            var response = await RequestAsync(request, withoutTools: forcedFinalRequest, cancellationToken);
            var assistant = response.Messages.LastOrDefault();
            if (assistant is null)
            {
                stopReason = AgentStopReason.ProviderError;
                break;
            }

            messages.Add(assistant);

            if (assistant.Contents.OfType<ErrorContent>().Any())
            {
                stopReason = AgentStopReason.ProviderError;
                break;
            }

            var calls = assistant.Contents.OfType<FunctionCallContent>().ToArray();

            if (calls.Length > 0)
            {
                var batch = await dispatcher.ExecuteAsync(calls, cancellationToken);
                messages.Add(new ChatMessage(ChatRole.Tool, batch.Results.Cast<AIContent>().ToArray()));

                // Every call in this batch was refused: the budget is spent. Give the model one
                // request with no tools so it has to answer with what it already has, then stop.
                if (batch.Executed == 0)
                {
                    if (forcedFinalRequest)
                        break;

                    forcedFinalRequest = true;
                    continue;
                }
            }

            // Steering is delivered after the turn's tool results and before the next request.
            // One message per turn, and a delivered message keeps the loop alive even when the
            // model already answered, so it is not silently dropped.
            if (request.Steering?.TryTake(out var steered) == true)
            {
                messages.Add(steered);
                continue;
            }

            if (calls.Length == 0)
                break;

            if (turns >= progress.MaxTurns + OverrunAllowance)
            {
                stopReason = AgentStopReason.TurnLimit;
                break;
            }
        }

        return new AgentLoopResult(
            messages,
            progress.RefusedCalls > 0 ? AgentStopReason.TurnLimit : stopReason,
            progress.Turns,
            progress.RefusedCalls);
    }

    /// <summary>
    /// One streaming request, accumulated into a response. Streaming is how the provider is
    /// driven; the caller decides what to do with partial content (currently: keep it only when
    /// the request is cancelled, so a half-written turn is visible to whoever inspects the run).
    /// </summary>
    private static async Task<ChatResponse> RequestAsync(
        AgentLoopRequest request, bool withoutTools, CancellationToken cancellationToken)
    {
        var options = request.Options?.Clone() ?? new ChatOptions();
        IList<AITool> tools = withoutTools
            ? []
            : [.. request.Tools.Select(tool => (AITool)tool.Function)];
        options.Tools = tools;

        if (withoutTools)
            options.ToolMode = ChatToolMode.None;

        var updates = new List<ChatResponseUpdate>();
        try
        {
            await foreach (var update in request.Client.GetStreamingResponseAsync(
                               request.Messages, options, cancellationToken))
            {
                updates.Add(update);
            }
        }
        catch (OperationCanceledException)
        {
            AppendPartial(request.Messages, updates);
            throw;
        }

        return updates.Count == 0 ? new ChatResponse() : updates.ToChatResponse();
    }

    /// <summary>
    /// Keeps whatever the provider had produced when a request was cancelled. The exception still
    /// propagates; this only means the conversation reflects what was said before the abort.
    /// </summary>
    private static void AppendPartial(List<ChatMessage> messages, List<ChatResponseUpdate> updates)
    {
        if (updates.Count == 0)
            return;

        var partial = updates.ToChatResponse().Messages.LastOrDefault();
        if (partial is { Contents.Count: > 0 })
            messages.Add(partial);
    }
}
