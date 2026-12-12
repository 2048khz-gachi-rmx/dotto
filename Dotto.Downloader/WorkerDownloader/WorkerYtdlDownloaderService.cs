using System.Text.Json;
using Dotto.Common;
using Dotto.Common.Exceptions;
using Dotto.Infrastructure.Downloader.Contracts.Abstractions;
using Dotto.Infrastructure.Downloader.Contracts.Models;
using Dotto.Infrastructure.Downloader.Contracts.Models.Metadata;
using Dotto.Infrastructure.Downloader.YtdlDownloader;
using Dotto.MediaWorker;

namespace Dotto.Infrastructure.Downloader.WorkerDownloader;

/// <summary>
/// yt-dlp runs in the media worker. Metadata is probed first so the existing
/// <see cref="YtdlFormatPicker"/> keeps owning format selection, then only the
/// selected formats are downloaded.
/// </summary>
public class WorkerYtdlDownloaderService(IMediaWorkerClient client) : IDownloaderService
{
    private readonly YtdlFormatPicker _formatPicker = new();

    public async Task<IList<DownloadedMedia>> Download(
        string query, DownloadOptions options, CancellationToken cancellationToken = default)
    {
        // Keep in sync with the worker's MEDIA_MAX_DOWNLOAD_ENTRIES default.
        var maxEntries = (int)Math.Clamp(options.MaxDownloads, 1, 20);
        List<WorkerProbeEntry> probed;
        try
        {
            probed = [.. await client.ProbeAsync(query, maxEntries, cancellationToken)];
        }
        catch (MediaWorkerException ex)
        {
            throw MapWorkerError(ex);
        }

        if (probed.Count == 0)
            throw new ApplicationException("yt-dlp returned no entries");

        var picked = new List<(WorkerProbeEntry Entry, DownloadedMediaMetadata Metadata, YtdlFormatPicker.PickedFormat Format)>(
            probed.Count);

        foreach (var entry in probed)
        {
            DownloadedMediaMetadata metadata;
            try
            {
                metadata = JsonSerializer.Deserialize<DownloadedMediaMetadata>(entry.InfoJson)
                           ?? throw new ApplicationException($"failed to parse metadata for video #{entry.Index}");
            }
            catch (JsonException)
            {
                throw new ApplicationException($"failed to parse metadata for video #{entry.Index}");
            }

            var format = _formatPicker.PickFormat(metadata, options)
                         ?? throw new ApplicationException($"failed to pick format for video #{entry.Index}");

            picked.Add((entry, metadata, format));
        }

        WorkerDownloadJob job;
        try
        {
            job = await client.StartDownloadAsync(
                query,
                [.. picked.Select(p => new WorkerDownloadSelection(
                    p.Entry, p.Format.FormatString, p.Format.MergeOutputFormat))],
                cancellationToken);
        }
        catch (MediaWorkerException ex)
        {
            throw MapWorkerError(ex);
        }

        var files = job.Files.ToDictionary(file => file.Index);

        try
        {
            var media = new List<DownloadedMedia>(picked.Count);
            foreach (var (entry, metadata, format) in picked)
            {
                if (!files.TryGetValue(entry.Index, out var file))
                    throw new ApplicationException($"media worker did not return file #{entry.Index}");

                media.Add(new DownloadedMedia
                {
                    Video = await job.OpenFileAsync(file, cancellationToken),
                    FileSize = file.Size,
                    Number = entry.Index,
                    Metadata = metadata,
                    VideoFormat = format.VideoFormat,
                    AudioFormat = format.AudioFormat,
                    FileExtension = file.Extension is { Length: > 0 } extension ? "." + extension : null,
                });
            }

            return media;
        }
        catch
        {
            // Nothing will open the remaining files; delete the job now instead
            // of waiting for the worker's retention window. Cleanup is best
            // effort and must not hide the download/stream error.
            try
            {
                await job.ReleaseAsync(CancellationToken.None);
            }
            catch (ServiceUnavailableException)
            {
            }
            throw;
        }
    }

    /// <summary>
    /// Maps worker-side failures (yt-dlp errors, URL-policy rejections, limits)
    /// onto <see cref="ApplicationException"/> so <c>MediaDownloader</c> records
    /// the error and falls through to the next downloader instead of aborting
    /// the whole chain. The worker's error details become the inner
    /// exception's message.
    /// </summary>
    private static ApplicationException MapWorkerError(MediaWorkerException ex)
        => ex.Details is { Length: > 0 } details
            ? new ApplicationException(ex.Message, new Exception(details))
            : new ApplicationException(ex.Message);
}
