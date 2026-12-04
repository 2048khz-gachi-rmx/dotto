using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Dotto.Infrastructure.FileUpload;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;

namespace Dotto.Tests.UnitTests.FileUpload;

public class S3UploadServiceTests
{
    [Test]
    public async Task Upload_TellsTheSdkTheBodySize()
    {
        // The sandbox stream is forward-only: reading Length throws, so the SDK depends on being
        // told the size or it refuses the request.
        var size = 85L << 20;
        using var stream = new NonSeekableStream(new byte[16]);
        var s3 = Substitute.For<IAmazonS3>();
        s3.Config.Returns(new AmazonS3Config { ServiceURL = "https://files.example" });

        var settings = Options.Create(new S3Settings
        {
            BucketName = "bucket",
            MaxFileSizeBytes = 100 << 20
        });

        var service = new S3UploadService(s3, settings);
        var url = await service.UploadFile(stream, size, "video.mp4", "video/mp4", CancellationToken.None);

        var request = (PutObjectRequest)s3.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(IAmazonS3.PutObjectAsync))
            .GetArguments()[0]!;

        request.Headers.ContentLength.ShouldBe(size);
        request.Headers.ContentDisposition.ShouldNotBeNull();
        url.ToString().ShouldStartWith("https://files.example/bucket/");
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
