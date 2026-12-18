using Dotto.Ai.Images;
using Dotto.Common.Exceptions;
using Dotto.MediaWorker;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// The image pipeline: what reaches the model untouched, what the worker has to fix, and which
/// refusals come back as a message the model can read instead of content.
/// </summary>
public class ImagePipelineTests
{
    private static readonly ImageOptions Options = new()
    {
        MaxBytes = 64 * 1024,
        MaxDimension = 512,
        MaxSourcePixels = 50_000_000
    };

    private static ImagePipeline Pipeline(FakeWorkerClient? worker = null) =>
        new(Options, worker ?? new FakeWorkerClient());

    [Test]
    public async Task WithinLimits_PassesTheOriginalBytesThrough()
    {
        var worker = new FakeWorkerClient();
        var bytes = ImageProbeTests.Png(320, 200);

        var loaded = await Pipeline(worker).LoadAsync("cat.png", bytes, CancellationToken.None);

        loaded.Content.MediaType.ShouldBe("image/png");
        loaded.Content.Data.ShouldBe(bytes);
        loaded.Animated.ShouldBeFalse();
        loaded.Note.ShouldBeNull();
        worker.Calls.ShouldBe(0);
    }

    [Test]
    public async Task OversizedDimension_IsNormalizedByTheWorker()
    {
        var worker = new FakeWorkerClient
        {
            Result = new WorkerImageResult(Stream.Null, 0, "image/png", "png", 512, 384, false, 1)
        };

        var loaded = await Pipeline(worker).LoadAsync("big.png", ImageProbeTests.Png(4000, 3000), CancellationToken.None);

        worker.Calls.ShouldBe(1);
        worker.LastFormat.ShouldBe("png");
        loaded.Info.Width.ShouldBe(512);
        loaded.Info.Height.ShouldBe(384);
        loaded.Animated.ShouldBeFalse();
    }

    [Test]
    public async Task Jpeg_StaysJpeg()
    {
        var worker = new FakeWorkerClient
        {
            Result = new WorkerImageResult(Stream.Null, 0, "image/jpeg", "jpg", 512, 512, false, 1)
        };

        await Pipeline(worker).LoadAsync("big.jpg", ImageProbeTests.Jpeg(4000, 4000), CancellationToken.None);

        worker.LastFormat.ShouldBe("jpeg");
    }

    [Test]
    public async Task AnimatedGif_IsNormalizedAndSaysSo()
    {
        var worker = new FakeWorkerClient
        {
            Result = new WorkerImageResult(Stream.Null, 0, "image/png", "png", 64, 64, true, 7)
        };

        var loaded = await Pipeline(worker).LoadAsync("loop.gif", ImageProbeTests.Gif(64, 64, 4, 0), CancellationToken.None);

        worker.LastAnimated.ShouldBeTrue();
        worker.LastFormat.ShouldBe("png");
        loaded.Animated.ShouldBeTrue();
        loaded.FrameCount.ShouldBe(7);
        loaded.Note.ShouldNotBeNull().ShouldContain("animated");
        loaded.Note!.ShouldContain("7 frames");
        loaded.Note.ShouldContain("first frame");
    }

    [Test]
    public async Task NonImage_IsRejectedWithAModelReadableMessage()
    {
        var exception = await Should.ThrowAsync<ImageRejectedException>(
            () => Pipeline().LoadAsync("page.html", "<!DOCTYPE html>"u8.ToArray(), CancellationToken.None));

        exception.Message.ShouldContain("page.html");
        exception.Message.ShouldContain("not a PNG, JPEG, WebP or GIF");
    }

    [Test]
    public async Task OversizedBytes_AreRejected()
    {
        var bytes = new byte[Options.MaxBytes + 1];
        ImageProbeTests.Png(32, 32).CopyTo(bytes, 0);

        var exception = await Should.ThrowAsync<ImageRejectedException>(
            () => Pipeline().LoadAsync("huge.png", bytes, CancellationToken.None));

        exception.Message.ShouldContain("byte limit");
    }

    [Test]
    public async Task PixelBomb_IsRejectedBeforeAnyDecode()
    {
        var worker = new FakeWorkerClient();

        var exception = await Should.ThrowAsync<ImageRejectedException>(
            () => Pipeline(worker).LoadAsync("bomb.png", ImageProbeTests.Png(50_000, 50_000), CancellationToken.None));

        exception.Message.ShouldContain("pixel limit");
        worker.Calls.ShouldBe(0);
    }

    [Test]
    public async Task WorkerUnavailable_IsReportedWithoutPassingBytesThrough()
    {
        var worker = new FakeWorkerClient { Failure = new ServiceUnavailableException("media worker") };

        var exception = await Should.ThrowAsync<ImageRejectedException>(
            () => Pipeline(worker).LoadAsync("big.png", ImageProbeTests.Png(4000, 4000), CancellationToken.None));

        exception.Message.ShouldContain("media worker is unavailable");
    }

    private sealed class FakeWorkerClient : IMediaWorkerClient
    {
        public int Calls { get; private set; }
        public string? LastFormat { get; private set; }
        public bool LastAnimated { get; private set; }
        public Exception? Failure { get; init; }
        public WorkerImageResult Result { get; init; } =
            new(Stream.Null, FakeImage.Bytes.Length, "image/png", "png", 0, 0, false, 1);

        public Task<IReadOnlyList<WorkerProbeEntry>> ProbeAsync(
            string query, int maxEntries, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkerDownloadJob> StartDownloadAsync(
            string query,
            IReadOnlyList<WorkerDownloadSelection> entries,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkerCompressionResult> CompressAsync(
            Stream input, long? length, string method, int crf, int audioBitrateKbps,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkerImageResult> NormalizeImageAsync(
            Stream input, long length, int maxDimension, string format, bool animated,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            LastFormat = format;
            LastAnimated = animated;

            return Failure is not null
                ? Task.FromException<WorkerImageResult>(Failure)
                : Task.FromResult(Result with
                {
                    Stream = new MemoryStream(FakeImage.Bytes, writable: false)
                });
        }
    }

    private static class FakeImage
    {
        // Width and height of the bytes the fake worker sends back, for the size check.
        public static readonly byte[] Bytes = new byte[32];
    }
}
