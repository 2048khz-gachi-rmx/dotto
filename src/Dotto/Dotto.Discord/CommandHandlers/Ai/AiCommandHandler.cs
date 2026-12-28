using System.Xml.Linq;
using Dotto.Ai.Agents;
using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.ChatAssistant;
using Dotto.Ai.Agents.Sessions;
using Dotto.Ai.Images;
using Dotto.Ai.Tools;
using Dotto.Ai.Sandbox;
using Dotto.Ai.Settings;
using Dotto.Application.Abstractions.Ai;
using Dotto.Application.Abstractions.Upload;
using Dotto.Application.Configuration;
using Dotto.Common;
using Dotto.Common.DateTimeProvider;
using Dotto.Domain.Entities;
using Dotto.Infrastructure.Database;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using NetCord.Gateway;
using NetCord.Rest;

namespace Dotto.Discord.CommandHandlers.Ai;

public class AiCommandHandler(
    ChatAssistant chatAssistant,
    ISandbox sandbox,
    GatewayClient gateway,
    IInteractionConfiguration interactionConfiguration,
    DottoDbContext dbContext,
    IDateTimeProvider dateTimeProvider,
    ISessionOverviewWriter overviewWriter,
    ILogger<AiCommandHandler> logger,
    ITriggeringImageLoader imageLoader,
    IUploadService? uploadService = null,
    ISessionMessageStore? messageStore = null)
{
    /// <summary>
    /// A broken storage mount or a slow disk must not hold the answer hostage; the writer's own
    /// failures are swallowed, this only bounds the wait.
    /// </summary>
    private static readonly TimeSpan OverviewWriteTimeout = TimeSpan.FromSeconds(5);
    public async Task<ChatAssistantResponse> Invoke(string userRequest,
        ulong callerId,
        string callerName,
        ulong channelId,
        ulong guildId,
        long discordUploadLimit,
        IList<RestMessage> messages,
        IReadOnlyList<TriggeringImage>? images = null,
        IReadOnlyList<ContextNote>? notes = null,
        AgentProgress? progress = null,
        SessionContinuation? continuation = null,
        CancellationToken ct = default)
    {
        if (SelfUserId == null)
            throw new InvalidOperationException("how do we not have self cached?");

        var selfUserId = SelfUserId!.Value;

        // Continuations restore stored history instead of scraping recent channel messages.
        // ToChatMessage returns null for messages with nothing to show; OfType<ChatMessage>
        // drops those, so the list the assistant receives holds only real messages.
        var aiMessages = continuation is not null
            ? []
            : messages
                .Select(m => MessageHistorySerializer.ToChatMessage(m, selfUserId))
                .OfType<ChatMessage>()
                .Where(m => !m.Text.IsNullOrEmpty())
                .ToList();

        // The triggering message's own images, through the same pipeline (and budget) the tools
        // use, so an over-limit or unreadable attachment becomes a sentence the model reads
        // instead of silently missing content.
        var attachments = await imageLoader.LoadAsync(images ?? [], ct);

        var queryXml = BuildSimpleHistoryElement(callerName, userRequest);
        queryXml.Name = "prompt";

        if (attachments.Contents.Count > 0)
        {
            queryXml.Add(new XAttribute("images", attachments.Contents.Count));
            queryXml.Add(ImageNoteElement("the images attached to this prompt are attached to this message"));
        }

        if (attachments.Notes.Count > 0)
            queryXml.Add(BuildImageNotes(attachments.Notes));

        List<AIContent> promptContents = [new TextContent(queryXml.ToString())];
        promptContents.AddRange(attachments.Contents);
        aiMessages.Add(new ChatMessage(ChatRole.User, promptContents));

        // Defensive: command modules set the scope before calling in, so this normally no-ops.
        interactionConfiguration.SetScope(
            new InteractionScope(guildId == 0 ? null : guildId, channelId, callerId));

        var settings = await interactionConfiguration.GetCurrentAsync<AiSettings>(ct);

        var context = new ChatAssistantContext
        {
            ChannelId = channelId,
            GuildId = guildId,
            CallerId = callerId,
            CallerName = callerName,
            Messages = aiMessages,
            Notes = notes?.ToList() ?? [],
            Progress = progress ?? new AgentProgress(settings.ChatAssistant.MaxTurns),
            DeliveryLimitBytes = DeliveryLimit(discordUploadLimit),
            Continuation = continuation
        };

        ChatAssistantResponse response;

        // Sandbox outlives materialization; dispose on both paths.
        try
        {
            response = await InvokeAssistant(context, ct);

            var materialization = await MaterializeAttachmentsAsync(
                response, settings.ChatAssistant.MaxAttachments, discordUploadLimit, ct);
            ApplyAttachmentNotes(response, materialization);
        }
        finally
        {
            await sandbox.DisposeAsync();
            await WriteOverviewAsync(context);
        }

        return response;
    }

    /// <summary>
    /// Persists the run's overview after the sandbox is gone, on success and failure alike. Never
    /// throws: the answer has already been produced and this file is a convenience.
    /// </summary>
    private async Task WriteOverviewAsync(ChatAssistantContext context)
    {
        if (context.Overview is not { } overview)
            return;

        try
        {
            using var timeout = new CancellationTokenSource(OverviewWriteTimeout);
            await overviewWriter.WriteAsync(overview, timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not write the overview for session {SessionId}", overview.SessionId);
        }
    }

    /// <summary>
    /// Test seam: substitute the assistant invocation.
    /// </summary>
    internal virtual Task<ChatAssistantResponse> InvokeAssistant(
        ChatAssistantContext context, CancellationToken ct)
        => chatAssistant.Invoke(context, ct);

    /// <summary>
    /// Test seam: the bot's own user ID.
    /// </summary>
    internal virtual ulong? SelfUserId => gateway.Cache.User?.Id;

    /// <summary>
    /// What materialization will actually accept: the message limit, or the storage overflow limit
    /// when one is configured, whichever is larger.
    /// </summary>
    private long DeliveryLimit(long discordUploadLimit) =>
        Math.Max(discordUploadLimit, uploadService?.MaxFileSizeBytes ?? 0);

    /// <summary>
    /// Enforces MaxAttachments, then uploads to Discord or S3.
    /// </summary>
    internal async Task<AttachmentMaterializationResult> MaterializeAttachmentsAsync(
        ChatAssistantResponse response, int configuredMaxAttachments, long discordUploadLimit, CancellationToken ct)
    {
        var maxAttachments = Math.Max(0, configuredMaxAttachments);
        var maxUploadSize = DeliveryLimit(discordUploadLimit);
        var omittedCount = 0;
        var oversizedCount = 0;

        // Enforce the attachment budget before touching any bytes.
        if (response.Attachments.Count > maxAttachments)
        {
            foreach (var extra in response.Attachments.Skip(maxAttachments))
                await extra.Stream.DisposeAsync();

            omittedCount = response.Attachments.Count - maxAttachments;
            response.Attachments.RemoveRange(maxAttachments, omittedCount);
        }

        // Discord-bound bytes are buffered into bot-owned temp files so the container can stop.
        foreach (var att in response.Attachments)
        {
            var length = att.Length;

            if (length > maxUploadSize)
            {
                await att.Stream.DisposeAsync();
                oversizedCount++;
                continue;
            }

            if (length <= discordUploadLimit)
            {
                var tempPath = Path.Combine(
                    Path.GetTempPath(),
                    $"dotto-ai-{Guid.NewGuid():N}{Path.GetExtension(att.FileName)}");

                var temp = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.Read,
                    bufferSize: 81920,
                    FileOptions.DeleteOnClose | FileOptions.Asynchronous);

                try
                {
                    await att.Stream.CopyToAsync(temp, ct);
                    temp.Position = 0;
                }
                catch
                {
                    await temp.DisposeAsync();
                    throw;
                }
                finally
                {
                    await att.Stream.DisposeAsync();
                }

                att.DiscordAttachment = new AttachmentProperties(
                    att.FileName.SanitizeHttpHeaderValue(), temp);
            }
            else if (uploadService != null)
            {
                var extension = Path.GetExtension(att.FileName).TrimStart('.');
                var contentType = extension switch
                {
                    "mp4" => "video/mp4",
                    "webm" => "video/webm",
                    "mov" => "video/quicktime",
                    "gif" => "image/gif",
                    "png" => "image/png",
                    "jpg" or "jpeg" => "image/jpeg",
                    "mp3" => "audio/mpeg",
                    _ => "application/octet-stream"
                };

                try
                {
                    att.S3AttachmentUrl = await uploadService.UploadFile(
                        att.Stream, length, att.FileName, contentType, ct);
                }
                finally
                {
                    await att.Stream.DisposeAsync();
                }
            }
            else
            {
                await att.Stream.DisposeAsync();
            }
        }

        return new AttachmentMaterializationResult(
            omittedCount, oversizedCount, maxUploadSize, maxAttachments);
    }

    internal static void ApplyAttachmentNotes(
        ChatAssistantResponse response, AttachmentMaterializationResult materialization)
    {
        var (omittedCount, oversizedCount, maxUploadSize, maxAttachments) = materialization;

        if (omittedCount <= 0 && oversizedCount <= 0)
            return;

        var notes = new List<string>();
        if (omittedCount > 0)
            notes.Add($"{omittedCount} attachment(s) omitted (limit is {maxAttachments} per response).");
        if (oversizedCount > 0)
            notes.Add($"{oversizedCount} attachment(s) omitted (exceeds the {maxUploadSize} byte upload limit).");

        var note = string.Join(" ", notes);
        response.Response = response.Response.IsNullOrEmpty()
            ? note
            : $"{response.Response}\n\n{note}";
    }

    /// <summary>
    /// Records one row per file actually delivered (Discord attachment or S3 link).
    /// </summary>
    public async Task LogUploadedMedia(
        RestMessage sentMessage, ChatAssistantResponse response, ulong invokerUserId,
        bool recordMapping = true)
    {
        if (recordMapping)
            await RecordAnswerMessageAsync(sentMessage, response, invokerUserId);

        if (response.Attachments.IsEmpty() && sentMessage.Attachments.Count == 0)
            return;

        var createdOn = dateTimeProvider.UtcNow;
        var records = new List<DownloadedMediaRecord>();

        // Discord-bound attachments are uploaded in list order, so the Nth sent
        // attachment belongs to the Nth response attachment carrying one.
        var sentAttachments = sentMessage.Attachments.ToList();
        var discordBound = response.Attachments
            .Where(att => att.DiscordAttachment != null)
            .ToList();

        // Be defensive about count mismatches: log whatever pairs up.
        for (var i = 0; i < Math.Min(discordBound.Count, sentAttachments.Count); i++)
        {
            var att = discordBound[i];
            records.Add(new DownloadedMediaRecord
            {
                Id = default,
                ChannelId = sentMessage.ChannelId,
                MessageId = sentMessage.Id,
                DownloadedFrom = att.SourcePath ?? att.FileName,
                InvokerId = invokerUserId,
                MediaUrl = sentAttachments[i].Url,
                CreatedOn = createdOn,
            });
        }

        foreach (var att in response.Attachments)
        {
            if (att.S3AttachmentUrl is null)
                continue;

            records.Add(new DownloadedMediaRecord
            {
                Id = default,
                ChannelId = sentMessage.ChannelId,
                MessageId = sentMessage.Id,
                DownloadedFrom = att.SourcePath ?? att.FileName,
                InvokerId = invokerUserId,
                MediaUrl = att.S3AttachmentUrl.ToString(),
                CreatedOn = createdOn,
            });
        }

        var distinct = records
            .DistinctBy(record => record.MediaUrl)
            .ToList();

        if (distinct.IsEmpty())
            return;

        dbContext.DownloadedMedia.AddRange(distinct);
        await dbContext.SaveChangesAsync();
    }


    /// <summary>
    /// Records the delivered answer's message id → transcript mapping. Best effort: failures are
    /// logged and never fail the answer that was already delivered.
    /// </summary>
    public async Task RecordAnswerMessageAsync(
        RestMessage sentMessage, ChatAssistantResponse response, ulong transcriptOwnerId)
    {
        if (response.SessionId is not { } sessionId)
        {
            logger.LogWarning(
                "Answer message {MessageId} has no session id; it cannot be mapped for reply continuation",
                sentMessage.Id);
            return;
        }

        if (messageStore is null)
        {
            logger.LogWarning(
                "Message store is not configured; answer message {MessageId} cannot be mapped to session {SessionId}",
                sentMessage.Id, sessionId);
            return;
        }

        try
        {
            await messageStore.RecordAsync(sentMessage.Id, transcriptOwnerId, sessionId);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                exception,
                "Could not record AI message {MessageId} for session {SessionId} of {OwnerId}",
                sentMessage.Id, sessionId, transcriptOwnerId);
        }
    }

    internal readonly record struct AttachmentMaterializationResult(
        int OmittedCount, int OversizedCount, long MaxUploadSize, int MaxAttachments);

    /// <summary>
    /// The images of one message, for the assistant to see directly. Chosen by the declared
    /// content type: the sniffed bytes are the authority later, this only avoids shipping
    /// obviously non-image attachments.
    /// </summary>
    internal static IReadOnlyList<TriggeringImage> ImageAttachments(RestMessage? message)
    {
        if (message is null || message.Attachments.IsNullOrEmpty())
            return [];

        return message.Attachments
            .Where(attachment => attachment.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
            .Select(attachment => new TriggeringImage(attachment.FileName, attachment.Url.ToString()))
            .ToList();
    }

    private static XElement BuildSimpleHistoryElement(string username, string content)
    {
        return new XElement("message",
            new XAttribute("user", username),
            new XElement("content", content));
    }

    private static XElement ImageNoteElement(string text) => new("image", text);
    /// <summary>
    /// The notes are text the model must read before it decides an attachment is missing or a
    /// GIF is a still: they ride the same envelope as the prompt.
    /// </summary>
    private static XElement BuildImageNotes(IEnumerable<string> notes) =>
        new("image_notes", notes.Select(note => new XElement("note", note)));
}
