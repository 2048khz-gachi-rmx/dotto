using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dotto.Application.Abstractions.Factories;
using Dotto.Application.Abstractions.VideoProcessing;
using Dotto.Common.Exceptions;
using Dotto.Application.Abstractions.MediaProcessing;
using Dotto.Application.InternalServices.MediaProcessing;
using Dotto.Discord.CommandHandlers.Compress;
using Dotto.Discord.Models.Compress;
using Dotto.Ffmpeg.Contracts;
using Dotto.Ffmpeg.Settings;
using Dotto.Ffmpeg.Strategies;
using Dotto.Infrastructure.Downloader.Contracts.Abstractions;
using Dotto.Infrastructure.Downloader.Contracts.Models;
using Dotto.Infrastructure.Downloader.Contracts.Models.Metadata;
using Dotto.Infrastructure.Downloader.WorkerDownloader;
using Dotto.MediaWorker;
using Microsoft.Extensions.Options;
using NetCord.Rest;
using NSubstitute;
using NUnit.Framework;
using Shouldly;

namespace Dotto.Tests.UnitTests.MediaWorker;

[TestFixture]
public class WorkerDownloaderTests
{
    private static MediaWorkerSettings Settings() => new()
    {
        BaseUrl = "http://worker:8080",
        RequestTimeout = TimeSpan.FromSeconds(5),
    };

    private static string ProbeInfo() => JsonSerializer.Serialize(new
    {
        title = "Video",
        ext = "mp4",
        format_id = "18",
        url = "https://example.com/v",
    });

