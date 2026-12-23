using Dotto.Ai.Http;
using Dotto.Ai.Images;
using Dotto.Ai.Tools;
using Dotto.MediaWorker;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// Triggering-message images: loaded through the same pipeline as the tools, with an animation
/// noted and an unloadable attachment explained instead of silently dropped.
/// </summary>
public class TriggeringImageLoaderTests
{
    private static readonly ImageOptions Options = new() { MaxBytes = 64 * 1024, MaxDimension = 2048 };

    private static TriggeringImageLoader Loader(
        ImageInbox inbox, HttpMessageHandler handler, IMediaWorkerClient? worker = null) =>
        new(inbox, new HttpImageFetcher(Options, () => handler), new ImagePipeline(Options, worker ?? new NoWorker()));

    [Test]
    public async Task ValidImage_BecomesContent()
    {
        var inbox = new ImageInbox(4);
        var loader = Loader(inbox, new ImageHandler(ImageProbeTests.Png(64, 48)));

        var batch = await loader.LoadAsync(
            [new TriggeringImage("cat.png", "https://cdn.example.com/cat.png")], CancellationToken.None);

        batch.Contents.Count.ShouldBe(1);
        batch.Contents[0].ShouldBeOfType<DataContent>().MediaType.ShouldBe("image/png");
        batch.Notes.ShouldBeEmpty();
        inbox.Remaining.ShouldBe(3);
    }

    [Test]
    public async Task UnloadableAttachment_BecomesANote()
    {
        var inbox = new ImageInbox(4);
        var loader = Loader(inbox, new ImageHandler("<html>gone</html>"u8.ToArray()));

        var batch = await loader.LoadAsync(
            [new TriggeringImage("link.png", "https://cdn.example.com/link.png")], CancellationToken.None);

        batch.Contents.ShouldBeEmpty();
        batch.Notes.Count.ShouldBe(1);
        batch.Notes[0].ShouldContain("link.png");
        batch.Notes[0].ShouldContain("not a PNG");
        inbox.Remaining.ShouldBe(4);
    }

    [Test]
    public async Task AnimatedAttachment_IsNotedAsOneFrame()
    {
        var inbox = new ImageInbox(4);
        var worker = new StillWorker(frameCount: 9);
        var loader = Loader(inbox, new ImageHandler(ImageProbeTests.Gif(32, 32, 3, 0)), worker);

        var batch = await loader.LoadAsync(
            [new TriggeringImage("loop.gif", "https://cdn.example.com/loop.gif")], CancellationToken.None);

        batch.Contents.Count.ShouldBe(1);
        batch.Notes.Count.ShouldBe(1);
        batch.Notes[0].ShouldContain("animated");
        batch.Notes[0].ShouldContain("first frame");
    }

    [Test]
    public async Task OverBudgetAttachment_IsNotedRatherThanLoaded()
    {
        var inbox = new ImageInbox(1);
        var loader = Loader(inbox, new ImageHandler(ImageProbeTests.Png(8, 8)));

        var batch = await loader.LoadAsync(
        [
            new TriggeringImage("a.png", "https://cdn.example.com/a.png"),
            new TriggeringImage("b.png", "https://cdn.example.com/b.png")
        ], CancellationToken.None);

        batch.Contents.Count.ShouldBe(1);
        batch.Notes.Count.ShouldBe(1);
        batch.Notes[0].ShouldContain("b.png");
        batch.Notes[0].ShouldContain("limit");
    }

    private sealed class ImageHandler(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body)
            });
    }

    private sealed class StillWorker(int frameCount) : IMediaWorkerClient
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
            Task.FromResult(new WorkerImageResult(
                new MemoryStream(FakePng.Bytes, writable: false),
                FakePng.Bytes.Length,
                "image/png",
                "png",
                32,
                32,
                true,
                frameCount));
    }

    private sealed class NoWorker : IMediaWorkerClient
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

    private static class FakePng
    {
        public static readonly byte[] Bytes = ImageProbeTests.Png(32, 32);
    }
}
