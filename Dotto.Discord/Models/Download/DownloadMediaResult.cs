using Dotto.Common;
using Dotto.Infrastructure.Downloader.Contracts.Models;
using NetCord.Rest;

namespace Dotto.Discord.Models.Download;

public class DownloadMediaResult<T> : IAsyncDisposable
    where T : IMessageProperties
{
    /// <summary>
    /// Generated message to respond with
    /// </summary>
    public required T Message { get; init; }

    /// <summary>
    /// What URL these medias were downloaded from
    /// </summary>
    public required Uri SourceUrl { get; init; }

    /// <summary>
    /// Downloaded streams backing the attachments/uploads. They stay open until
    /// the message has been sent, then the caller disposes this result.
    /// </summary>
    public IList<DownloadedMedia> Media { get; init; } = [];

    /// <summary>
    /// Videos uploaded to external storage
    /// </summary>
    public List<Uri> ExternalVideos { get; init; } = [];

    /// <summary>
    /// Videos uploaded to Discord
    /// </summary>
    public List<AttachmentProperties> AttachedVideos { get; init; } = [];

    /// <summary>
    /// Does this message contain any media?
    /// The media may be contained in the message itself, so just checking ExternalVideos/AttachedVideos isn't enough
    /// </summary>
    public bool HasAnyMedia
    {
        get => !ExternalVideos.IsEmpty() || !AttachedVideos.IsEmpty() || _hasAnyMedia;
        set => _hasAnyMedia = value;
    }

    private bool _hasAnyMedia;

    public async ValueTask DisposeAsync()
    {
        foreach (var media in Media)
            await media.DisposeAsync();

        Media.Clear();
    }
}
