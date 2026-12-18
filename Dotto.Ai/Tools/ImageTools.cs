using System.ComponentModel;
using Dotto.Ai.Http;
using Dotto.Ai.Images;
using Dotto.Ai.Sandbox;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Dotto.Ai.Tools;

/// <summary>
/// The model's way to actually see an image: bytes fetched or read from the sandbox go through the
/// one image pipeline, and the successful ones are queued for the next delivery point.
/// </summary>
public class ImageTools(
    ImageInbox inbox,
    ImagePipeline pipeline,
    HttpImageFetcher fetcher,
    ISandbox sandbox,
    ILogger<ImageTools>? logger = null)
{
    private const long MaxSandboxImageBytes = 32L * 1024 * 1024;

    [Tool(ToolAttribute.ToolTypeFlag.UserAssistant, sandboxBacked: false)]
    [Description(
        "Read an image from a URL so you can see it. The image becomes visible on your next turn. " +
        "Accepts PNG, JPEG, WebP and GIF over http(s); an animated GIF is shown as its first frame. " +
        "Discord CDN links from the history work.")]
    public async Task<string> ReadImageFromUrl(
        [Description("Absolute http(s) URL of the image.")]
        string url,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new ToolFailureException($"`{url}` is not an absolute URL.");

        // Reading the same URL twice is a correction, not a mistake: the image is already in the
        // conversation, so say so instead of failing or queuing a second copy.
        if (inbox.HasLoaded(uri.AbsoluteUri))
        {
            return $"`{uri.Host}` was already loaded in this turn; you are looking at it already.";
        }

        if (!inbox.TryReserve(uri.AbsoluteUri, out var reason))
            throw new ToolFailureException($"Not reading `{uri.Host}`: {reason}.");

        try
        {
            var fetched = await fetcher.FetchAsync(uri, ct);
            var label = Path.GetFileName(fetched.FinalUri.AbsolutePath);
            if (string.IsNullOrWhiteSpace(label))
                label = fetched.FinalUri.Host;

            var image = await pipeline.LoadAsync(label, fetched.Bytes, ct);
            inbox.Enqueue(image);

            return image.Note is { } note
                ? $"Loaded `{label}`. {note}"
                : $"Loaded `{label}` ({image.Info.Width}x{image.Info.Height}); it is visible on your next turn.";
        }
        catch (Exception exception) when (exception is ImageFetchException or ImageRejectedException)
        {
            inbox.Release(uri.AbsoluteUri);
            throw new ToolFailureException(exception.Message);
        }
    }

    [Tool(ToolAttribute.ToolTypeFlag.UserAssistant)]
    [Description(
        "Read an image file from the sandbox so you can see it. The image becomes visible on your " +
        "next turn. Accepts PNG, JPEG, WebP and GIF; an animated GIF is shown as its first frame.")]
    public async Task<string> ReadImageFromSandbox(
        [Description("Sandbox path starting with /work/ or /storage/, e.g. \"/work/downloads/frame.png\".")]
        string sandboxPath,
        CancellationToken ct = default)
    {
        if (!IsValidSandboxPath(sandboxPath))
        {
            throw new ToolFailureException(
                "Invalid file path: path must be a sandbox-relative /work/... or /storage/... path " +
                "and must not contain '..' or a NUL character.");
        }

        if (inbox.HasLoaded(sandboxPath))
            return $"`{sandboxPath}` was already loaded in this turn; you are looking at it already.";

        if (!inbox.TryReserve(sandboxPath, out var reason))
            throw new ToolFailureException($"Not reading `{sandboxPath}`: {reason}.");

        try
        {
            ISandboxContainer container;
            try
            {
                container = await sandbox.EnsureStartedAsync(ct);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger?.LogError(exception, "Sandbox failed to start for ReadImageFromSandbox");
                throw new ToolFailureException(SandboxToolMessages.StartFailed);
            }

            var bytes = await ReadFileAsync(container, sandboxPath, ct);
            var image = await pipeline.LoadAsync(Path.GetFileName(sandboxPath), bytes, ct);
            inbox.Enqueue(image);

            return image.Note is { } note
                ? $"Loaded `{sandboxPath}`. {note}"
                : $"Loaded `{sandboxPath}` ({image.Info.Width}x{image.Info.Height}); " +
                  "it is visible on your next turn.";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Nothing reached the run, so the attempt must not spend the budget or block a retry.
            inbox.Release(sandboxPath);
            throw exception as ToolFailureException ?? new ToolFailureException(exception.Message);
        }
    }

    /// <summary>
    /// Reads at most the file the sandbox announced, refusing anything larger before copying it.
    /// </summary>
    private static async Task<byte[]> ReadFileAsync(
        ISandboxContainer container, string sandboxPath, CancellationToken ct)
    {
        SandboxFile file;
        try
        {
            file = await container.GetFileAsync(sandboxPath, ct);
        }
        catch (SandboxHttpException exception) when (exception.StatusCode == 404)
        {
            throw new ToolFailureException($"File not found: `{sandboxPath}`.");
        }

        await using (file.Stream)
        {
            if (file.Length > MaxSandboxImageBytes)
            {
                throw new ToolFailureException(
                    $"`{sandboxPath}` is {file.Length:N0} bytes, too large to read as an image.");
            }

            var buffer = new byte[file.Length];
            await file.Stream.ReadExactlyAsync(buffer, ct);
            return buffer;
        }
    }

    internal static bool IsValidSandboxPath(string path) =>
        !string.IsNullOrWhiteSpace(path)
        && (path.StartsWith("/work/", StringComparison.Ordinal)
            || path.StartsWith("/storage/", StringComparison.Ordinal))
        && !path.Contains("..")
        && !path.Contains('\0');
}

