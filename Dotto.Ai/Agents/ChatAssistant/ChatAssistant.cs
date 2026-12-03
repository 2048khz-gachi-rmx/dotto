using Dotto.Ai.AgentLoop;
using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.Hooks;
using Dotto.Ai.Agents.Sessions;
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
    SteeringRegistry steering)
{
    private const string NoAnswerText =
        "The run stopped before producing an answer — it ran out of turns. Try a narrower request.";

    public async Task<ChatAssistantResponse> Invoke(
        ChatAssistantContext context, CancellationToken cancellationToken)
    {
        // The boundary already set this interaction's scope, so this is the same cached
        // snapshot the command handler resolved (no second query, no divergent values).
        var settings = await configuration.GetCurrentAsync<AiSettings>(cancellationToken);

        context.SessionId = GenerateSessionId(context);

        accessor.Set(context);

        var options = sandboxOptions.Value;

        var startTime = DateTime.UtcNow;
        logger.LogInformation(
            "Session {SessionId} started (caller: {CallerId}, channel: {ChannelId}, guild: {GuildId})",
            context.SessionId, context.CallerId, context.ChannelId, context.GuildId);

        // Storage eagerly, container lazily.
        if (options.Enabled)
        {
            await sandbox.InitializeAsync(context.SessionId, context.CallerId, cancellationToken);
            logger.LogInformation("Initialized sandbox metadata for session {SessionId}", context.SessionId);
        }

        var prompt = LastUserText(context.Messages);
        var fork = new SessionForkFeature();

        SessionOverview? overview = null;
        AgentRun? run = null;
        AgentProgress? progress = null;
        Exception? exception = null;

        try
        {
            var systemPrompt = await BuildSystemPromptAsync(
                context, options.Enabled, settings.ChatAssistant.Steering.Enabled, cancellationToken);
            if (systemPrompt != null)
                context.Messages.Insert(0, new ChatMessage(ChatRole.System, systemPrompt));

            var sessionId = await SessionIds.MintAsync(sessionStore, context.CallerId, cancellationToken);
            var createdAt = DateTime.UtcNow;

            // Created here rather than in the finally: a run that never reaches the assistant has
            // no stored row and therefore no overview, and this is the record the command handler
            // persists once the sandbox is gone.
            overview = new SessionOverview
            {
                SessionId = sessionId,
                CallerId = context.CallerId,
                CallerName = context.CallerName,
                ChannelId = context.ChannelId,
                GuildId = context.GuildId,
                StartedUtc = startTime,
                Prompt = prompt
            };
            context.Overview = overview;

            run = new AgentRun
            {
                Messages = [.. context.Messages],
                Options = new ChatOptions()
            };

            run.Features.Set(fork);

            var queue = new SteeringQueue();
            var steeringEnabled = settings.ChatAssistant.Steering.Enabled;
            using var steeringRegistration = steeringEnabled
                ? steering.Register(context.ChannelId, queue)
                : null;

            run.Tools = agentFactory.BuildTools(run, context.CallerId);

            // A caller that passed no progress record still gets the turn budget; it is just not
            // visible to anyone.
            progress = context.Progress ?? new AgentProgress(settings.ChatAssistant.MaxTurns);

            // Order matters: the fork replaces the conversation, so its step must run before
            // steering appends what arrived during the run — otherwise a drained message is
            // thrown away by the swap.
            var hooks = new List<IAgentLoopHooks>
            {
                new BudgetHooks(() => progress),
                new ForkHooks(fork)
            };

            if (steeringEnabled)
                hooks.Add(new SteeringHooks(queue));

            hooks.Add(new SessionHistoryHooks(sessionStore, context.CallerId, sessionId, createdAt, logger));

            await new AgentLoopRunner(agentFactory.CreateChatClient(settings), run, hooks)
                .RunAsync(cancellationToken);

            var finalMessage = run.Messages.LastOrDefault(message => message.Role == ChatRole.Assistant);
            var text = finalMessage?.Text;

            // A run can only end this way if the framework stopped invoking tools mid-call (its
            // iteration cap) or a provider returned a call without content. Say so instead of
            // handing the user an empty message or a leaked tool call.
            if (string.IsNullOrWhiteSpace(text))
            {
                logger.LogWarning(
                    "Session {SessionId} ended without answer text (final contents: {Contents})",
                    context.SessionId,
                    string.Join(", ", finalMessage?.Contents.Select(content => content.GetType().Name) ?? []));
                text = NoAnswerText;
            }

            var assistantResponse = new ChatAssistantResponse()
            {
                Response = text,
                SessionId = sessionId,
                Attachments = context.Attachments
            };

            var duration = DateTime.UtcNow - startTime;
            assistantResponse.Duration = duration;
            logger.LogInformation(
                "Session {SessionId} completed in {Duration}s",
                context.SessionId, duration.TotalSeconds);

            return assistantResponse;
        }
        catch (Exception ex)
        {
            exception = ex;

            // Only on failure: the invoker owns the container.
            context.Attachments.ForEach(att => att.Stream.Dispose());
            context.Attachments.Clear();

            if (overview != null)
            {
                // The exception is the authority here: a cleanup hook can throw after the loop
                // already recorded Answered, and a cancelled run arrives as an exception too.
                overview.Outcome = OutcomeOf(ex, run?.StopReason);
                overview.Error = overview.Outcome == SessionOverviewOutcome.Cancelled
                    ? null
                    : $"{ex.GetType().Name}: {ex.Message}";
            }

            throw;
        }
        finally
        {
            var totalDuration = DateTime.UtcNow - startTime;

            if (overview != null)
            {
                overview.Duration = totalDuration;
                overview.Turns = progress?.Turns ?? 0;
                overview.Answer =
                    run?.Messages.LastOrDefault(message => message.Role == ChatRole.Assistant)?.Text
                    ?? string.Empty;
                overview.Warnings = progress?.Warnings ?? [];
                overview.Calls = progress?.Calls.Select(ToOverviewCall).ToArray() ?? [];
                overview.SourceSessionId = fork.AppliedSessionId;

                // Only when no exception escaped: otherwise the catch has already decided, and
                // re-deriving from the stop reason would overwrite it (Answered after cleanup).
                if (exception is null)
                    overview.Outcome = OutcomeOf(run?.StopReason);
            }

            logger.LogInformation(
                "Session {SessionId} finished in {Duration}s",
                context.SessionId, totalDuration.TotalSeconds);
        }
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

    private async Task<string?> BuildSystemPromptAsync(
        ChatAssistantContext context, bool sandboxEnabled, bool steeringEnabled, CancellationToken ct)
    {
        var renderContext = BuildTemplateContext(context, sandboxEnabled, steeringEnabled);
        var prompt = await promptProvider.RenderAsync(
            DependencyInjection.ChatAssistantPromptKey, renderContext, ct);

        if (prompt == null)
        {
            // Running without instructions is rarely intended, and a casing or key-name
            // mismatch used to be completely silent.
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
            ["SteeringEnabled"] = steeringEnabled
        };
    }
}
