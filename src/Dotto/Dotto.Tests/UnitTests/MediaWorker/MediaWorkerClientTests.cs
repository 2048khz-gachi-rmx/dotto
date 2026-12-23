using System.Net;
using System.Text;
using System.Text.Json;
using Dotto.Common.Exceptions;
using Dotto.MediaWorker;
using NSubstitute;
using NUnit.Framework;
using Shouldly;

namespace Dotto.Tests.UnitTests.MediaWorker;

[TestFixture]
public class MediaWorkerClientTests
{
    private static MediaWorkerSettings Settings() => new()
    {
        BaseUrl = "http://worker:8080",
        RequestTimeout = TimeSpan.FromSeconds(5),
    };

    private sealed record RecordedRequest(string Method, string PathAndQuery, string? Body);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            Requests.Add(new RecordedRequest(
                request.Method.Method,
                request.RequestUri!.PathAndQuery,
                body));

            return respond(request);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Bytes(byte[] bytes)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes),
        };
        response.Content.Headers.ContentLength = bytes.Length;
        return response;
    }

    [Test]
    public async Task Probe_parses_entries()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK,
            """{"entries":[{"index":1,"info_json":"{\"title\":\"x\"}"}]}"""));

        var client = new MediaWorkerClient(Settings(), handler);
        var entries = await client.ProbeAsync("ytsearch:cats", 5);

        entries.Count.ShouldBe(1);
        entries[0].Index.ShouldBe(1);
        entries[0].InfoJson.ShouldContain("\"title\"");

        var request = handler.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe("POST");
        request.PathAndQuery.ShouldBe("/probe");
        request.Body.ShouldNotBeNull().ShouldContain("\"max_entries\":5");
        request.Body.ShouldContain("\"query\":\"ytsearch:cats\"");
    }

    [Test]
    public async Task Download_files_open_eagerly_and_release_the_job_after_the_last_dispose()
    {
        var handler = new StubHandler(request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("POST", "/download") => Json(HttpStatusCode.OK,
                """{"job_id":"j1","files":[{"index":1,"size":3,"extension":"mp4","title":"t","format_id":"18"},{"index":2,"size":4,"extension":"mp4","title":"t","format_id":"18"}]}"""),
            ("GET", "/jobs/j1/files/1") => Bytes("abc"u8.ToArray()),
            ("GET", "/jobs/j1/files/2") => Bytes("defg"u8.ToArray()),
            ("DELETE", "/jobs/j1") => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var client = new MediaWorkerClient(Settings(), handler);
        var job = await client.StartDownloadAsync("https://example.com/v",
        [
            new WorkerDownloadSelection(new WorkerProbeEntry(1, "{}"), "137+251", "mp4"),
            new WorkerDownloadSelection(new WorkerProbeEntry(2, "{}"), "18"),
        ]);

        job.Files.Count.ShouldBe(2);
        job.Files[0].Size.ShouldBe(3);

        // The wire shape is flat {index, info_json, format, merge_output_format} objects, no matter
        // what the client-side selection record looks like.
        var download = handler.Requests.Single(r => r.Method == "POST");
        download.PathAndQuery.ShouldBe("/download");
        download.Body.ShouldNotBeNull();
        download.Body.ShouldContain("\"query\":\"https://example.com/v\"");

        using var payload = JsonDocument.Parse(download.Body);
        var selections = payload.RootElement.GetProperty("entries");
        selections.GetArrayLength().ShouldBe(2);
        selections[0].EnumerateObject().Select(property => property.Name)
            .ShouldBe(["index", "info_json", "format", "merge_output_format"], ignoreOrder: true);
        selections[0].GetProperty("index").GetInt32().ShouldBe(1);
        selections[0].GetProperty("info_json").GetString().ShouldBe("{}");
        selections[0].GetProperty("format").GetString().ShouldBe("137+251");
        selections[0].GetProperty("merge_output_format").GetString().ShouldBe("mp4");
        selections[1].GetProperty("index").GetInt32().ShouldBe(2);
        selections[1].GetProperty("merge_output_format").ValueKind.ShouldBe(JsonValueKind.Null);

        // The ASGI worker streams all of a job's files concurrently, so the
        // client opens every GET up front instead of deferring to first read.
        handler.Requests.Count.ShouldBe(1);

        var first = await job.OpenFileAsync(job.Files[0]);
        first.Length.ShouldBe(3);
        handler.Requests.Count.ShouldBe(2);

        await using (first)
        {
            var buffer = new MemoryStream();
            await first.CopyToAsync(buffer);
            buffer.ToArray().ShouldBe("abc"u8.ToArray());
        }

        handler.Requests.Any(r => r.Method == "DELETE").ShouldBeFalse();

        await using (var second = await job.OpenFileAsync(job.Files[1]))
        {
            var buffer = new MemoryStream();
            await second.CopyToAsync(buffer);
            buffer.ToArray().ShouldBe("defg"u8.ToArray());
        }

        for (var i = 0; i < 100 && !handler.Requests.Any(r => r.Method == "DELETE"); i++)
            await Task.Delay(20);

        handler.Requests.Count(r => r.Method == "DELETE").ShouldBe(1);
        handler.Requests.Single(r => r.Method == "DELETE").PathAndQuery.ShouldBe("/jobs/j1");
    }

    [Test]
    public async Task Opening_the_same_file_twice_waits_for_both_streams()    {
        var handler = new StubHandler(request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("POST", "/download") => Json(HttpStatusCode.OK,
                """{"job_id":"j1","files":[{"index":1,"size":3,"extension":"mp4","title":"t","format_id":"18"}]}"""),
            ("GET", "/jobs/j1/files/1") => Bytes("abc"u8.ToArray()),
            ("DELETE", "/jobs/j1") => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var client = new MediaWorkerClient(Settings(), handler);
        var job = await client.StartDownloadAsync("https://example.com/v",
            [new WorkerDownloadSelection(new WorkerProbeEntry(1, "{}"), "18")]);

        var first = await job.OpenFileAsync(job.Files[0]);
        var second = await job.OpenFileAsync(job.Files[0]);

        await using (first)
            await first.CopyToAsync(Stream.Null);

        await Task.Delay(100);
        handler.Requests.Any(r => r.Method == "DELETE").ShouldBeFalse();

        await using (second)
            await second.CopyToAsync(Stream.Null);

        for (var i = 0; i < 100 && !handler.Requests.Any(r => r.Method == "DELETE"); i++)
            await Task.Delay(20);

        handler.Requests.Count(r => r.Method == "DELETE").ShouldBe(1);
    }

    [Test]
    public async Task Compression_error_does_not_dispose_the_callers_stream()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.BadGateway,
            """{"error":"ffmpeg failed"}"""));
        var client = new MediaWorkerClient(Settings(), handler);
        var input = new MemoryStream("abc"u8.ToArray());

        await Should.ThrowAsync<MediaWorkerException>(
            () => client.CompressAsync(input, 3, "vp9", 35, 64));

        input.CanRead.ShouldBeTrue();
        input.Position = 0;
        input.ReadByte().ShouldBe((byte)'a');
    }

    [Test]
    public async Task Error_response_becomes_MediaWorkerException_with_details()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.BadGateway,
            """{"error":"yt-dlp failed","details":"extractor boom"}"""));

        var client = new MediaWorkerClient(Settings(), handler);

        var exception = await Should.ThrowAsync<MediaWorkerException>(
            () => client.ProbeAsync("https://example.com/v", 1));

        exception.StatusCode.ShouldBe(502);
        exception.Message.ShouldBe("yt-dlp failed");
        exception.Details.ShouldBe("extractor boom");
    }

    [Test]
    public async Task Transport_failure_becomes_ServiceUnavailable()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("down"));
        var client = new MediaWorkerClient(Settings(), handler);

        await Should.ThrowAsync<ServiceUnavailableException>(
            () => client.ProbeAsync("https://example.com/v", 1));
    }

    [Test]
    public async Task Compress_sends_length_and_returns_headers()
    {
        var handler = new StubHandler(request =>
        {
            request.Content!.Headers.ContentLength.ShouldBe(3);
            var response = Bytes("xy"u8.ToArray());
            response.Headers.Add("X-Original-Size", "10");
            response.Headers.Add("X-Compressed-Size", "2");
            response.Headers.Add("X-Extension", "webm");
            return response;
        });

        var client = new MediaWorkerClient(Settings(), handler);
        var input = new MemoryStream("abc"u8.ToArray());

        var result = await client.CompressAsync(input, 3, "vp9", 35, 64);

        result.OriginalSize.ShouldBe(10);
        result.CompressedSize.ShouldBe(2);
        result.Extension.ShouldBe("webm");

        var output = new MemoryStream();
        await result.Stream.CopyToAsync(output);
        output.ToArray().ShouldBe("xy"u8.ToArray());

        var request = handler.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe("PUT");
        request.PathAndQuery.ShouldBe("/compress?method=vp9&crf=35&audio_bitrate_kbps=64");
    }

    [Test]
    public async Task Compress_spools_a_non_seekable_input_to_learn_its_length()
    {
        var handler = new StubHandler(request =>
        {
            request.Content!.Headers.ContentLength.ShouldBe(3);
            return Bytes("z"u8.ToArray());
        });

        var client = new MediaWorkerClient(Settings(), handler);
        var input = new NonSeekableStream(new MemoryStream("abc"u8.ToArray()));

        var result = await client.CompressAsync(input, null, "av1", 38, 64);
        result.Extension.ShouldBe("bin");
        result.Stream.Dispose();
    }
}

internal sealed class NonSeekableStream(Stream inner) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => inner.ReadAsync(buffer, cancellationToken);

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            inner.Dispose();
        base.Dispose(disposing);
    }
}
