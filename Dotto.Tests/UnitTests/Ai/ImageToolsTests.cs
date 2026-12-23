using Dotto.Ai.Http;
using Dotto.Ai.Images;
using Dotto.Ai.Sandbox;
using Dotto.Ai.Tools;
using Dotto.Common.Exceptions;
using Dotto.MediaWorker;
using Microsoft.Extensions.AI;
using NSubstitute;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// The two reading tools: what they accept, what they refuse, and that only a successful read
/// spends the budget and reaches the inbox.
/// </summary>
public class ImageToolsTests
{
    private static readonly ImageOptions Options = new() { MaxBytes = 64 * 1024, MaxDimension = 2048 };

    private static ImagePipeline Pipeline() => new(Options, new NeverWorker());

    private static ImageTools UrlTools(ImageInbox inbox, HttpMessageHandler handler) =>
        new(inbox, Pipeline(), new HttpImageFetcher(Options, () => handler), Substitute.For<ISandbox>());

    [Test]
    public async Task Url_Success_QueuesTheImage()
    {
        var inbox = new ImageInbox(4);
        var tools = UrlTools(inbox, new ImageHandler(ImageProbeTests.Png(40, 30)));

        var text = await tools.ReadImageFromUrl("https://cdn.example.com/cat.png", CancellationToken.None);

        text.ShouldContain("cat.png");
        text.ShouldContain("40x30");
        inbox.Pending.Count.ShouldBe(1);
        inbox.Pending[0].Label.ShouldBe("cat.png");
        inbox.Remaining.ShouldBe(3);
    }

    [Test]
    public async Task Url_NonImage_IsAFailureAndSpendsNothing()
    {
        var inbox = new ImageInbox(4);
        var tools = UrlTools(inbox, new ImageHandler("<html>nope</html>"u8.ToArray()));

        var exception = await Should.ThrowAsync<ToolFailureException>(
            () => tools.ReadImageFromUrl("https://cdn.example.com/page", CancellationToken.None));

        exception.Message.ShouldContain("not a PNG, JPEG, WebP or GIF");
        inbox.Pending.ShouldBeEmpty();
        inbox.Remaining.ShouldBe(4);
    }

    [Test]
    public async Task Url_PrivateTarget_IsAFailure()
    {
        var inbox = new ImageInbox(4);
        var handler = new ThrowingHandler(new HttpRequestException(
            "cdn.example.com resolved to a non-public address; the connection was refused."));
        var tools = UrlTools(inbox, handler);

        var exception = await Should.ThrowAsync<ToolFailureException>(
            () => tools.ReadImageFromUrl("https://cdn.example.com/cat.png", CancellationToken.None));

        exception.Message.ShouldContain("private or reserved");
        inbox.Pending.ShouldBeEmpty();
    }

    [Test]
    public async Task Url_ReadTwice_LoadsAgain()
    {
        var inbox = new ImageInbox(4);
        var handler = new ImageHandler(ImageProbeTests.Png(10, 10));
        var tools = UrlTools(inbox, handler);

        await tools.ReadImageFromUrl("https://cdn.example.com/cat.png", CancellationToken.None);

        var second = await tools.ReadImageFromUrl("https://cdn.example.com/cat.png", CancellationToken.None);

        second.ShouldContain("cat.png");
        inbox.Pending.Count.ShouldBe(2);
        inbox.Remaining.ShouldBe(2);
        ((ImageHandler)handler).Requests.ShouldBe(2);
    }

    [Test]
    public async Task Sandbox_ReadTwice_LoadsAgain()
    {
        var (inbox, tools, container) = SandboxTools(ImageProbeTests.Png(10, 10));

        await tools.ReadImageFromSandbox("/work/a.png", CancellationToken.None);
        var second = await tools.ReadImageFromSandbox("/work/a.png", CancellationToken.None);

        second.ShouldContain("a.png");
        inbox.Pending.Count.ShouldBe(2);
        inbox.Remaining.ShouldBe(2);
        container.Reads.ShouldBe(2);
    }

    [Test]
    public async Task Url_BudgetExhausted_RefusesWithoutFetching()
    {
        var inbox = new ImageInbox(1);
        var handler = new ImageHandler(ImageProbeTests.Png(10, 10));
        var tools = UrlTools(inbox, handler);

        await tools.ReadImageFromUrl("https://cdn.example.com/a.png", CancellationToken.None);

        var exception = await Should.ThrowAsync<ToolFailureException>(
            () => tools.ReadImageFromUrl("https://cdn.example.com/b.png", CancellationToken.None));

        exception.Message.ShouldContain("limit of 1 images");
        ((ImageHandler)handler).Requests.ShouldBe(1);
    }

    [Test]
    public async Task Url_RelativeUrl_IsAFailure()
    {
        var inbox = new ImageInbox(4);
        var tools = UrlTools(inbox, new ImageHandler([]));

        await Should.ThrowAsync<ToolFailureException>(
            () => tools.ReadImageFromUrl("/a.png", CancellationToken.None));

        inbox.Remaining.ShouldBe(4);
    }

    [Test]
    public async Task Sandbox_Success_QueuesTheImage()
    {
        var (inbox, tools, _) = SandboxTools(ImageProbeTests.Png(20, 10));

        var text = await tools.ReadImageFromSandbox("/work/downloads/frame.png", CancellationToken.None);

        text.ShouldContain("frame.png");
        text.ShouldContain("20x10");
        inbox.Pending.Count.ShouldBe(1);
    }