    [Test]
    public async Task Probe_download_preserves_picker_metadata_and_returns_job_streams()
    {
        var http = new MediaWorkerClient(Settings(), new DelegateHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.NoContent)));
        var job = new WorkerDownloadJob(http, "job-1",
            [new WorkerFileInfo(1, 10, "mp4")]);

        var client = Substitute.For<IMediaWorkerClient>();
        client.ProbeAsync("https://example.com/v", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new WorkerProbeEntry(1, ProbeInfo())]);
        client.StartDownloadAsync("https://example.com/v", Arg.Any<IReadOnlyList<WorkerDownloadSelection>>(),
                Arg.Any<CancellationToken>())
            .Returns(job);

        var downloader = new WorkerYtdlDownloaderService(client);
        var media = await downloader.Download("https://example.com/v", new DownloadOptions());

        media.Count.ShouldBe(1);
        media[0].Number.ShouldBe(1);
        media[0].FileSize.ShouldBe(10);
        media[0].FileExtension.ShouldBe(".mp4");
        media[0].Metadata.Title.ShouldBe("Video");
        media[0].Video.Length.ShouldBe(10);

        await client.Received(1).StartDownloadAsync(
            "https://example.com/v",
            Arg.Is<IReadOnlyList<WorkerDownloadSelection>>(selections =>
                selections.Count == 1 && selections[0].Entry.Index == 1 && selections[0].Format == "18"),
            Arg.Any<CancellationToken>());

        media[0].Dispose();
    }

    [Test]
    public async Task Picked_container_is_forwarded_to_the_worker()
    {
        const string info = """
            {"title":"Video","ext":"mp4","format_id":"137+251","url":"https://example.com/v","formats":[
              {"format_id":"137","ext":"mp4","video_ext":"mp4","audio_ext":"none","vcodec":"avc1.640028","acodec":"none","width":1920,"height":1080,"filesize":7343658},
              {"format_id":"140","ext":"m4a","video_ext":"none","audio_ext":"m4a","vcodec":"none","acodec":"mp4a.40.2","filesize":313727,"abr":129.759},
              {"format_id":"251","ext":"webm","video_ext":"none","audio_ext":"webm","vcodec":"none","acodec":"opus","filesize":305084,"abr":126.322}
            ]}
            """;

        var http = new MediaWorkerClient(Settings(), new DelegateHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.NoContent)));
        var job = new WorkerDownloadJob(http, "job-1",
            [new WorkerFileInfo(1, 10, "mp4")]);

        var client = Substitute.For<IMediaWorkerClient>();
        client.ProbeAsync("https://example.com/v", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new WorkerProbeEntry(1, info)]);
        client.StartDownloadAsync("https://example.com/v", Arg.Any<IReadOnlyList<WorkerDownloadSelection>>(),
                Arg.Any<CancellationToken>())
            .Returns(job);

        var downloader = new WorkerYtdlDownloaderService(client);
        var media = await downloader.Download("https://example.com/v",
            new DownloadOptions { MaxFilesize = 10 * 1024 * 1024 });

        // mp4 video + opus audio: yt-dlp's own table would merge this into an MKV
        await client.Received(1).StartDownloadAsync(
            "https://example.com/v",
            Arg.Is<IReadOnlyList<WorkerDownloadSelection>>(selections =>
                selections.Count == 1
                && selections[0].Format == "137+251"
                && selections[0].MergeOutputFormat == "mp4"),
            Arg.Any<CancellationToken>());

        media[0].Dispose();
    }

    [Test]
    public async Task Failed_file_open_is_not_hidden_by_a_failed_job_release()
    {
        var http = new MediaWorkerClient(Settings(), new DelegateHandler(request =>
            (request.Method.Method, request.RequestUri!.AbsolutePath) switch
            {
                ("POST", "/probe") => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"entries":[{"index":1,"info_json":"{\"title\":\"Video\",\"ext\":\"mp4\",\"format_id\":\"18\",\"url\":\"https://example.com/v\"}"}]}""",
                        Encoding.UTF8, "application/json"),
                },
                ("POST", "/download") => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"job_id":"j1","files":[{"index":1,"size":3,"extension":"mp4"}]}""",
                        Encoding.UTF8, "application/json"),
                },
                ("GET", "/jobs/j1/files/1") => new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"error":"file open failed"}""",
                        Encoding.UTF8, "application/json"),
                },
                ("DELETE", "/jobs/j1") => throw new HttpRequestException("release failed"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            }));

        var downloader = new WorkerYtdlDownloaderService(http);
        var exception = await Should.ThrowAsync<MediaWorkerException>(
            () => downloader.Download("https://example.com/v", new DownloadOptions()));

        exception.Message.ShouldBe("file open failed");
    }

    [Test]
    public async Task Unparseable_metadata_is_a_downloader_error()
    {
        var client = Substitute.For<IMediaWorkerClient>();
        client.ProbeAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new WorkerProbeEntry(1, "not json")]);

        var downloader = new WorkerYtdlDownloaderService(client);

        await Should.ThrowAsync<ApplicationException>(
            () => downloader.Download("https://example.com/v", new DownloadOptions()));
    }

    [Test]
    public async Task Worker_probe_failure_maps_to_application_exception_with_details()
    {
        // Worker-side failures (yt-dlp errors, URL-policy rejections, limits)
        // must not escape as MediaWorkerException or MediaDownloader aborts the
        // whole fallback chain instead of trying Cobalt.
        var client = Substitute.For<IMediaWorkerClient>();
        client.ProbeAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<WorkerProbeEntry>>>(_ =>
                throw new MediaWorkerException(502, "yt-dlp exited with code 1", "boom"));

        var downloader = new WorkerYtdlDownloaderService(client);
        var exception = await Should.ThrowAsync<ApplicationException>(
            () => downloader.Download("https://example.com/v", new DownloadOptions()));

        exception.Message.ShouldBe("yt-dlp exited with code 1");
        exception.InnerException.ShouldNotBeNull().Message.ShouldBe("boom");
    }

    [Test]
    public async Task Worker_download_failure_maps_to_application_exception()
    {
        var client = Substitute.For<IMediaWorkerClient>();
        client.ProbeAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new WorkerProbeEntry(1, ProbeInfo())]);
        client.StartDownloadAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<WorkerDownloadSelection>>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<WorkerDownloadJob>>(_ => throw new MediaWorkerException(413, "too many entries"));

        var downloader = new WorkerYtdlDownloaderService(client);
        var exception = await Should.ThrowAsync<ApplicationException>(
            () => downloader.Download("https://example.com/v", new DownloadOptions()));

        exception.Message.ShouldBe("too many entries");
        exception.InnerException.ShouldBeNull();
    }
}

[TestFixture]
public class MediaDownloaderFallbackTests
{
    private static DownloadedMedia FakeMedia() => new()
    {
        Video = new MemoryStream([1, 2, 3]),
        FileSize = 3,
        Number = 1,
        Metadata = new DownloadedMediaMetadata { Title = "x" },
        VideoFormat = null,
        AudioFormat = null,
    };

    [Test]
    public async Task Worker_unavailable_falls_through_to_cobalt()
    {
        var worker = Substitute.For<IDownloaderService>();
        worker.Download(Arg.Any<string>(), Arg.Any<DownloadOptions>(), Arg.Any<CancellationToken>())
            .Returns<Task<IList<DownloadedMedia>>>(_ => throw new ServiceUnavailableException("media worker"));

        var cobalt = Substitute.For<IDownloaderService>();
        cobalt.Download(Arg.Any<string>(), Arg.Any<DownloadOptions>(), Arg.Any<CancellationToken>())
            .Returns([FakeMedia()]);

        var factory = Substitute.For<IDownloaderServiceFactory>();
        factory.CreateDownloaderService(Arg.Any<string>()).Returns([worker, cobalt]);

        var corrector = Substitute.For<IUrlCorrector>();
        corrector.CorrectUrl(Arg.Any<Uri>()).Returns(call => call.Arg<Uri>());

        var downloader = new MediaDownloader(corrector, factory);
        var result = await downloader.DownloadMediaFromUrl(new Uri("https://example.com/v"), new DownloadOptions());

        result.IsSuccess.ShouldBeTrue();
        result.Media.Count.ShouldBe(1);
        result.Errors.ShouldHaveSingleItem().ErrorCode.ShouldBe(Dotto.Application.Models.MediaErrorCode.ServiceUnavailable);
    }

    [Test]
    public async Task Both_backends_failing_reports_both_errors()
    {
        var worker = Substitute.For<IDownloaderService>();
        worker.Download(Arg.Any<string>(), Arg.Any<DownloadOptions>(), Arg.Any<CancellationToken>())
            .Returns<Task<IList<DownloadedMedia>>>(_ =>
                throw new ApplicationException("yt-dlp failed", new Exception("boom")));

        var cobalt = Substitute.For<IDownloaderService>();
        cobalt.Download(Arg.Any<string>(), Arg.Any<DownloadOptions>(), Arg.Any<CancellationToken>())
            .Returns<Task<IList<DownloadedMedia>>>(_ => throw new ServiceUnavailableException("cobalt"));

        var factory = Substitute.For<IDownloaderServiceFactory>();
        factory.CreateDownloaderService(Arg.Any<string>()).Returns([worker, cobalt]);

        var corrector = Substitute.For<IUrlCorrector>();
        corrector.CorrectUrl(Arg.Any<Uri>()).Returns(call => call.Arg<Uri>());

        var downloader = new MediaDownloader(corrector, factory);
        var result = await downloader.DownloadMediaFromUrl(new Uri("https://example.com/v"), new DownloadOptions());

        result.IsSuccess.ShouldBeFalse();
        result.Errors.Count.ShouldBe(2);
        result.Errors.ShouldContain(error =>
            error.ErrorCode == Dotto.Application.Models.MediaErrorCode.DownloaderError
            && error.Details == "boom");
    }
}

[TestFixture]
public class WorkerCompressionStrategyTests
{
    private static IOptions<CompressionSettings> Settings(CompressionMethod method)
        => Options.Create(new CompressionSettings
        {
            Strategies = new Dictionary<CompressionMethod, StrategySettings>
            {
                [method] = new() { Crf = 40, AudioBitrateKbps = 64 },
            },
        });

    [Test]
    public async Task Worker_result_maps_to_compression_result()
    {
        var client = Substitute.For<IMediaWorkerClient>();
        client.CompressAsync(Arg.Any<Stream>(), 3, "vp9", 40, 64, Arg.Any<CancellationToken>())
            .Returns(new WorkerCompressionResult(new MemoryStream("xy"u8.ToArray()), 10, 2, "webm"));

        var strategy = new WorkerCompressionStrategy(client, Settings(CompressionMethod.Vp9), CompressionMethod.Vp9);
        var result = await strategy.CompressAsync(new MemoryStream("abc"u8.ToArray()));

        result.Success.ShouldBeTrue();
        result.Extension.ShouldBe(".webm");
        result.OriginalSize.ShouldBe(10);
        result.CompressedSize.ShouldBe(2);

        var output = new MemoryStream();
        await result.OutputStream.CopyToAsync(output);
        output.ToArray().ShouldBe("xy"u8.ToArray());
    }

    [Test]
    public async Task Worker_failure_becomes_a_failed_result_with_details()
    {
        var client = Substitute.For<IMediaWorkerClient>();
        client.CompressAsync(Arg.Any<Stream>(), Arg.Any<long?>(), Arg.Any<string>(), Arg.Any<int>(),
                Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<Task<WorkerCompressionResult>>(_ =>
                throw new MediaWorkerException(422, "ffmpeg exited with code 1", "decode boom"));

        var strategy = new WorkerCompressionStrategy(client, Settings(CompressionMethod.Av1), CompressionMethod.Av1);
        var result = await strategy.CompressAsync(new MemoryStream("abc"u8.ToArray()));

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull().ShouldContain("decode boom");
        result.OutputStream.ShouldBeSameAs(Stream.Null);
        result.Extension.ShouldBe(".mp4");
    }

    [Test]
    public async Task Non_seekable_input_is_forwarded_without_a_length()
    {
        var client = Substitute.For<IMediaWorkerClient>();
        client.CompressAsync(Arg.Any<Stream>(), null, "vp9", 40, 64, Arg.Any<CancellationToken>())
            .Returns(new WorkerCompressionResult(new MemoryStream(), 1, 1, "webm"));

        var strategy = new WorkerCompressionStrategy(client, Settings(CompressionMethod.Vp9), CompressionMethod.Vp9);
        await using var input = new NonSeekableStream(new MemoryStream("abc"u8.ToArray()));

        var result = await strategy.CompressAsync(input);

        result.Success.ShouldBeTrue();
    }
}

[TestFixture]
public class CompressionThresholdTests
{
    private static CompressCommandHandler Handler() => new(
        Substitute.For<Dotto.Application.Abstractions.VideoProcessing.IVideoCompressionService>(),
        Options.Create(new CompressionSettings
        {
            Thresholds = new ThresholdsSettings
            {
                NeverCompressRatio = 0.90,
                AlwaysCompressRatio = 0.50,
                MinimumSavingBytes = 1_048_576,
            },
        }));

    [Test]
    public void Ineffective_compression_is_discarded()
    {
        Handler().ShouldCompress(0.95, 10_000_000).ShouldBeFalse();
        Handler().ShouldCompress(0.70, 100).ShouldBeFalse();
    }

    [Test]
    public void Worthwhile_compression_is_kept()
    {
        Handler().ShouldCompress(0.40, 100).ShouldBeTrue();
        Handler().ShouldCompress(0.70, 2_000_000).ShouldBeTrue();
    }
}

[TestFixture]
public class CompressCommandHandlerTests
{
    private static CompressCommandHandler Handler(IVideoCompressionService service)
        => new(service, Options.Create(new CompressionSettings
        {
            Thresholds = new ThresholdsSettings
            {
                NeverCompressRatio = 0.90,
                AlwaysCompressRatio = 0.50,
                MinimumSavingBytes = 1_048_576,
            },
        }));

    private static IVideoCompressionService ServiceReturning(params CompressionResult[] results)
    {
        var service = Substitute.For<IVideoCompressionService>();
        service.CompressVideoAsync(Arg.Any<Stream>(), Arg.Any<CompressionOptions>(), Arg.Any<CancellationToken>())
            .Returns(results[0], results.Skip(1).ToArray());
        return service;
    }

    private static CompressionResult Success(Stream output) =>
        new(output, 1_000_000, 400_000, true, null, ".webm");

    private static CompressionResult Failure(string message) =>
        new(Stream.Null, 0, 0, false, message, ".webm");

    [Test]
    public async Task Threshold_discard_disposes_the_worker_result_stream()
    {
        using var server = new SingleShotHttpServer("abc"u8.ToArray());
        var output = new TrackingStream(new MemoryStream("xy"u8.ToArray()));
        // 9.5/10 = 0.95 > NeverCompressRatio -> discarded as not worthwhile.
        var service = Substitute.For<IVideoCompressionService>();
        service.CompressVideoAsync(Arg.Any<Stream>(), Arg.Any<CompressionOptions>(), Arg.Any<CancellationToken>())
            .Returns(new CompressionResult(output, 10_000_000, 9_500_000, true, null, ".webm"));

        var result = await Handler(service).CreateMessage<InteractionMessageProperties>(
            [(server.Url, "v.mp4")], CompressionMethod.Vp9, applyThresholds: true);
        await using var _ = result;

        result.HasAnyMedia.ShouldBeFalse();
        output.Disposed.ShouldBeTrue();
    }

    [Test]
    public async Task All_failed_compression_surfaces_the_error_message()
    {
        using var server = new SingleShotHttpServer("abc"u8.ToArray());
        var handler = Handler(ServiceReturning(Failure("ffmpeg exited with code 1: decode boom")));

        var result = await handler.CreateMessage<InteractionMessageProperties>(
            [(server.Url, "v.mp4")], CompressionMethod.Vp9, applyThresholds: true);
        await using var _ = result;

        result.HasAnyMedia.ShouldBeFalse();
        result.Message.Content.ShouldNotBeNull();
        result.Message.Content.ShouldContain("compression failed");
        result.Message.Content.ShouldContain("ffmpeg exited with code 1: decode boom");
    }

    [Test]
    public async Task Partial_failure_still_posts_the_successful_attachments()
    {
        using var first = new SingleShotHttpServer("abc"u8.ToArray());
        using var second = new SingleShotHttpServer("def"u8.ToArray());
        var output = new TrackingStream(new MemoryStream("xy"u8.ToArray()));
        var handler = Handler(ServiceReturning(Success(output), Failure("worker busy")));

        var result = await handler.CreateMessage<InteractionMessageProperties>(
            [(first.Url, "one.mp4"), (second.Url, "two.mp4")],
            CompressionMethod.Vp9, applyThresholds: false);
        await using var _ = result;

        result.HasAnyMedia.ShouldBeTrue();
        result.AttachedVideos.Count.ShouldBe(1);
        result.Message.Content.ShouldNotBeNull();
        result.Message.Content.ShouldContain("-> ");
        result.Message.Content.ShouldContain("worker busy");
    }
}

/// <summary>Serves one fixed-body GET response on a loopback port.</summary>
internal sealed class SingleShotHttpServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly Task _serve;

    public Uri Url { get; }

    public SingleShotHttpServer(byte[] body)
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Url = new Uri($"http://127.0.0.1:{port}/v.mp4");

        _serve = Task.Run(async () =>
        {
            using var client = await _listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();

            // Drain the request head so the client is not still writing when
            // the response arrives.
            var head = new byte[8192];
            var received = 0;
            while (received < 4 || head.AsSpan(0, received).IndexOf("\r\n\r\n"u8) < 0)
            {
                var read = await stream.ReadAsync(head.AsMemory(received));
                if (read == 0)
                    return;
                received += read;
                if (received >= head.Length)
                    return;
            }

            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: video/mp4\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header);
            await stream.WriteAsync(body);
        });
    }

    public void Dispose()
    {
        _listener.Stop();
        _serve.Wait(TimeSpan.FromSeconds(5));
    }
}

internal sealed class TrackingStream(Stream inner) : Stream
{
    public bool Disposed { get; private set; }

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => inner.ReadAsync(buffer, offset, count, cancellationToken);
    public override void Flush() => inner.Flush();
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => inner.SetLength(value);
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Disposed = true;
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}

internal sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(respond(request));
}
