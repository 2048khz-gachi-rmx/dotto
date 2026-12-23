using System.Security.Cryptography;
using Dotto.Application.Abstractions.Ai;

namespace Dotto.Ai.Agents.Base;

/// <summary>
/// Short session ids: six base62 characters, short enough to read out of a footer and type into
/// a follow-up message.
/// </summary>
public static class SessionIds
{
    private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    public const int Length = 6;

    private const int Attempts = 3;

    public static string New() => string.Create(Length, 0, (span, _) =>
    {
        for (var i = 0; i < span.Length; i++)
            span[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
    });

    /// <summary>
    /// An id the author does not already have. A store that cannot answer — or three collisions in
    /// a row — yields an unverified id rather than failing the run: the row write refuses to
    /// overwrite, so the only cost is that this session may not be storable.
    /// </summary>
    public static async Task<string> MintAsync(
        ISessionHistoryStore store, ulong authorId, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var id = New();
            try
            {
                if (!await store.ExistsAsync(authorId, id, ct))
                    return id;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return id;
            }
        }

        return New();
    }
}
