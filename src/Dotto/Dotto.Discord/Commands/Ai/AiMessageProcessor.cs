using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.ChatAssistant;
using Dotto.Ai.Agents.Hooks;
using Dotto.Ai.Settings;
using Dotto.Application.Abstractions.Ai;
using Dotto.Application.Configuration;
using Dotto.Common;
using Dotto.Discord.CommandHandlers.Ai;
using Dotto.Discord.CommandHandlers.Download;
using Dotto.Discord.EventHandlers;
using Dotto.Discord.Services;
using Microsoft.Extensions.Logging;
using NetCord;
using NetCord.Gateway;
using NetCord.Rest;

namespace Dotto.Discord.Commands.Ai;

/// <summary>
/// Handles human channel messages for the AI assistant: replies to a delivered AI answer start a
/// continuation in a new message, while ordinary messages steer the run currently in flight in the
/// channel. Runs in its own DI scope, so the registries are singletons.
/// </summary>
internal class AiMessageProcessor(
    SteeringRegistry steering,
    ActiveSessionRegistry activeSessions,
    ISessionMessageStore messageStore,
    ISessionHistoryStore historyStore,
    AiCommandHandler aiHandler,
    IInteractionConfiguration interactionConfiguration,
    RestClient rest,
    ILogger<AiMessageProcessor> logger) : IGatewayEventProcessor<Message>
{
    public async ValueTask HandleAsync(Message message)
    {
        if (message.Author.IsBot || message.InteractionMetadata is not null)
            return;

        var content = message.Content;
        var hasText = !string.IsNullOrWhiteSpace(content);
        var hasAttachment = message.Attachments.Count > 0;
        var reference = message.MessageReference;

        var isReply = message.Type == MessageType.Reply
                      && reference is not null
                      && reference.Type == MessageReferenceType.Reply
                      && reference.MessageId != 0;

        if (isReply && (hasText || hasAttachment))
        {
            if (await TryContinueAsync(message, reference!.MessageId))
                return;

            // A mapped answer with an in-flight run falls back to steering; a non-mapped reply is
            // just an ordinary message for steering.
        }

        if (hasText)
            steering.TrySteer(message.ChannelId, message.Author.Username, content.Trim());
    }

    /// <summary>
    /// True when the message was claimed as a continuation trigger and must not be steered.
    /// </summary>
    private async Task<bool> TryContinueAsync(Message message, ulong referencedMessageId)
    {
        SessionMessageMapping? mapping;
        try
        {
            mapping = await messageStore.FindAsync(referencedMessageId);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                exception, "Could not look up AI message mapping for {MessageId}", referencedMessageId);
            return false;
        }

        if (mapping is null)
        {
            logger.LogDebug(
                "Reply {MessageId} references message {ReferencedMessageId}, which has no AI session mapping",
                message.Id, referencedMessageId);
            return false;
        }

        var sourceKey = new SessionKey(mapping.TranscriptOwnerId, mapping.TranscriptSessionId);
        if (!activeSessions.TryClaim(sourceKey))
        {
            // Another run holds this key: leave the message to steering (or no-op when disabled).
            logger.LogInformation(
                "Reply {MessageId} targets session {SessionId} of {OwnerId}, but it already has a run in flight",
                message.Id, sourceKey.SessionId, sourceKey.OwnerId);
            return false;
        }

        try
        {
            StoredSessionHistory? history;
            try
            {
                history = await historyStore.LoadAsync(
                    sourceKey.OwnerId, sourceKey.SessionId, CancellationToken.None);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(
                    exception,
                    "Could not load source history {SessionId} of {OwnerId} for continuation",
                    sourceKey.SessionId, sourceKey.OwnerId);
                return true;
            }

            if (history is null)
            {
                logger.LogWarning(
                    "Reply {MessageId} targets mapped session {SessionId} of {OwnerId}, but its history is missing",
                    message.Id, sourceKey.SessionId, sourceKey.OwnerId);
                return true;
            }

            if (!SessionHistorySerializer.TryDeserialize(history.Data, out var stored))
            {
                logger.LogWarning(
                    "Reply {MessageId} targets mapped session {SessionId} of {OwnerId}, but its history could not be parsed",
                    message.Id, sourceKey.SessionId, sourceKey.OwnerId);
                return true;
            }

            var sameAuthor = message.Author.Id == sourceKey.OwnerId;
            var continuation = new SessionContinuation
            {
                SourceKey = sourceKey,
                RunKey = sameAuthor ? sourceKey : null,
                OriginalCreatedOn = history.CreatedOn,
                RestoredMessages = StoredConversation.Restore(stored),
                ForkFromSessionId = sameAuthor ? null : sourceKey.SandboxId
            };

            await RunContinuationAsync(message, continuation);
        }
        finally
        {
            // RunContinuationAsync is fully awaited, and it can fail before ChatAssistant.Invoke
            // takes ownership (settings, placeholder, image loading). ChatAssistant releases the
            // claim itself on completion; releasing again here is idempotent and prevents a
            // permanently stuck session when the continuation never reaches the assistant.
            activeSessions.Release(sourceKey);
        }

        return true;
    }

    private async Task RunContinuationAsync(Message message, SessionContinuation continuation)
    {
        RestMessage? placeholder = null;
        try
        {
            var scope = new InteractionScope(message.GuildId, message.ChannelId, message.Author.Id);
            interactionConfiguration.SetScope(scope);
            var settings = await interactionConfiguration.GetCurrentAsync<AiSettings>();

            placeholder = await PostMessageAsync(
                message.ChannelId, new MessageProperties { Content = "-# thinking…" });

            var progress = new AgentProgress(settings.ChatAssistant.MaxTurns);
            var uploadLimit = DownloadCommandHandler.GetMaxDiscordFileSize(message.Guild, message.Author);
            var prompt = ContinuationPrompt(message);

            ChatAssistantResponse response;
            await using (var activity = AgentActivityMessage.Create(
                             progress,
                             options => EditMessageAsync(placeholder, options),
                             logger))
            {
                response = await aiHandler.Invoke(
                    prompt,
                    message.Author.Id,
                    message.Author.Username,
                    message.ChannelId,
                    message.GuildId ?? 0,
                    uploadLimit,
                    [],
                    AiCommandHandler.ImageAttachments(message),
                    progress: progress,
                    continuation: continuation);
            }

            // The placeholder already carries the final message id. Commit the mapping before the
            // answer becomes visible so a fast reply always resolves to this transcript.
            await aiHandler.RecordAnswerMessageAsync(placeholder, response, message.Author.Id);

            var s3Atts = response.Attachments
                .Select(att => att.S3AttachmentUrl)
                .Where(att => att != null)
                .Select(att => att!.ToString())
                .ToList();

            var composed = AgentRunMessage.Compose(
                response.Response,
                progress,
                verbose: false,
                settings.ChatAssistant.TranscriptTurns,
                response.Duration,
                response.Attachments.Count,
                response.SessionId,
                links: s3Atts);

            var attachments = response.Attachments
                .Select(att => att.DiscordAttachment)
                .Where(att => att != null)
                .Select(att => att!)
                .ToList();

            if (composed.HasOverflow)
            {
                if (attachments.Count >= AgentRunMessage.MaxDiscordAttachments)
                {
                    logger.LogWarning(
                        "Dropping the last attachment so the full answer can be attached as {File}",
                        AgentRunMessage.OverflowFileName);
                    attachments.RemoveAt(attachments.Count - 1);
                }

                attachments.Add(AgentRunMessage.CreateOverflowAttachment(composed));
            }

            RestMessage sent;
            try
            {
                sent = await EditMessageAsync(placeholder, options =>
                {
                    options.Content = composed.Content;
                    options.Attachments = attachments;
                });
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(
                    exception, "Could not replace the continuation placeholder; sending a new message instead");
                await TryDeleteMessageAsync(placeholder);
                sent = await PostMessageAsync(message.ChannelId, new MessageProperties
                {
                    Content = composed.Content,
                    Attachments = attachments
                });
            }

            await aiHandler.LogUploadedMedia(
                sent, response, message.Author.Id, recordMapping: sent.Id != placeholder.Id);
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("Continuation for message {MessageId} was cancelled", message.Id);
            if (placeholder is not null)
                await TryDeleteMessageAsync(placeholder);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Continuation for message {MessageId} failed", message.Id);
            if (placeholder is not null)
                await TryDeleteMessageAsync(placeholder);
        }
    }


    private static string ContinuationPrompt(Message message)
    {
        if (!string.IsNullOrWhiteSpace(message.Content))
            return message.Content;

        var names = message.Attachments
            .Select(attachment => attachment.FileName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList();
        return names.Count == 0
            ? ApplicationCommand.PlaceholderRequest(message)
            : $"See the attached file(s): {string.Join(", ", names)}";
    }

    internal virtual Task<RestMessage> PostMessageAsync(ulong channelId, MessageProperties properties) =>
        rest.SendMessageAsync(channelId, properties);

    internal virtual Task<RestMessage> EditMessageAsync(
        RestMessage message, Action<MessageOptions> options) => message.ModifyAsync(options);

    internal virtual Task DeleteMessageAsync(RestMessage message) => message.DeleteAsync();

    private async Task TryDeleteMessageAsync(RestMessage placeholder)
    {
        try
        {
            await DeleteMessageAsync(placeholder);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not delete continuation placeholder {MessageId}", placeholder.Id);
        }
    }
}