/// <summary>An image attached to the message that triggered the run.</summary>
public sealed record TriggeringImage(string Label, string Url);

/// <summary>
/// What the triggering message contributed: the image parts for the initial user message, and the
/// notes the model must read (an attachment that could not be loaded, an animation shown as one
/// frame).
/// </summary>
public sealed record TriggeringImageBatch(IReadOnlyList<AIContent> Contents, IReadOnlyList<string> Notes);

/// <summary>
/// Loads the triggering message's images through the same pipeline the tools use, so the budget,
/// the limits and the animation rule are the same whichever way an image arrives.
/// </summary>
public interface ITriggeringImageLoader
{
    Task<TriggeringImageBatch> LoadAsync(
        IReadOnlyList<TriggeringImage> images, CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed class TriggeringImageLoader(ImageInbox inbox, HttpImageFetcher fetcher, ImagePipeline pipeline)
    : ITriggeringImageLoader
{
    public async Task<TriggeringImageBatch> LoadAsync(
        IReadOnlyList<TriggeringImage> images, CancellationToken cancellationToken)
    {
        if (images.Count == 0)
            return new TriggeringImageBatch([], []);

        var contents = new List<AIContent>();
        var notes = new List<string>();

        foreach (var image in images)
        {
            if (!Uri.TryCreate(image.Url, UriKind.Absolute, out var uri))
            {
                notes.Add($"`{image.Label}` was not attached: its URL is not absolute.");
                continue;
            }

            if (!inbox.TryReserve(uri.AbsoluteUri, out var reason))
            {
                notes.Add($"`{image.Label}` was not attached: {reason}.");
                continue;
            }

            try
            {
                var fetched = await fetcher.FetchAsync(uri, cancellationToken);
                var loaded = await pipeline.LoadAsync(image.Label, fetched.Bytes, cancellationToken);
                contents.Add(loaded.Content);

                if (loaded.Note is { } note)
                    notes.Add(note);
            }
            catch (Exception exception) when (exception is ImageFetchException or ImageRejectedException)
            {
                inbox.Release(uri.AbsoluteUri);
                notes.Add(exception.Message);
            }
        }

        return new TriggeringImageBatch(contents, notes);
    }
}
