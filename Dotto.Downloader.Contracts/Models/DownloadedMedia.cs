using Dotto.Infrastructure.Downloader.Contracts.Models.Metadata;

namespace Dotto.Infrastructure.Downloader.Contracts.Models;

public record DownloadedMedia : IDisposable, IAsyncDisposable
{
    public required Stream Video { get; init; }
    public required long? FileSize { get; init; }

    /// <summary>
    /// Video index. Starts at 1
    /// </summary>
    public required int Number { get; init; }
    public required DownloadedMediaMetadata Metadata { get; init; }
    public required FormatData? VideoFormat { get; init; }
    public required FormatData? AudioFormat { get; init; }

    /// <summary>
    /// Extension of the file the downloader actually wrote, without the dot. Null when the
    /// downloader does not report one.
    /// </summary>
    public string? FileExtension { get; init; }

    public void Dispose()
    {
        Video.Dispose();
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        await Video.DisposeAsync();
    }

    public string GetExtension()
    {
        // What the downloader produced beats what was requested: a picker chooses an mp4-video +
        // opus-audio pair and yt-dlp then merges it into a container neither format named.
        if (FileExtension is { Length: > 0 } produced)
            return produced.TrimStart('.');

        var extension = (VideoFormat ?? AudioFormat)?.Extension
                        ?? Metadata.Extension?.TrimStart('.')
                        ?? "mp4";
        
        if (VideoFormat == null && AudioFormat?.AudioCodec == "opus")
        {
            // HACK: discord doesn't embed webm's with audio-only
            extension = "opus";
        }

        return extension;
    }

    public string GetFileName()
        => (Metadata.Title ?? Guid.NewGuid().ToString("N")) + $".{GetExtension()}";

    public string? GetResolution()
        => VideoFormat?.Resolution
           ?? (AudioFormat?.AudioBitrate != null
               ? $"{Math.Ceiling(AudioFormat.AudioBitrate.Value)}kbps"
               : null);

    public string? GetCodec()
        => VideoFormat?.VideoCodec ?? AudioFormat?.AudioCodec;
}