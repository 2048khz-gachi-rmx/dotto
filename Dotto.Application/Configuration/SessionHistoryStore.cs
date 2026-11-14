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

    public Task<string?> LoadAsync(ulong authorId, string sessionId, CancellationToken ct = default) =>
        dbContext.SessionHistories
            .AsNoTracking()
            .Where(history => history.AuthorId == authorId && history.SessionId == sessionId)
            .Select(history => history.Data)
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
            // The id was taken between minting and writing. Never overwrite: the run's history is
            // simply not stored, and the answer already went out with an unverified id.
            logger.LogWarning(
                "Session {SessionId} of {AuthorId} was already stored; history not written",
                sessionId, authorId);
            return false;
        }
        finally
        {
            // The context outlives the call; a tracked row would collide with a later insert.
            dbContext.Entry(history).State = EntityState.Detached;
        }
    }
}
