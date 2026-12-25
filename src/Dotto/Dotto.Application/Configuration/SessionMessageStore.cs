using Dotto.Application.Abstractions.Ai;
using Dotto.Domain.Entities;
using Dotto.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Dotto.Application.Configuration;

internal sealed class SessionMessageStore(
    DottoDbContext dbContext,
    ILogger<SessionMessageStore> logger) : ISessionMessageStore
{
    public async Task RecordAsync(
        ulong messageId,
        ulong transcriptOwnerId,
        string transcriptSessionId,
        CancellationToken ct = default)
    {
        var mapping = new AiSessionMessage
        {
            MessageId = messageId,
            TranscriptOwnerId = transcriptOwnerId,
            TranscriptSessionId = transcriptSessionId
        };

        dbContext.AiSessionMessages.Add(mapping);

        try
        {
            await dbContext.SaveChangesAsync(ct);
        }
        catch (DbUpdateException exception)
            when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Duplicate message ids are idempotent: the first mapping for a message wins.
            dbContext.Entry(mapping).State = EntityState.Detached;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            dbContext.Entry(mapping).State = EntityState.Detached;
            logger.LogWarning(
                exception,
                "Could not record AI message {MessageId} as session {SessionId} of {OwnerId}",
                messageId, transcriptSessionId, transcriptOwnerId);
        }
        finally
        {
            if (dbContext.Entry(mapping).State != EntityState.Detached)
                dbContext.Entry(mapping).State = EntityState.Detached;
        }
    }

    public Task<SessionMessageMapping?> FindAsync(ulong messageId, CancellationToken ct = default) =>
        dbContext.AiSessionMessages
            .AsNoTracking()
            .Where(message => message.MessageId == messageId)
            .Select(message => new SessionMessageMapping(
                message.TranscriptOwnerId, message.TranscriptSessionId))
            .FirstOrDefaultAsync(ct);
}