    [Test]
    public async Task Sandbox_MissingFile_IsAFailureAndSpendsNothing()
    {
        var (inbox, tools, _) = SandboxTools(null);

        var exception = await Should.ThrowAsync<ToolFailureException>(
            () => tools.ReadImageFromSandbox("/work/downloads/missing.png", CancellationToken.None));

        exception.Message.ShouldContain("File not found");
        inbox.Remaining.ShouldBe(4);
        inbox.Pending.ShouldBeEmpty();
    }

    [Test]
    public async Task Sandbox_RejectsPathsThatEscapeTheSandbox()
    {
        var (inbox, tools, _) = SandboxTools(ImageProbeTests.Png(4, 4));

        foreach (var path in new[] { "/etc/passwd", "/work/../etc/passwd", "work/a.png", "/work/a\0.png", "" })
        {
            await Should.ThrowAsync<ToolFailureException>(
                () => tools.ReadImageFromSandbox(path, CancellationToken.None));
        }

        inbox.Remaining.ShouldBe(4);
    }

    [Test]
    public async Task Sandbox_OversizedFile_IsRefusedBeforeCopying()
    {
        var (inbox, tools, _) = SandboxTools(ImageProbeTests.Png(4, 4), announcedLength: 64L * 1024 * 1024);

        var exception = await Should.ThrowAsync<ToolFailureException>(
            () => tools.ReadImageFromSandbox("/work/big.png", CancellationToken.None));

        exception.Message.ShouldContain("too large");
        inbox.Remaining.ShouldBe(4);
    }

    [Test]
    public async Task Sandbox_SandboxStartFailure_IsReported()
    {
        var inbox = new ImageInbox(4);
        var sandbox = Substitute.For<ISandbox>();
        sandbox.EnsureStartedAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<ISandboxContainer>(new InvalidOperationException("no docker")));
        var tools = new ImageTools(inbox, Pipeline(), new HttpImageFetcher(Options), sandbox);

        var exception = await Should.ThrowAsync<ToolFailureException>(
            () => tools.ReadImageFromSandbox("/work/a.png", CancellationToken.None));

        exception.Message.ShouldBe(SandboxToolMessages.StartFailed);
        inbox.Remaining.ShouldBe(4);
    }

    [Test]
    public void Paths_MustStayInsideWorkOrStorage()
    {
        ImageTools.IsValidSandboxPath("/work/a.png").ShouldBeTrue();
        ImageTools.IsValidSandboxPath("/storage/dir/b.png").ShouldBeTrue();
        ImageTools.IsValidSandboxPath("/work").ShouldBeFalse();
        ImageTools.IsValidSandboxPath("/tmp/a.png").ShouldBeFalse();
        ImageTools.IsValidSandboxPath("/work/../../etc/passwd").ShouldBeFalse();
    }

    private static (ImageInbox Inbox, ImageTools Tools, StubContainer Container) SandboxTools(
        byte[]? content, long? announcedLength = null)
    {
        var container = new StubContainer(content, announcedLength);
        var sandbox = Substitute.For<ISandbox>();
        sandbox.EnsureStartedAsync(Arg.Any<CancellationToken>()).Returns(container);

        var inbox = new ImageInbox(4);
        var tools = new ImageTools(inbox, Pipeline(), new HttpImageFetcher(Options), sandbox);
        return (inbox, tools, container);
    }

    private sealed class ImageHandler(byte[] body) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body)
            });
        }
    }

    private sealed class ThrowingHandler(Exception failure) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(failure);
    }

    private sealed class StubContainer(byte[]? content, long? announcedLength) : ISandboxContainer
    {
        public int Reads { get; private set; }

        public string ContainerId => "stub";
        public SandboxEndpoint Endpoint { get; } = SandboxEndpoint.FromUri(new Uri("http://127.0.0.1:1"));

        public Task<bool> PingAsync(CancellationToken ct) => Task.FromResult(true);

        public Task<SandboxExecuteResult> ExecuteAsync(
            string command, string cwd = "", string timeout = "", CancellationToken ct = default) =>
            Task.FromResult(new SandboxExecuteResult(0, string.Empty, string.Empty));

        public Task<SandboxFile> GetFileAsync(string sandboxPath, CancellationToken ct)
        {
            Reads++;
            return content is null
                ? Task.FromException<SandboxFile>(new SandboxHttpException(404, "not found"))
                : Task.FromResult(new SandboxFile(
                    new MemoryStream(content, writable: false),
                    announcedLength ?? content.Length));
        }

        public Task<string> PutFileAsync(
            string sandboxPath, Stream content, long length, bool dedupe, CancellationToken ct) =>
            Task.FromResult(sandboxPath);
    }

    private sealed class NeverWorker : IMediaWorkerClient
    {
        public Task<IReadOnlyList<WorkerProbeEntry>> ProbeAsync(
            string query, int maxEntries, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkerDownloadJob> StartDownloadAsync(
            string query, IReadOnlyList<WorkerDownloadSelection> entries,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkerCompressionResult> CompressAsync(
            Stream input, long? length, string method, int crf, int audioBitrateKbps,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkerImageResult> NormalizeImageAsync(
            Stream input, long length, int maxDimension, string format, bool animated,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("these tests never need normalization");
    }
}
