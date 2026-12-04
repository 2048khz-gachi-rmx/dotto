using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Dotto.Application.Abstractions.Upload;
using Microsoft.Extensions.Options;

namespace Dotto.Infrastructure.FileUpload;

public class S3UploadService(IAmazonS3 s3Client, IOptions<S3Settings> s3Settings) : IUploadService
{
    private S3Settings S3Settings => s3Settings.Value;

    public long MaxFileSizeBytes => S3Settings.MaxFileSizeBytes;

    public async Task<Uri> UploadFile(Stream stream, long fileSize, string? filename, string? contentType, CancellationToken token)
    {
        // Objects are keyed by a random file id, not the original filename:
        // filenames are attacker-influenced and the bucket is public-read, so a
        // repeat name could overwrite an unrelated object. The original name is
        // preserved as the download filename instead.
        var key = Guid.NewGuid().ToString("N");

        // Sandbox files arrive as forward-only streams, so the SDK cannot measure, seek or sign the
        // body: it falls back to chunk framing and leaves `Content-Encoding: aws-chunked` on the
        // object, which tells a browser the bytes are in an encoding it does not know. A temp copy
        // makes the request ordinary.
        await using var buffered = await BufferIfNeededAsync(stream, token);
        var body = buffered.Stream;

        var request = new PutObjectRequest()
        {
            BucketName = s3Settings.Value.BucketName,
            Key = key,
            ContentType = contentType,
            AutoCloseStream = false,
            UseChunkEncoding = false,
            InputStream = body
        };

        // The body is measured now, so the SDK never has to guess.
        request.Headers.ContentLength = body.Length;

        if (filename is not null)
            request.Headers.ContentDisposition = ContentDispositionFor(contentType, filename);

        await s3Client.PutObjectAsync(request, token);

        var publicLink = new Uri(
            new Uri(s3Client.Config.ServiceURL, UriKind.Absolute),
            $"{S3Settings.BucketName}/{WebUtility.UrlEncode(key)}");

        return publicLink;
    }

    public async Task InitializeBucket()
    {
        var mbArgs = new PutBucketRequest()
        {
            BucketName = S3Settings.BucketName
        };

        try
        {
            await s3Client.PutBucketAsync(mbArgs);
        }
        catch (BucketAlreadyOwnedByYouException) { /* weep about it */ }

        var policy = new PutBucketPolicyRequest()
        {
            BucketName = S3Settings.BucketName,
            Policy = 
                $$"""
                  {
                      "Version": "2012-10-17",
                      "Statement": [
                          {
                              "Effect": "Allow",
                              "Principal": {
                                  "AWS": [
                                      "*"
                                  ]
                              },
                              "Action": [
                                  "s3:GetObject"
                              ],
                              "Resource": [
                                  "arn:aws:s3:::{{S3Settings.BucketName}}/*"
                              ]
                          }
                      ]
                  }
                  """
        };

        await s3Client.PutBucketPolicyAsync(policy);
    }

    /// <summary>
    /// Browsers download anything served as a file rather than a document, and `attachment` makes
    /// a video a file even when the type says video. Inline for what a browser can play, the
    /// header that marks an attachment for everything else.
    /// </summary>
    private static string ContentDispositionFor(string? contentType, string filename)
    {
        var playable = contentType is not null
                       && (contentType.StartsWith("video/", StringComparison.Ordinal)
                           || contentType.StartsWith("audio/", StringComparison.Ordinal)
                           || contentType.StartsWith("image/", StringComparison.Ordinal)
                           || contentType.StartsWith("text/", StringComparison.Ordinal)
                           || contentType == "application/pdf");

        var disposition = playable ? "inline" : "attachment";
        return $"{disposition}; filename*=UTF-8''{Uri.EscapeDataString(filename)}";
    }

    /// <summary>
    /// A forward-only stream cannot be measured or signed, so it is copied to a temp file first.
    /// </summary>
    private static async Task<BufferedBody> BufferIfNeededAsync(Stream stream, CancellationToken token)
    {
        if (stream.CanSeek)
            return new BufferedBody(stream, owned: null);

        var temp = new FileStream(
            Path.GetTempFileName(),
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 81920,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);

        try
        {
            await stream.CopyToAsync(temp, token);
            temp.Position = 0;
        }
        catch
        {
            await temp.DisposeAsync();
            throw;
        }

        return new BufferedBody(temp, owned: temp);
    }

    private sealed class BufferedBody(Stream stream, FileStream? owned) : IAsyncDisposable
    {
        public Stream Stream { get; } = stream;

        public ValueTask DisposeAsync() => owned?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
