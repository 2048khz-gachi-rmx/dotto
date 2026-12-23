using System.Net;
using Dotto.Ai.Images;

namespace Dotto.Ai.Http;

/// <summary>A URL the fetcher refused, with the reason the model gets to read.</summary>
public sealed class ImageFetchException(string message) : Exception(message);

/// <summary>What one successful fetch produced.</summary>
public sealed record FetchedBytes(Uri FinalUri, ReadOnlyMemory<byte> Bytes);

/// <summary>
/// Fetches bytes from a URL that came from untrusted input. Every hop is revalidated through the
/// shared <see cref="PublicAddressPolicy"/>, the connection is pinned to a validated address, and
/// the body is cut off as it streams rather than after it is buffered.
/// <para>
/// Two deliberate differences from the MCP rules: redirects may cross origins (this request carries
/// no credential, and the Discord CDN routinely redirects to a signed host), and plain HTTP on port
/// 80 is allowed.
/// </para>
/// </summary>
public sealed class HttpImageFetcher(ImageOptions options, Func<HttpMessageHandler>? handlerFactory = null)
{
    private static readonly HashSet<int> AllowedPorts = [80, 443];

    // One client for the process: the handler pools connections, and the timeouts are per request.
    private readonly Lazy<HttpClient> _client = new(() =>
        new HttpClient(handlerFactory?.Invoke() ?? ValidatedConnectHandler.Create(), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        });

    /// <summary>
    /// The handler the fetcher uses. Tests substitute a fake inner handler; the real one validates
    /// and pins the address itself.
    /// </summary>
    internal HttpMessageHandler CreateHandler() =>
        handlerFactory?.Invoke() ?? ValidatedConnectHandler.Create();

    public async Task<FetchedBytes> FetchAsync(Uri url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.FetchTimeout);

        var client = _client.Value;
        var current = ValidateUri(url, "the URL");
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.Accept.ParseAdd("image/*");

            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ImageFetchException($"Fetching `{current.Host}` timed out.");
            }
            catch (HttpRequestException exception)
            {
                throw new ImageFetchException(DescribeFailure(current, exception));
            }

            using (response)
            {
                if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
                {
                    if (hop >= options.MaxRedirects)
                        throw new ImageFetchException($"`{url.Host}` redirected more than {options.MaxRedirects} times.");

                    // Resolved against the hop that answered, then revalidated like any other URL:
                    // a public host must not be able to bounce the bot at 127.0.0.1.
                    current = ValidateUri(
                        location.IsAbsoluteUri ? location : new Uri(current, location),
                        "the redirect target");
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new ImageFetchException(
                        $"`{current.Host}` answered HTTP {(int)response.StatusCode}.");
                }

                if (response.Content.Headers.ContentLength is { } length && length > options.MaxBytes)
                {
                    throw new ImageFetchException(
                        $"The image is {length:N0} bytes, above the {options.MaxBytes:N0}-byte limit.");
                }

                var bytes = await ReadCappedAsync(response, timeout.Token);
                return new FetchedBytes(current, bytes);
            }
        }
    }

    private async Task<byte[]> ReadCappedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var limited = new LimitedReadStream(stream, options.MaxBytes, "image");

        var buffer = new MemoryStream();
        try
        {
            await limited.CopyToAsync(buffer, cancellationToken);
        }
        catch (IOException)
        {
            throw new ImageFetchException(
                $"The image is larger than the {options.MaxBytes:N0}-byte limit.");
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Only http(s), only ports 80/443, no userinfo (a credential in the URL would be both useless
    /// and a way to smuggle a host the logger does not show).
    /// </summary>
    private static Uri ValidateUri(Uri uri, string what)
    {
        if (!uri.IsAbsoluteUri)
            throw new ImageFetchException($"{what} is not an absolute URL.");

        if (uri.Scheme is not ("http" or "https"))
            throw new ImageFetchException($"{what} must use http or https, not `{uri.Scheme}`.");

        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new ImageFetchException($"{what} must not carry credentials.");

        if (!AllowedPorts.Contains(uri.Port))
            throw new ImageFetchException($"{what} must use port 80 or 443, not {uri.Port}.");

        if (string.IsNullOrWhiteSpace(uri.Host))
            throw new ImageFetchException($"{what} names no host.");

        return uri;
    }

    private static string DescribeFailure(Uri uri, HttpRequestException exception)
    {
        // The connect callback's refusal is the SSRF guard firing; say so plainly instead of
        // echoing a socket error at the model.
        return exception.Message.Contains("non-public address", StringComparison.Ordinal)
            ? $"`{uri.Host}` resolves to a private or reserved address, so it was refused."
            : $"`{uri.Host}` could not be reached.";
    }

    private static bool IsRedirect(HttpStatusCode status) => status is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Redirect or
        HttpStatusCode.RedirectMethod or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;
}
