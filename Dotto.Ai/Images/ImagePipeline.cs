using System.ComponentModel.DataAnnotations;
using Dotto.Common.Exceptions;
using Dotto.MediaWorker;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Dotto.Ai.Images;

/// <summary>
/// Limits for images read into a run. Bound from <c>Ai:Images</c> at startup, like
/// <c>Ai:Sandbox</c>: these guard the shared bot process, so a guild must not be able to raise them.
/// </summary>
public class ImageOptions
{
    /// <summary>Largest image accepted, whether fetched, read from the sandbox, or attached.</summary>
    [Range(64 * 1024, 32 * 1024 * 1024)]
    public long MaxBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>Longest edge an image may keep; a larger one is downscaled by the media worker.</summary>
    [Range(64, 8192)]
    public int MaxDimension { get; set; } = 2048;

    /// <summary>Images one invocation may load, triggering attachments included.</summary>
    [Range(1, 32)]
    public int MaxImagesPerInvocation { get; set; } = 4;

    /// <summary>Width times height above which an image is refused without decoding it.</summary>
    [Range(1_000_000, long.MaxValue)]
    public long MaxSourcePixels { get; set; } = 50_000_000;

    /// <summary>One URL fetch, headers and body together.</summary>
    [Range(typeof(TimeSpan), "00:00:01", "00:05:00")]
    public TimeSpan FetchTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Redirect hops followed, each one revalidated before it is requested.</summary>
    [Range(0, 10)]
    public int MaxRedirects { get; set; } = 3;
}

public enum ImageAction
{
    /// <summary>The bytes go to the model as they are: nothing to fix, nothing to lose.</summary>
    PassThrough,

    /// <summary>The media worker must re-encode them (too large to send, or animated).</summary>
    Normalize
}

/// <summary>
/// What to do with probed bytes. Decided from the header alone, so an image is rejected for its
/// declared size before anything decodes it.
/// </summary>
public static class ImageDecision
{
    public static ImageAction Decide(ImageInfo info, long byteCount, ImageOptions options)
    {
        if (info.Width <= 0 || info.Height <= 0)
            throw new ImageFormatException("the image header reports no pixels");

        if (info.Pixels > options.MaxSourcePixels)
        {
            throw new ImageFormatException(
                $"the image is {info.Width}x{info.Height} " +
                $"({info.Pixels:N0} pixels), above the {options.MaxSourcePixels:N0}-pixel limit");
        }

        // Animated images always go through the worker: the model only takes a still, so the
        // first frame has to be extracted (and WebP animation retagged as a static PNG).
        if (info.Animated)
            return ImageAction.Normalize;

        if (byteCount > options.MaxBytes)
        {
            throw new ImageFormatException(
                $"the image is {byteCount:N0} bytes, above the {options.MaxBytes:N0}-byte limit");
        }

        // A still image under both caps is sent untouched: no transcode, no worker round trip,
        // and no chance for a re-encode to change what the model sees.
        return info.Width <= options.MaxDimension && info.Height <= options.MaxDimension
            ? ImageAction.PassThrough
            : ImageAction.Normalize;
    }
}

/// <summary>An image the pipeline refused, with the reason the model gets to read.</summary>
public sealed class ImageRejectedException(string message) : Exception(message);

/// <summary>
/// One image ready for the model: the bytes as image content, the sniffed facts, and the sentence
/// that tells the model what it is looking at when the source was animated.
/// </summary>
public sealed record LoadedImage(
    string Label,
    DataContent Content,
    ImageInfo Info,
    long Size,
    bool Animated,
    int FrameCount)
{
    /// <summary>
    /// What the model must be told alongside the bytes: an animation is shown as one frame, never
    /// as the thing that moves.
    /// </summary>
    public string? Note => Animated
        ? FrameCount > 0
            ? $"`{Label}` is animated ({FrameCount} frames); you are looking at its first frame."
            : $"`{Label}` is animated; you are looking at its first frame."
        : null;
}

/// <summary>
/// The images one invocation may still load, and the ones waiting to be appended to the run.
/// <para>
/// Scoped, one per invocation. The budget is shared with the triggering message's attachments, so
/// four attachments plus four tool calls cannot put eight images in front of the model, and a
/// source read twice (the same URL, the same sandbox path) is delivered once.
/// </para>
/// </summary>
public sealed class ImageInbox(int limit)
{
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly List<LoadedImage> _pending = [];

    /// <summary>Images this invocation may still take, triggering attachments included.</summary>
    public int Remaining { get; private set; } = limit;

    public int Limit { get; } = limit;

    public IReadOnlyList<LoadedImage> Pending => _pending;

    /// <summary>Claims one image of the budget. A source already claimed is refused here.</summary>
    /// <param name="sourceKey">Normalized URL or sandbox path identifying the source.</param>
    /// <param name="reason">Why the claim failed, when it did.</param>
    public bool TryReserve(string sourceKey, out string? reason)
    {
        if (_seen.Contains(sourceKey))
        {
            reason = $"`{sourceKey}` has already been loaded this turn";
            return false;
        }

        if (Remaining <= 0)
        {
            reason = $"this run's limit of {Limit} images has been reached";
            return false;
        }

        _seen.Add(sourceKey);
        Remaining--;
        reason = null;
        return true;
    }

