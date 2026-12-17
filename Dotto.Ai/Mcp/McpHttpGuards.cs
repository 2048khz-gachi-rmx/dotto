using System.Net;
using System.Net.Http.Headers;

namespace Dotto.Ai.Mcp;

/// <summary>
/// Shared byte ceiling for all tool-list responses in one discovery. One hostile server must not
/// be able to make the bot process allocate without bound before the prompt budget is measured.
/// </summary>
public sealed class McpDiscoveryBudget(long maxBytes)
{
    private long _total;
    private int _closed;

    public long Total => Interlocked.Read(ref _total);

    /// <summary>Stops counting once discovery is over; the per-response ceiling still applies.</summary>
    public void Close() => Interlocked.Exchange(ref _closed, 1);

    public void Add(long bytes)
    {
        if (Volatile.Read(ref _closed) != 0)
            return;

        var total = Interlocked.Add(ref _total, bytes);
        if (total > maxBytes)
        {
            throw new McpDiscoveryLimitExceededException(maxBytes, total);
        }
    }
}

/// <summary>
/// Enforces a hard ceiling on one HTTP response body. The check happens as bytes are read, not
/// after the SDK has already buffered the response. <see cref="HttpClient.MaxResponseContentBufferSize"/>
/// only bounds buffered reads; the MCP SDK reads response bodies as streams (including SSE), so a
/// stream wrapper inside a delegating handler is the only place to enforce a hard streaming cap.
/// </summary>
internal sealed class McpResponseLimitHandler(
    HttpMessageHandler innerHandler,
    long maxResponseBytes,
    McpDiscoveryBudget discoveryBudget) : DelegatingHandler(innerHandler)
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);

        try
        {
            if (response.Content.Headers.ContentLength is { } length && length > maxResponseBytes)
            {
                throw new IOException(
                    $"MCP response exceeded the {maxResponseBytes:N0}-byte per-response ceiling.");
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var original = response.Content;
            var limited = new StreamContent(
                new LimitedReadStream(stream, maxResponseBytes, discoveryBudget));

            foreach (var header in original.Headers)
            {
                if (!header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    limited.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            response.Content = limited;
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private sealed class LimitedReadStream(
        Stream inner,
        long maxResponseBytes,
        McpDiscoveryBudget discoveryBudget) : Stream
    {
        // Reading the whole body up front (for example ReadAtLeastAsync into a max+1 buffer)
        // would break SSE, which stays open, and would buffer the response before the SDK sees it.
        // Wrapping the live stream is what keeps the ceiling hard while preserving streaming.
        private long _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            Track(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            Track(read);
            return read;
        }

        public override Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }

        private void Track(int read)
        {
            if (read <= 0)
                return;

            _read += read;
            if (_read > maxResponseBytes)
            {
                throw new IOException(
                    $"MCP response exceeded the {maxResponseBytes:N0}-byte per-response ceiling.");
            }

            discoveryBudget.Add(read);
        }
    }
}

/// <summary>
/// Follows at most three redirects, and only when scheme, host and port are unchanged. A user
/// server's credential therefore never travels to another origin; every hop stays HTTPS. The
/// request message is mutated and re-sent, the same shape <c>System.Net.Http</c> uses: the MCP
/// SDK's body is <c>JsonContent</c>, so a replay re-serializes it. Allowing a target merely because
/// the configured host's certificate covers it would be a reasonable ownership signal, but it
/// requires capturing the source certificate during the TLS handshake and matching SANs/wildcards;
/// the simpler same-origin rule is deliberate.
/// </summary>
internal sealed class SameOriginRedirectHandler(HttpMessageHandler innerHandler)
    : DelegatingHandler(innerHandler)
{
    private const int MaxRedirects = 3;

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);

        for (var hop = 0; hop < MaxRedirects && IsRedirect(response.StatusCode); hop++)
        {
            if (response.Headers.Location is not { } location)
                return response;

            var target = location.IsAbsoluteUri
                ? location
                : new Uri(request.RequestUri!, location);

            if (!IsSameOrigin(request.RequestUri!, target))
            {
                response.Dispose();
                throw new HttpRequestException(
                    "MCP server redirected to a different origin; the redirect was refused.");
            }

            response.Dispose();
            request.RequestUri = target;
            response = await base.SendAsync(request, cancellationToken);
        }

        if (IsRedirect(response.StatusCode))
        {
            response.Dispose();
            throw new HttpRequestException("MCP server exceeded the redirect limit.");
        }

        return response;
    }

    private static bool IsSameOrigin(Uri left, Uri right) =>
        left.Scheme.Equals(right.Scheme, StringComparison.OrdinalIgnoreCase)
        && left.IdnHost.Equals(right.IdnHost, StringComparison.OrdinalIgnoreCase)
        && left.Port == right.Port;

    private static bool IsRedirect(HttpStatusCode status) => status is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Redirect or
        HttpStatusCode.RedirectMethod or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;
}
