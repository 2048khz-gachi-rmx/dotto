using Dotto.Ffmpeg.Contracts;
using Dotto.Common;
using NetCord.Rest;

namespace Dotto.Discord.Models.Compress;

public class CompressMediaResult<T> : IAsyncDisposable
    where T : IMessageProperties
{
    public required T Message { get; init; }

    public List<AttachmentProperties> AttachedVideos { get; init; } = [];

    /// <summary>
    /// Encoded streams backing <see cref="AttachedVideos"/>; disposed after the
    /// message is sent.
    /// </summary>
    public IList<CompressionResult> Results { get; init; } = [];

    public bool HasAnyMedia => !AttachedVideos.IsEmpty();

    public async ValueTask DisposeAsync()
    {
        foreach (var result in Results)
            await result.OutputStream.DisposeAsync();

        Results.Clear();
    }
}
