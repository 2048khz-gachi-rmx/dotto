using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dotto.Ai.Sandbox;

/// <summary>
/// HTTP client for the sandboxd sidecar. One instance per bot process (thread-safe,
/// pooled connections).
/// </summary>
public sealed class SandboxDaemonClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _http;
    private readonly string? _token;

    public SandboxDaemonClient(HttpClient http, string? token)
    {
        _http = http;
        _token = token;
    }

    public static SandboxDaemonClient Create(string baseUrl, string? token)
    {
        var http = new HttpClient
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 128 * 1024,
        };
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return new SandboxDaemonClient(http, token);
    }

    private HttpRequestMessage Request(HttpMethod method, string path, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (!string.IsNullOrEmpty(_token))
            request.Headers.Add("X-Sandboxd-Token", _token);
        request.Content = content;
        return request;
    }

    public async Task<string> EnsureAsync(
        string sessionId, ulong callerId, TimeSpan timeout, CancellationToken ct, string? forkFromSessionId = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        var payload = JsonSerializer.Serialize(
            new EnsureRequest(callerId.ToString(), forkFromSessionId), JsonOptions);
        using var request = Request(HttpMethod.Post, $"sessions/{Uri.EscapeDataString(sessionId)}/ensure",
            new StringContent(payload, Encoding.UTF8, "application/json"));
        using var response = await _http.SendAsync(request, cts.Token);
        await ThrowIfError(response, cts.Token);

        var result = await response.Content.ReadFromJsonAsync<EnsureResponse>(JsonOptions, cts.Token);
        return result?.ContainerId ?? throw new SandboxHttpException(500, "sandboxd returned no container id");
    }

    public async Task<SandboxExecuteResult> ExecuteAsync(
        string sessionId, string command, string cwd, string timeout, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new ExecuteRequest(command, cwd, timeout), JsonOptions);
        using var request = Request(HttpMethod.Post, $"sessions/{Uri.EscapeDataString(sessionId)}/execute",
            new StringContent(payload, Encoding.UTF8, "application/json"));
        using var response = await _http.SendAsync(request, ct);
        await ThrowIfError(response, ct);

        var result = await response.Content.ReadFromJsonAsync<ExecuteResponse>(JsonOptions, ct);
        return new SandboxExecuteResult(result?.ExitCode ?? -1, result?.Stdout ?? "", result?.Stderr ?? "");
    }

    public async Task<SandboxFile> GetFileAsync(string sessionId, string sandboxPath, CancellationToken ct)
    {
        var uri = $"sessions/{Uri.EscapeDataString(sessionId)}/file?path={Uri.EscapeDataString(sandboxPath)}";
        using var request = Request(HttpMethod.Get, uri);
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            var body = await response.Content.ReadAsStringAsync(ct);
            response.Dispose();
            throw new SandboxHttpException(status, body);
        }

        var length = response.Content.Headers.ContentLength;
        if (length is null)
        {
            response.Dispose();
            throw new SandboxHttpException(500, "sandboxd did not send a Content-Length");
        }
        var stream = await response.Content.ReadAsStreamAsync(ct);
        return new SandboxFile(new ResponseStream(stream, response), length.Value);
    }

    public async Task<string> PutFileAsync(
        string sessionId, string sandboxPath, Stream content, long length, bool dedupe, CancellationToken ct)
    {
        var uri = $"sessions/{Uri.EscapeDataString(sessionId)}/file?path={Uri.EscapeDataString(sandboxPath)}" +
                  (dedupe ? "&dedupe=1" : "");
        using var request = Request(HttpMethod.Put, uri);

        // Sandboxd requires Content-Length; a non-seekable stream is buffered by
        // StreamContent only if it can compute the length, so set it explicitly.
        var streamContent = new StreamContent(content);
        streamContent.Headers.ContentLength = length;
        request.Content = streamContent;

        using var response = await _http.SendAsync(request, ct);
        await ThrowIfError(response, ct);
        var result = await response.Content.ReadFromJsonAsync<PutFileResponse>(JsonOptions, ct);
        return result?.Path ?? sandboxPath;
    }

    public async Task DisposeAsync(string sessionId, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Delete, $"sessions/{Uri.EscapeDataString(sessionId)}");
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return;
        await ThrowIfError(response, ct);
    }

    private static async Task ThrowIfError(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;
        var body = await response.Content.ReadAsStringAsync(ct);
        throw new SandboxHttpException((int)response.StatusCode, body);
    }

    private sealed record EnsureRequest(
        string CallerId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ForkFromSessionId);
    private sealed record EnsureResponse(string SessionId, string ContainerId);
    private sealed record ExecuteRequest(string Command, string Cwd, string Timeout);
    private sealed record ExecuteResponse(
        [property: JsonPropertyName("exitCode")] int ExitCode,
        [property: JsonPropertyName("stdout")] string Stdout,
        [property: JsonPropertyName("stderr")] string Stderr);
    private sealed record PutFileResponse(string Path);
}

internal sealed class ResponseStream(Stream inner, HttpResponseMessage response) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => inner.ReadAsync(buffer, cancellationToken);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => inner.ReadAsync(buffer, offset, count, cancellationToken);
    public override void Flush() => inner.Flush();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
            response.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync();
        response.Dispose();
    }
}