    /// <summary>Whether this source was already loaded in this invocation.</summary>
    public bool HasLoaded(string sourceKey) => _seen.Contains(sourceKey);

    /// <summary>
    /// Releases a claim for a source that turned out to be unloadable, so a failed attempt does
    /// not spend the budget or block a retry.
    /// </summary>
    public void Release(string sourceKey)
    {
        if (_seen.Remove(sourceKey))
            Remaining++;
    }

    /// <summary>Queues a loaded image for the next delivery point.</summary>
    public void Enqueue(LoadedImage image) => _pending.Add(image);

    /// <summary>
    /// Takes everything pending. The images leave the inbox here so a second delivery point in the
    /// same turn cannot append the same bytes twice.
    /// </summary>
    public IReadOnlyList<LoadedImage> Drain()
    {
        if (_pending.Count == 0)
            return [];

        var drained = _pending.ToArray();
        _pending.Clear();
        return drained;
    }
}

/// <summary>What a delivery point appends: image content plus the notes that explain it.</summary>
public static class ImageMessages
{
    /// <summary>
    /// One user message carrying every image drained at this point. They ride a user message
    /// rather than the tool result because a Chat Completions tool message is text-only.
    /// </summary>
    public static ChatMessage Build(IReadOnlyList<LoadedImage> images)
    {
        var contents = new List<AIContent>(images.Count + 1);
        contents.Add(new TextContent(Describe(images)));

        foreach (var image in images)
            contents.Add(image.Content);

        return new ChatMessage(ChatRole.User, contents);
    }

    private static string Describe(IReadOnlyList<LoadedImage> images)
    {
        var lines = images.Select(image => image.Note is { } note
            ? $"- {note}"
            : $"- `{image.Label}` ({image.Info.Width}x{image.Info.Height}).");

        return "Images you asked to read, attached to this message:\n" + string.Join("\n", lines);
    }
}

/// <summary>
/// The one path bytes take into a run: sniff, judge from the header, normalize only when the bytes
/// cannot be sent as they are, and hand back content plus the note the model needs.
/// <para>
/// Stateless, so it is a singleton: the per-run budget and deduplication live in
/// <see cref="ImageInbox"/>, and every decode happens in the media worker, never here.
/// </para>
/// </summary>
public sealed class ImagePipeline(
    ImageOptions options,
    IMediaWorkerClient mediaWorker,
    ILogger<ImagePipeline>? logger = null)
{
    public async Task<LoadedImage> LoadAsync(
        string label, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        ImageInfo info;
        ImageAction action;
        try
        {
            info = ImageProbe.Probe(bytes.Span);
            action = ImageDecision.Decide(info, bytes.Length, options);
        }
        catch (ImageFormatException exception)
        {
            throw new ImageRejectedException($"{label} could not be loaded: {exception.Message}.");
        }

        if (action == ImageAction.PassThrough)
        {
            return new LoadedImage(
                label,
                new DataContent(bytes, info.Format.MediaType()),
                info,
                bytes.Length,
                Animated: false,
                FrameCount: 1);
        }

        return await NormalizeAsync(label, bytes, info, cancellationToken);
    }

    private async Task<LoadedImage> NormalizeAsync(
        string label, ReadOnlyMemory<byte> bytes, ImageInfo info, CancellationToken cancellationToken)
    {
        // PNG and JPEG keep their container; WebP and every animation become a still PNG, which is
        // what makes an animated WebP sendable at all.
        var format = info.Format == ImageFormat.Jpeg ? "jpeg" : "png";

        WorkerImageResult normalized;
        try
        {
            await using var source = new MemoryStream(bytes.ToArray(), writable: false);
            normalized = await mediaWorker.NormalizeImageAsync(
                source, bytes.Length, options.MaxDimension, format, info.Animated, cancellationToken);
        }
        catch (Exception exception) when (exception is MediaWorkerException or ServiceUnavailableException)
        {
            logger?.LogWarning(exception, "Could not normalize image {Label}", label);
            throw new ImageRejectedException(
                $"{label} needs to be resized before it can be read, and the media worker is unavailable.");
        }

        await using (normalized.Stream)
        {
            if (normalized.Size > options.MaxBytes)
            {
                throw new ImageRejectedException(
                    $"{label} is still {normalized.Size:N0} bytes after resizing, above the " +
                    $"{options.MaxBytes:N0}-byte limit.");
            }

            var buffer = new byte[normalized.Size];
            await normalized.Stream.ReadExactlyAsync(buffer, cancellationToken);

            return new LoadedImage(
                label,
                new DataContent(buffer, normalized.MediaType),
                new ImageInfo(
                    format == "jpeg" ? ImageFormat.Jpeg : ImageFormat.Png,
                    normalized.Width > 0 ? normalized.Width : info.Width,
                    normalized.Height > 0 ? normalized.Height : info.Height,
                    normalized.Animated,
                    normalized.FrameCount),
                buffer.Length,
                normalized.Animated,
                normalized.FrameCount);
        }
    }
}
