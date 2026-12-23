using System.Net.Http.Json;
using System.Text.Json;
using Dotto.Common.Exceptions;
using Microsoft.Extensions.Logging;

namespace Dotto.MediaWorker;

/// <summary>HTTP client for the media worker, the only way the bot touches it.</summary>
public sealed class MediaWorkerClient : IMediaWorkerClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    private readonly MediaWorkerSettings _settings;
    private readonly ILogger<MediaWorkerClient>? _logger;
    private readonly HttpClient _http;

    internal TimeSpan StreamIdleTimeout => _settings.StreamIdleTimeout;

    public MediaWorkerClient(MediaWorkerSettings settings, ILogger<MediaWorkerClient>? logger = null)
        : this(settings, null, logger)
    {
    }

    internal MediaWorkerClient(
        MediaWorkerSettings settings,
        HttpMessageHandler? handler,
        ILogger<MediaWorkerClient>? logger = null)
    {
        _settings = settings;
        _logger = logger;

        var httpHandler = handler ?? new SocketsHttpHandler
        {
            // Never let the worker redirect the bot elsewhere.
            AllowAutoRedirect = false,
            UseCookies = false,
            // An environment proxy would bypass the private bridge.
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

        _http = new HttpClient(httpHandler)
        {
            BaseAddress = new Uri(settings.BaseUrl.TrimEnd('/') + "/"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public async Task<IReadOnlyList<WorkerProbeEntry>> ProbeAsync(
        string query, int maxEntries, CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "probe")
        {
            Content = JsonContent.Create(new ProbeRequest(query, maxEntries), options: JsonOptions),
        };

        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await ThrowIfErrorAsync(response, cancellationToken);

        var payload = await response.Content.ReadFromJsonAsync<ProbeResponse>(JsonOptions, cancellationToken);
        return payload?.Entries ?? [];
    }

    public async Task<WorkerDownloadJob> StartDownloadAsync(
        string query,
        IReadOnlyList<WorkerDownloadSelection> entries,
        CancellationToken cancellationToken = default)
    {
        var selections = entries
            .Select(entry => new DownloadSelectionRequest(
                entry.Entry.Index, entry.Entry.InfoJson, entry.Format, entry.MergeOutputFormat))
            .ToList();
        var request = new HttpRequestMessage(HttpMethod.Post, "download")
        {
            Content = JsonContent.Create(new DownloadRequest(query, selections), options: JsonOptions),
        };

        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        await ThrowIfErrorAsync(response, cancellationToken);

        var payload = await response.Content.ReadFromJsonAsync<DownloadResponse>(JsonOptions, cancellationToken)
                      ?? throw new MediaWorkerException(502, "media worker returned an empty download reply");

        var files = payload.Files.OrderBy(file => file.Index).ToList();
        return new WorkerDownloadJob(this, payload.JobId, files);
    }

    /// <summary>Opens one job file's GET immediately. The ASGI worker serves all of a job's streams concurrently.</summary>
    internal async Task<Stream> OpenJobFileAsync(
        string jobId, WorkerFileInfo file, Action onDispose, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Get, $"jobs/{Uri.EscapeDataString(jobId)}/files/{file.Index}");
        var response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        try
        {
            await ThrowIfErrorAsync(response, cancellationToken);
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return new ResponseOwningStream(
                stream, response, request, null, _settings.StreamIdleTimeout, file.Size, onDispose);
        }
        catch
        {
            response.Dispose();
            request.Dispose();
            throw;
        }
    }

    internal async Task ReleaseJobAsync(string jobId, CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, $"jobs/{Uri.EscapeDataString(jobId)}");
        using var _ = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
    }

    internal void ReleaseJobInBackground(string jobId)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await ReleaseJobAsync(jobId, timeout.Token);
            }
            catch (Exception exception)
            {
                // Best effort: the worker's retention reaper is the backstop.
                _logger?.LogDebug(exception, "Failed to release media worker job {JobId}", jobId);
            }
        });
    }

    public async Task<WorkerCompressionResult> CompressAsync(
        Stream input,
        long? length,
        string method,
        int crf,
        int audioBitrateKbps,
        CancellationToken cancellationToken = default)
    {
        // The worker rejects chunked bodies (411), so input of unknown length
        // is spooled to a temp file first. The spool is deleted when the
        // request (or the result stream that now owns it) is disposed.
        FileStream? spool = null;
        Stream content;
        if (length is null)
        {
            spool = await SpoolToTempFileAsync(input, cancellationToken);
            content = spool;
            length = spool.Length;
        }
        else
        {
            // Request disposal must not dispose the caller's stream.
            content = new NonDisposingStream(input);
        }

        var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"compress?method={Uri.EscapeDataString(method)}&crf={crf}&audio_bitrate_kbps={audioBitrateKbps}")
        {
            Content = new StreamContent(content, 81920) { Headers = { ContentLength = length } },
        };

        HttpResponseMessage response;
        try
        {
            response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch
        {
            request.Dispose();
            throw;
        }

        try
        {
            await ThrowIfErrorAsync(response, cancellationToken);

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var originalSize = ReadLongHeader(response, "X-Original-Size", length.Value);
            var compressedSize = ReadLongHeader(response, "X-Compressed-Size", response.Content.Headers.ContentLength ?? 0);
            var extension = response.Headers.TryGetValues("X-Extension", out var values)
                ? values.FirstOrDefault() ?? "bin"
                : "bin";

            // Ownership of response, request and spool moves to the returned stream; disposing it releases everything.
            return new WorkerCompressionResult(
                new ResponseOwningStream(stream, response, request, content, _settings.StreamIdleTimeout, compressedSize),
                originalSize,
                compressedSize,
                extension);
        }
        catch
        {
            response.Dispose();
            request.Dispose();
            throw;
        }
    }

    public async Task<WorkerImageResult> NormalizeImageAsync(
        Stream input,
        long length,
        int maxDimension,
        string format,
        bool animated,
        CancellationToken cancellationToken = default)
    {
        var query = $"image/normalize?max_dimension={maxDimension}" +
                    $"&format={Uri.EscapeDataString(format)}&animated={(animated ? 1 : 0)}";

        // The worker rejects chunked bodies, so the length it needs comes from the caller's own
        // metadata (a fetched Content-Length or the sandbox's announced size).
        var request = new HttpRequestMessage(HttpMethod.Put, query)
        {
            Content = new StreamContent(new NonDisposingStream(input), 81920)
            {
                Headers = { ContentLength = length }
            },
        };

        HttpResponseMessage response;
        try
        {
            response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch
        {
            request.Dispose();
            throw;
        }

        try
        {
            await ThrowIfErrorAsync(response, cancellationToken);

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var size = ReadLongHeader(response, "X-Output-Size", response.Content.Headers.ContentLength ?? 0);
            var extension = ReadHeader(response, "X-Extension", format);

            return new WorkerImageResult(
                new ResponseOwningStream(stream, response, request, request.Content, _settings.StreamIdleTimeout, size),
                size,
                ReadHeader(response, "X-Output-Format", format) == "jpeg" ? "image/jpeg" : "image/png",
                extension,
                (int)ReadLongHeader(response, "X-Width", 0),
                (int)ReadLongHeader(response, "X-Height", 0),
                ReadHeader(response, "X-Animated", "0") == "1",
                (int)ReadLongHeader(response, "X-Frames", 0));
        }
        catch
        {
            response.Dispose();
            request.Dispose();
            throw;
        }
    }

    /// <summary>Copies <paramref name="input"/> to a temp file readable with a known length.</summary>
    private static async Task<FileStream> SpoolToTempFileAsync(Stream input, CancellationToken cancellationToken)
    {
        var path = Path.GetTempFileName();
        try
        {
            await using (var write = new FileStream(
                             path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await input.CopyToAsync(write, cancellationToken);
            }

            return new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
                FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static long ReadLongHeader(HttpResponseMessage response, string name, long fallback)
        => response.Headers.TryGetValues(name, out var values)
           && long.TryParse(values.FirstOrDefault(), out var value)
            ? value
            : fallback;

    private static string ReadHeader(HttpResponseMessage response, string name, string fallback)
        => response.Headers.TryGetValues(name, out var values)
            ? values.FirstOrDefault() is { Length: > 0 } value ? value : fallback
            : fallback;

    internal async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_settings.RequestTimeout);

        try
        {
            return await _http.SendAsync(request, completionOption, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ServiceUnavailableException("media worker");
        }
        catch (HttpRequestException)
        {
            throw new ServiceUnavailableException("media worker");
        }
    }

    /// <summary>
    /// Turns a non-2xx worker response into <see cref="MediaWorkerException"/>.
    /// Both sides of this API are ours: errors are always
    /// <c>{"error": string, "details": string}</c>. Anything else (a proxy's
    /// HTML page, a truncated body) degrades to the raw text.
    /// </summary>
    private static async Task ThrowIfErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;

        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        string? error = null;
        string? details = null;
        try
        {
            var payload = JsonSerializer.Deserialize<WorkerErrorPayload>(body, JsonOptions);
            error = payload?.Error;
            details = payload?.Details;
        }
        catch (JsonException)
        {
            if (!string.IsNullOrWhiteSpace(body))
                details = body;
        }

        throw new MediaWorkerException(
            (int)response.StatusCode,
            error ?? $"media worker returned HTTP {(int)response.StatusCode}",
            details);
    }

    // Wire contract with the worker: snake_case JSON. The public records above
    // are the DTOs themselves; these are the request/response envelopes.
    private sealed record ProbeRequest(string Query, int MaxEntries);

    private sealed record ProbeResponse(List<WorkerProbeEntry> Entries);

    private sealed record DownloadRequest(string Query, IReadOnlyList<DownloadSelectionRequest> Entries);

    private sealed record DownloadSelectionRequest(int Index, string InfoJson, string Format, string? MergeOutputFormat);

    private sealed record DownloadResponse(string JobId, List<WorkerFileInfo> Files);

    private sealed record WorkerErrorPayload(string? Error, string? Details);
}
