using Dotto.Ai.AgentLoop;
using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.Hooks;
using Dotto.Ai.Agents.Sessions;
using Dotto.Ai.Images;
using Dotto.Ai.Mcp;
using Dotto.Ai.Prompts;
using Dotto.Ai.Sandbox;
using Dotto.Ai.Settings;
using Dotto.Application.Abstractions.Ai;
using Dotto.Application.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dotto.Ai.Agents.ChatAssistant;

public class ChatAssistant(
    ContextAccessor accessor,
    IInteractionConfiguration configuration,
    IOptions<SandboxOptions> sandboxOptions,
    ILogger<ChatAssistant> logger,
    IPromptProvider promptProvider,
    ISandbox sandbox,
    IAiAgentFactory agentFactory,
    ISessionHistoryStore sessionStore,
    IMcpToolProvider mcpToolProvider,
    SteeringRegistry steering,
    ImageInbox imageInbox)
{
    private const string NoAnswerText =
        "The run stopped before producing an answer — it ran out of turns. Try a narrower request.";

    public async Task<ChatAssistantResponse> Invoke(
        ChatAssistantContext context, CancellationToken cancellationToken)
    {
        // The boundary already set this interaction's scope, so this is the same cached
        // snapshot the command handler resolved (no second query, no divergent values).
        var settings = await configuration.GetCurrentAsync<AiSettings>(cancellationToken);
        var options = sandboxOptions.Value;

        context.SessionId = GenerateSessionId(context);
        accessor.Set(context);

        var startTime = DateTime.UtcNow;
        logger.LogInformation(
            "Session {SessionId} started (caller: {CallerId}, channel: {ChannelId}, guild: {GuildId})",
            context.SessionId, context.CallerId, context.ChannelId, context.GuildId);

        // Storage eagerly, container lazily.
        if (options.Enabled)
            await sandbox.InitializeAsync(context.SessionId, context.CallerId, cancellationToken);

        var state = new RunState();
        try
        {
            return await RunAsync(context, settings, options, startTime, state, cancellationToken);
        }
        catch (Exception exception)
        {
            Fail(context, state, exception);
            throw;
        }
        finally
        {
            if (state.Mcp is { } mcp)
                await mcp.DisposeAsync();

            Finish(context, state, startTime);
        }
    }

    private async Task<ChatAssistantResponse> RunAsync(
        ChatAssistantContext context,
        AiSettings settings,
        SandboxOptions options,
        DateTime startTime,
        RunState state,
        CancellationToken cancellationToken)
    {
        var overview = await CreateOverviewAsync(context, state, startTime, cancellationToken);
        state.Overview = overview;
        context.Overview = overview;

        // Discovery happens before the prompt is rendered: the prompt reports whether MCP tools
        // are attached and carries the notes for servers that were skipped.
        state.Mcp = await mcpToolProvider.ResolveAsync(
            settings, context.CallerId, cancellationToken);

        if (state.Mcp.Notes.Count > 0)
            context.Notes.AddRange(state.Mcp.Notes);

        context.McpToolsEnabled = state.Mcp.Tools.Count > 0;
        context.McpServerCount = state.Mcp.ServerCount;

        await ApplySystemPromptAsync(context, settings, options, cancellationToken);

        var run = state.Run = BuildRun(context, state, settings.ChatAssistant);

        var queue = new SteeringQueue();
        var steeringEnabled = settings.ChatAssistant.Steering.Enabled;
        using var registration = steeringEnabled ? steering.Register(context.ChannelId, queue) : null;

        // A caller that passed no progress record still gets the turn budget; it is just not
        // visible to anyone.
        state.Progress = context.Progress ?? new AgentProgress(settings.ChatAssistant.MaxTurns);

        // Order matters: the fork replaces the conversation, so its step must run before steering
        // appends what arrived during the run — otherwise a drained message is thrown away by the
        // swap.
        var hooks = new List<IAgentLoopHooks>
        {
            new BudgetHooks(() => state.Progress!),
            new ForkHooks(state.Fork)
        };

        if (steeringEnabled)
            hooks.Add(new SteeringHooks(queue));

        // After the fork and steering: the fork replaces the conversation wholesale, and steering
        // appends what arrived mid-run. Loaded images belong to the turn that just ran, so they
        // must follow those rather than be dropped by the swap.
        hooks.Add(new ImageDeliveryHooks(imageInbox));

        hooks.Add(new SessionHistoryHooks(
            sessionStore, context.CallerId, overview.SessionId, state.CreatedUtc, logger));

        await new AgentLoopRunner(agentFactory.CreateChatClient(settings), run, hooks)
            .RunAsync(cancellationToken);

        return Respond(context, state, run, startTime);
    }

    private async Task ApplySystemPromptAsync(
        ChatAssistantContext context, AiSettings settings, SandboxOptions options, CancellationToken cancellationToken)
    {
        var prompt = await RenderSystemPromptAsync(
            context, options.Enabled, settings.ChatAssistant.Steering.Enabled, cancellationToken);

        if (prompt != null)
            context.Messages.Insert(0, new ChatMessage(ChatRole.System, prompt));
    }

    private async Task<SessionOverview> CreateOverviewAsync(
        ChatAssistantContext context, RunState state, DateTime startTime, CancellationToken cancellationToken)
    {
        var sessionId = await SessionIds.MintAsync(sessionStore, context.CallerId, cancellationToken);

        // The stored row's own timestamp, distinct from StartedUtc: it is what tells a retry of
        // the same run from a different run writing the same id.
        state.CreatedUtc = DateTime.UtcNow;

        // Recorded before the run starts: the command handler persists whatever exists once the
        // sandbox is gone, and a run that never reaches the assistant has no stored row at all.
        return new SessionOverview
        {
            SessionId = sessionId,
            CallerId = context.CallerId,
            CallerName = context.CallerName,
            ChannelId = context.ChannelId,
            GuildId = context.GuildId,
            StartedUtc = startTime,
            Prompt = LastUserText(context.Messages)
        };
    }

    private AgentRun BuildRun(
        ChatAssistantContext context, RunState state, ChatAssistantSettings settings)
    {
        var run = new AgentRun
        {
            Messages = [.. context.Messages],
            Options = new ChatOptions
            {
                Reasoning = new ReasoningOptions { Effort = settings.ReasoningEffort }
            }
        };

        run.Features.Set(state.Fork);

        var tools = agentFactory.BuildTools(run, context.CallerId).ToList();
        if (state.Mcp is { } mcp)
            tools.AddRange(mcp.Tools);

        run.Tools = tools;
        return run;
    }

    private ChatAssistantResponse Respond(
        ChatAssistantContext context, RunState state, AgentRun run, DateTime startTime)
    {
        var duration = DateTime.UtcNow - startTime;
        logger.LogInformation(
            "Session {SessionId} completed in {Duration}s", context.SessionId, duration.TotalSeconds);

        // The id the user can fork from is the stored row's id, not the timestamped one the sandbox
        // and logs use: the footer has to name a session `ForkSession` will accept.
        var sessionId = state.Overview?.SessionId ?? context.SessionId;

        return new ChatAssistantResponse
        {
            Response = AnswerText(run, sessionId),
            SessionId = sessionId,
            Attachments = context.Attachments,
            Duration = duration
        };
    }

    private string AnswerText(AgentRun run, string sessionId)
    {
        var finalMessage = run.Messages.LastOrDefault(message => message.Role == ChatRole.Assistant);
        if (!string.IsNullOrWhiteSpace(finalMessage?.Text))
            return finalMessage.Text;

        // A run can only end this way if a provider returned a call without content, or a hook
        // stopped it mid-call. Say so instead of handing the user an empty message or a leaked
        // tool call.
        logger.LogWarning(
            "Session {SessionId} ended without answer text (final contents: {Contents})",
            sessionId, string.Join(", ", finalMessage?.Contents.Select(content => content.GetType().Name) ?? []));

        return NoAnswerText;
    }

    private void Fail(ChatAssistantContext context, RunState state, Exception exception)
    {
        state.Failure = exception;

        // Only on failure: the invoker owns the container.
        context.Attachments.ForEach(attachment => attachment.Stream.Dispose());
        context.Attachments.Clear();

        if (state.Overview is not { } overview)
            return;

        // The exception is the authority here: a cleanup hook can throw after the loop already
        // recorded Answered, and a cancelled run arrives as an exception too.
        overview.Outcome = OutcomeOf(exception, state.Run?.StopReason);
        overview.Error = overview.Outcome == SessionOverviewOutcome.Cancelled
            ? null
            : $"{exception.GetType().Name}: {exception.Message}";
    }

    private void Finish(ChatAssistantContext context, RunState state, DateTime startTime)
    {
        var duration = DateTime.UtcNow - startTime;

        if (state.Overview is { } overview)
        {
            overview.Duration = duration;
            overview.SourceSessionId = state.Fork.AppliedSessionId;

            if (state.Run is { } run)
            {
                overview.Answer = run.Messages.LastOrDefault(message => message.Role == ChatRole.Assistant)?.Text
                                  ?? string.Empty;
            }

            if (state.Progress is { } progress)
            {
                overview.Turns = progress.Turns;
                overview.Warnings = progress.Warnings;
                overview.Calls = progress.Calls.Select(ToOverviewCall).ToArray();
            }

            // Only when no exception escaped: otherwise Fail has already decided, and re-deriving
            // from the stop reason would overwrite it (Answered after a cleanup hook threw).
            if (state.Failure is null)
                overview.Outcome = OutcomeOf(state.Run?.StopReason);
        }

        logger.LogInformation(
            "Session {SessionId} finished in {Duration}s", context.SessionId, duration.TotalSeconds);
    }

    private static string LastUserText(IReadOnlyList<ChatMessage> messages) =>
        messages.LastOrDefault(message => message.Role == ChatRole.User)?.Text ?? string.Empty;

    private static SessionOverviewCall ToOverviewCall(ToolCall call) => new(
        call.ToolName,
        call.Arguments,
        call.Result?.Text ?? string.Empty,
        call.Turn,
        call.Failed,
        call.Executed);

    private static SessionOverviewOutcome OutcomeOf(Exception exception, AgentStopReason? reason) =>
        exception switch
        {
            OperationCanceledException => SessionOverviewOutcome.Cancelled,
            AgentLoopHookException => SessionOverviewOutcome.HookFailure,
            // The loop maps every other escape to a stop reason; trust it unless it already
            // recorded the successful ending from which the cleanup hook threw.
            _ when reason is { } stop && stop != AgentStopReason.Answered => OutcomeOf(stop),
            _ => SessionOverviewOutcome.Failed
        };

    private static SessionOverviewOutcome OutcomeOf(AgentStopReason? reason) =>
        reason switch
        {
            AgentStopReason.TurnLimit => SessionOverviewOutcome.TurnLimit,
            AgentStopReason.ProviderError => SessionOverviewOutcome.ProviderError,
            AgentStopReason.Cancelled => SessionOverviewOutcome.Cancelled,
            AgentStopReason.HookFailure => SessionOverviewOutcome.HookFailure,
            // Answered, or a run that ended without recording why and without throwing.
            _ => SessionOverviewOutcome.Answered
        };

    /// <summary>
    /// Timestamp has one-second resolution; the counter keeps IDs unique within a second.
    /// </summary>
    private static int _sessionCounter;

    private static string GenerateSessionId(ChatAssistantContext context)
    {
        var sequence = Interlocked.Increment(ref _sessionCounter);
        return $"{context.CallerId}_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{sequence}";
    }

    private async Task<string?> RenderSystemPromptAsync(
        ChatAssistantContext context, bool sandboxEnabled, bool steeringEnabled, CancellationToken ct)
    {
        var renderContext = BuildTemplateContext(context, sandboxEnabled, steeringEnabled);
        var prompt = await promptProvider.RenderAsync(
            DependencyInjection.ChatAssistantPromptKey, renderContext, ct);

        if (prompt == null)
        {
            // Running without instructions is rarely intended, and a casing or key-name mismatch
            // used to be completely silent.
            logger.LogWarning(
                "No '{PromptKey}' prompt is configured under Ai:Prompts; running without a system prompt.",
                DependencyInjection.ChatAssistantPromptKey);
        }

        return prompt;
    }

    internal static Dictionary<string, object> BuildTemplateContext(
        ChatAssistantContext context, bool sandboxEnabled, bool steeringEnabled = false)
    {
        return new()
        {
            ["CallerName"] = context.CallerName,
            ["CallerId"] = context.CallerId,
            ["ChannelId"] = context.ChannelId,
            ["GuildId"] = context.GuildId,
            ["UtcTime"] = DateTime.UtcNow,
            ["Notes"] = context.Notes,

            ["ToolsEnabled"] = sandboxEnabled,
            ["ImageToolsEnabled"] = true,
            ["SteeringEnabled"] = steeringEnabled,
            ["McpToolsEnabled"] = context.McpToolsEnabled,
            ["McpServerCount"] = context.McpServerCount,

            // Rounded down: promising 100 MB for a 100 MiB limit would be a small lie at the edge.
            ["DeliveryLimitMb"] = context.DeliveryLimitBytes / (1024 * 1024)
        };
    }

    /// <summary>
    /// What the invocation accumulates. It is a class rather than locals because three places
    /// need it: the run itself, the failure path, and the finalizer that fills in the overview.
    /// </summary>
    private sealed class RunState
    {
        public SessionForkFeature Fork { get; } = new();
        public DateTime CreatedUtc { get; set; }
        public SessionOverview? Overview { get; set; }
        public AgentRun? Run { get; set; }
        public McpToolLease? Mcp { get; set; }
        public AgentProgress? Progress { get; set; }
        public Exception? Failure { get; set; }
    }
}
