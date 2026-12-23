using Amazon.S3;
using Amazon.S3.Model;
using Dotto.Infrastructure.FileUpload;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;

namespace Dotto.Tests.UnitTests.FileUpload;

public class S3UploadServiceTests
{
    private const string ServiceUrl = "https://files.example";

    [Test]
    public async Task Upload_SendsAMeasuredSeekableBody()
    {
        // The sandbox stream is forward-only: reading Length throws, so the SDK needs a stream it
        // can measure. The copy is measured rather than trusting the size the caller reported.
        var content = new byte[32];
        using var stream = new NonSeekableStream(content);
        var (service, sent) = CreateService();

        await service.UploadFile(stream, 85L << 20, "video.mp4", "video/mp4", CancellationToken.None);

        var request = sent.ShouldHaveSingleItem();
        request.BodyWasSeekable.ShouldBeTrue();
        request.ContentLength.ShouldBe(content.Length);
    }

    [Test]
    public async Task Upload_LeavesPlayableMediaWithoutADisposition()
    {
        // Discord's unfurler only builds a player when the header is absent; Firefox would honour
        // inline, but a link that plays in the browser and not in chat is not what is wanted.
        var (service, sent) = CreateService();

        await service.UploadFile(new MemoryStream(new byte[16]), 16, "clip.webm", "video/webm", CancellationToken.None);

        sent.ShouldHaveSingleItem().Disposition.ShouldBeNull();
    }

    [Test]
    public async Task Upload_SendsOtherFilesAsAttachments()
    {
        var (service, sent) = CreateService();

        await service.UploadFile(
            new MemoryStream(new byte[16]), 16, "bundle.zip", "application/zip", CancellationToken.None);

        sent.ShouldHaveSingleItem().Disposition.ShouldStartWith("attachment;");
    }

    /// <summary>Recorded while the request is in flight: the body is disposed once the upload returns.</summary>
    private sealed record Sent(long? ContentLength, bool BodyWasSeekable, string? Disposition);

    private static (S3UploadService Service, List<Sent> Sent) CreateService()
    {
        var sent = new List<Sent>();
        var s3 = Substitute.For<IAmazonS3>();
        s3.Config.Returns(new AmazonS3Config { ServiceURL = ServiceUrl });
        s3.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<PutObjectRequest>().ShouldNotBeNull();
                sent.Add(new Sent(
                    request.Headers.ContentLength,
                    request.InputStream?.CanSeek ?? false,
                    request.Headers.ContentDisposition));
                return Task.FromResult(new PutObjectResponse());
            });

        var settings = Options.Create(new S3Settings
        {
            BucketName = "bucket",
            MaxFileSizeBytes = 100 << 20
        });

        return (new S3UploadService(s3, settings), sent);
    }

    private sealed class NonSeekableStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
    }
}
