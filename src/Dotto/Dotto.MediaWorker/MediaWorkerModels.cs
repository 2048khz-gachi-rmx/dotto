namespace Dotto.MediaWorker;

/// <summary>
/// The worker replied with an error (non-2xx), or sent no body where one was
/// required. <see cref="Details"/> has the worker's error text, if it sent any.
/// </summary>
public sealed class MediaWorkerException(int statusCode, string message, string? details = null)
    : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string? Details { get; } = details;
}

/// <summary>One entry of a probe reply: its position in the playlist and the raw yt-dlp info JSON.</summary>
public sealed record WorkerProbeEntry(int Index, string InfoJson);

/// <summary>One file of a download job: its entry index, size in bytes and file extension.</summary>
public sealed record WorkerFileInfo(int Index, long Size, string? Extension);

/// <summary>A picked download: the probe entry, the yt-dlp format string to download for it, and the container to merge into (null = yt-dlp's choice).</summary>
public sealed record WorkerDownloadSelection(WorkerProbeEntry Entry, string Format, string? MergeOutputFormat = null);

/// <summary>An encode result: the output stream, both sizes, and the output file extension.</summary>
public sealed record WorkerCompressionResult(
    Stream Stream,
    long OriginalSize,
    long CompressedSize,
    string Extension);

/// <summary>
/// A normalized still image: its encoded bytes, the media type to send with them, the size, the
/// output extension, and whether the source was animated (with its frame count, 0 when unknown).
/// </summary>
public sealed record WorkerImageResult(
    Stream Stream,
    long Size,
    string MediaType,
    string Extension,
    int Width,
    int Height,
    bool Animated,
    int FrameCount);

/// <summary>The media worker API as the bot uses it: probe a query, download selected entries, compress a stream.</summary>
public interface IMediaWorkerClient
{
    Task<IReadOnlyList<WorkerProbeEntry>> ProbeAsync(
        string query, int maxEntries, CancellationToken cancellationToken = default);

    Task<WorkerDownloadJob> StartDownloadAsync(
        string query,
        IReadOnlyList<WorkerDownloadSelection> entries,
        CancellationToken cancellationToken = default);

    Task<WorkerCompressionResult> CompressAsync(
        Stream input,
        long? length,
        string method,
        int crf,
        int audioBitrateKbps,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Scales a still image to fit <paramref name="maxDimension"/> (never up), or takes the first
    /// frame of an animation. The bot decides pass-through itself; this is only called when the
    /// bytes must change, and every decode happens on the worker.
    /// </summary>
    Task<WorkerImageResult> NormalizeImageAsync(
        Stream input,
        long length,
        int maxDimension,
        string format,
        bool animated,
        CancellationToken cancellationToken = default);
}
