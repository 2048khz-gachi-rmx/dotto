using Dotto.Application.Abstractions.Ai;
using Dotto.Domain.Entities;
using Dotto.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Dotto.Application.Configuration;

internal sealed class SessionHistoryStore(
    DottoDbContext dbContext,
    ILogger<SessionHistoryStore> logger) : ISessionHistoryStore
{
    public Task<bool> ExistsAsync(ulong authorId, string sessionId, CancellationToken ct = default) =>
        dbContext.SessionHistories.AnyAsync(
            history => history.AuthorId == authorId && history.SessionId == sessionId, ct);

    public Task<StoredSessionHistory?> LoadAsync(
        ulong authorId, string sessionId, CancellationToken ct = default) =>
        dbContext.SessionHistories
            .AsNoTracking()
            .Where(history => history.AuthorId == authorId && history.SessionId == sessionId)
            .Select(history => new StoredSessionHistory(
                history.AuthorId, history.SessionId, history.Data, history.CreatedOn))
            .FirstOrDefaultAsync(ct);

    public async Task<bool> SaveAsync(
        ulong authorId, string sessionId, string data, DateTime createdOn, CancellationToken ct = default)
    {
        var history = new SessionHistory
        {
            AuthorId = authorId,
            SessionId = sessionId,
            Data = data,
            CreatedOn = createdOn
        };

        dbContext.SessionHistories.Add(history);

        try
        {
            await dbContext.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException exception)
            when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            dbContext.Entry(history).State = EntityState.Detached;

            // The same run retrying its write replaces its own row; anything else is a different
            // session that happened to mint the same id, and must never be overwritten.
            if (await IsSameRunAsync(authorId, sessionId, createdOn, ct))
            {
                await dbContext.SessionHistories
                    .Where(row => row.AuthorId == authorId && row.SessionId == sessionId)
                    .ExecuteUpdateAsync(row => row.SetProperty(h => h.Data, data), ct);

                return true;
            }

            logger.LogWarning(
                "Session {SessionId} of {AuthorId} was already stored; history not written",
                sessionId, authorId);
            return false;
        }
        finally
        {
            // The context outlives the call; a tracked row would collide with a later insert.
            if (dbContext.Entry(history).State != EntityState.Detached)
                dbContext.Entry(history).State = EntityState.Detached;
        }
    }

    public async Task<bool> UpdateContinuationAsync(
        ulong authorId,
        string sessionId,
        string data,
        DateTime originalCreatedOn,
        CancellationToken ct = default)
    {
        var updated = await dbContext.SessionHistories
            .Where(row => row.AuthorId == authorId
                          && row.SessionId == sessionId
                          && row.CreatedOn == originalCreatedOn)
            .ExecuteUpdateAsync(row => row.SetProperty(h => h.Data, data), ct);

        if (updated == 0)
        {
            logger.LogWarning(
                "Continuation of session {SessionId} of {AuthorId} from {CreatedOn:o} was refused; " +
                "the stored row changed or is missing",
                sessionId, authorId, originalCreatedOn);
            return false;
        }

        return true;
    }

    private Task<bool> IsSameRunAsync(
        ulong authorId, string sessionId, DateTime createdOn, CancellationToken ct) =>
        dbContext.SessionHistories
            .AsNoTracking()
            .AnyAsync(row => row.AuthorId == authorId
                             && row.SessionId == sessionId
                             && row.CreatedOn == createdOn, ct);
}
