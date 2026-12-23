using System.Net;
using System.Net.Sockets;
using Dotto.Ai.Http;
using Dotto.Ai.Images;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// The URL fetcher an image tool relies on: scheme and port rules, redirects (each hop
/// revalidated), and a byte cap that cuts the body off instead of buffering it.
/// </summary>
public class HttpImageFetcherTests
{
    private static readonly ImageOptions Options = new()
    {
        MaxBytes = 1024,
        FetchTimeout = TimeSpan.FromSeconds(5),
        MaxRedirects = 2
    };

    private static HttpImageFetcher Fetcher(FakeHandler handler) => new(Options, () => handler);

    [Test]
    public async Task Success_ReturnsTheBytesAndTheFinalUri()
    {
        var handler = new FakeHandler(_ => Reply(HttpStatusCode.OK, [1, 2, 3]));

        var fetched = await Fetcher(handler).FetchAsync(new Uri("https://cdn.example.com/a.png"), CancellationToken.None);

        fetched.Bytes.ToArray().ShouldBe([1, 2, 3]);
        fetched.FinalUri.ShouldBe(new Uri("https://cdn.example.com/a.png"));
    }

    [Test]
    public async Task Redirect_IsFollowedToTheNewUrl()
    {
        var handler = new FakeHandler(url => url.Host == "cdn.example.com"
            ? Reply(HttpStatusCode.Redirect, [], "https://other.example.net/b.png")
            : Reply(HttpStatusCode.OK, [9]));

        var fetched = await Fetcher(handler).FetchAsync(new Uri("https://cdn.example.com/a.png"), CancellationToken.None);

        fetched.FinalUri.ShouldBe(new Uri("https://other.example.net/b.png"));
        fetched.Bytes.ToArray().ShouldBe([9]);
    }

    [Test]
    public async Task RedirectLimit_IsEnforced()
    {
        var handler = new FakeHandler(_ => Reply(HttpStatusCode.Redirect, [], "https://cdn.example.com/loop"));

        var exception = await Should.ThrowAsync<ImageFetchException>(
            () => Fetcher(handler).FetchAsync(new Uri("https://cdn.example.com/a.png"), CancellationToken.None));

        exception.Message.ShouldContain("redirected more than");
    }

    [Test]
    public async Task RedirectToANonWebScheme_IsRefused()
    {
        var handler = new FakeHandler(_ => Reply(HttpStatusCode.Redirect, [], "file:///etc/passwd"));

        var exception = await Should.ThrowAsync<ImageFetchException>(
            () => Fetcher(handler).FetchAsync(new Uri("https://cdn.example.com/a.png"), CancellationToken.None));

        exception.Message.ShouldContain("http or https");
    }

    [Test]
    public async Task RedirectToANonWebPort_IsRefused()
    {
        var handler = new FakeHandler(_ => Reply(HttpStatusCode.Redirect, [], "https://cdn.example.com:8443/a"));

        var exception = await Should.ThrowAsync<ImageFetchException>(
            () => Fetcher(handler).FetchAsync(new Uri("https://cdn.example.com/a.png"), CancellationToken.None));

        exception.Message.ShouldContain("port 80 or 443");
    }

    [Test]
    public async Task NonHttpScheme_IsRefused() =>
        Should.ThrowAsync<ImageFetchException>(
            () => Fetcher(new FakeHandler(_ => Reply(HttpStatusCode.OK, [])))
                .FetchAsync(new Uri("ftp://example.com/a.png"), CancellationToken.None));

    [Test]
    public async Task CredentialsInTheUrl_AreRefused()
    {
        var url = new Uri("https://user:pass@example.com/a.png");

        var exception = await Should.ThrowAsync<ImageFetchException>(
            () => Fetcher(new FakeHandler(_ => Reply(HttpStatusCode.OK, []))).FetchAsync(url, CancellationToken.None));

        exception.Message.ShouldContain("credentials");
    }

    [Test]
    public async Task DeclaredLength_OverTheLimit_IsRejectedBeforeReading()
    {
        var handler = new FakeHandler(_ => Reply(HttpStatusCode.OK, [], declaredLength: 5000));

        var exception = await Should.ThrowAsync<ImageFetchException>(
            () => Fetcher(handler).FetchAsync(new Uri("https://cdn.example.com/a.png"), CancellationToken.None));

        exception.Message.ShouldContain("limit");
    }

    [Test]
    public async Task StreamedBody_OverTheLimit_IsAborted()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new EndlessStream())
        });

        var exception = await Should.ThrowAsync<ImageFetchException>(
            () => Fetcher(handler).FetchAsync(new Uri("https://cdn.example.com/a.png"), CancellationToken.None));

        exception.Message.ShouldContain("larger than");
    }

    [Test]
    public async Task PrivateTarget_IsReportedAsRefusedNotAsASocketError()
    {
        var handler = new FakeHandler(_ => throw new HttpRequestException(
            "cdn.example.com resolved to a non-public address; the connection was refused."));

        var exception = await Should.ThrowAsync<ImageFetchException>(
            () => Fetcher(handler).FetchAsync(new Uri("https://cdn.example.com/a.png"), CancellationToken.None));

        exception.Message.ShouldContain("private or reserved");
        exception.Message.ShouldNotContain("socket");
    }

    [Test]
    public async Task Non2xx_IsReportedWithTheStatus()
    {
        var handler = new FakeHandler(_ => Reply(HttpStatusCode.NotFound, []));

        var exception = await Should.ThrowAsync<ImageFetchException>(
            () => Fetcher(handler).FetchAsync(new Uri("https://cdn.example.com/a.png"), CancellationToken.None));

        exception.Message.ShouldContain("404");
    }

    [Test]
    public void TheRealHandler_DisablesRedirectsCookiesAndProxy()
    {
        var handler = (SocketsHttpHandler)new HttpImageFetcher(Options).CreateHandler();

        handler.AllowAutoRedirect.ShouldBeFalse();
        handler.UseCookies.ShouldBeFalse();
        handler.UseProxy.ShouldBeFalse();
        handler.ConnectCallback.ShouldNotBeNull();
    }

    private static HttpResponseMessage Reply(
        HttpStatusCode status, byte[] body, string? location = null, long? declaredLength = null)
    {
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(body) };

        if (location is not null)
            response.Headers.Location = new Uri(location);

        if (declaredLength is not null)
            response.Content.Headers.ContentLength = declaredLength;

        return response;
    }

    private sealed class FakeHandler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request.RequestUri!));
    }

    /// <summary>A body that never ends, to prove the cap is enforced while streaming.</summary>
    private sealed class EndlessStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Fill(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Fill(buffer.Span));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private static int Fill(Span<byte> buffer)
        {
            buffer.Fill(0x41);
            return buffer.Length;
        }
    }
}
