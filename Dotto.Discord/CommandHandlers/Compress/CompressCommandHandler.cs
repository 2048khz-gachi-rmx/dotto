using Dotto.Application.Abstractions.VideoProcessing;
using Dotto.Common;
using Dotto.Discord.Models.Compress;
using Dotto.Ffmpeg.Contracts;
using Dotto.Ffmpeg.Settings;
using Microsoft.Extensions.Options;
using NetCord.Rest;

namespace Dotto.Discord.CommandHandlers.Compress;

internal class CompressCommandHandler(
    IVideoCompressionService compressionService,
    IOptions<CompressionSettings> settings)
{
    private readonly CompressionSettings _settings = settings.Value;

    public async Task<CompressMediaResult<T>> CreateMessage<T>(
        List<(Uri Url, string Name)> videos,
        CompressionMethod method,
        bool applyThresholds,
        CancellationToken ct = default)
        where T : IMessageProperties, new()
    {
        var results = new List<(CompressionResult Result, string OriginalName)>();
        var message = new T();

        try
        {
            foreach (var (url, name) in videos)
            {
                using var httpClient = new HttpClient();
                // HeadersRead: the attachment body must not be buffered in the
                // bot's memory; it is streamed (spooled to a temp file by the
                // worker client when its length is unknown).
                using var response = await httpClient.GetAsync(
                    url, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();

                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                // ResponseHeadersRead ends HttpClient's own timeout at the
                // headers, so keep the previous whole-download deadline while
                // the worker consumes the attachment stream.
                using var downloadTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                downloadTimeout.CancelAfter(httpClient.Timeout);
                var result = await compressionService.CompressVideoAsync(
                    stream,
                    new CompressionOptions(method),
                    downloadTimeout.Token);

                results.Add((result, name));
            }

            var failed = results
                .Where(r => !r.Result.Success)
                .Select(r => r.Result.ErrorMessage.IsNullOrWhitespace() ? "unknown error" : r.Result.ErrorMessage)
                .ToList();

            if (failed.Count == results.Count)
            {
                // Nothing compressible came back: report why instead of an
                // empty "-# ()" message with no attachments.
                await DisposeResultsAsync(results.Select(r => r.Result));
                message.WithContent(FailureText(failed));
                return new CompressMediaResult<T>
                {
                    Message = message,
                    Results = results.Select(r => r.Result).ToList(),
                };
            }

            long oldTotal = 0;
            long newTotal = 0;
            var attachments = new List<AttachmentProperties>();

            foreach (var (result, originalName) in results)
            {
                if (!result.Success) continue;

                oldTotal += result.OriginalSize;
                newTotal += result.CompressedSize;

                var outputName = Path.GetFileNameWithoutExtension(originalName) + result.Extension;
                attachments.Add(new AttachmentProperties(outputName, result.OutputStream));
            }

            var ratio = oldTotal > 0 ? (double)newTotal / oldTotal : 1.0;
            var savingBytes = oldTotal - newTotal;

            if (applyThresholds && !ShouldCompress(ratio, savingBytes))
            {
                // oops! all useless
                await DisposeResultsAsync(results.Select(r => r.Result));
                return new CompressMediaResult<T>
                {
                    Message = message
                };
            }

            var compText = "-# ("
                           + string.Join("; ", results
                               .Select(r => r.Result)
                               .Where(r => r.Success)
                               .Select(r => $"{StringUtils.HumanReadableSize(r.OriginalSize)} -> {StringUtils.HumanReadableSize(r.CompressedSize)} " +
                                            $"({Math.Ceiling((r.OriginalSize > 0 ? (double)r.CompressedSize / r.OriginalSize : 1.0) * 100)}%)"))
                           + ")";

            if (failed.Count > 0)
                compText += "\n" + FailureText(failed);

            message.WithContent(compText);
            message.AddAttachments(attachments);

            return new CompressMediaResult<T>
            {
                Message = message,
                AttachedVideos = attachments,
                Results = results.Select(r => r.Result).ToList(),
            };
        }
        catch
        {
            await DisposeResultsAsync(results.Select(r => r.Result));
            throw;
        }
    }

    /// <summary>Small header line listing why each compression failed.</summary>
    private static string FailureText(IReadOnlyList<string> messages)
    {
        const int maxDetailLength = 200;
        var details = string.Join("; ", messages.Select(m =>
            m.Length <= maxDetailLength ? m : m[..maxDetailLength] + "…"));
        return "-# ⚠ compression failed: " + (details.Length <= 1000 ? details : details[..1000] + "…");
    }

    internal bool ShouldCompress(double ratio, long savingBytes)
    {
        if (ratio > _settings.Thresholds.NeverCompressRatio && ratio > _settings.Thresholds.AlwaysCompressRatio)
            return false;

        if (savingBytes < _settings.Thresholds.MinimumSavingBytes && ratio > _settings.Thresholds.AlwaysCompressRatio)
            return false;

        return true;
    }

    private static async Task DisposeResultsAsync(IEnumerable<CompressionResult> results)
    {
        foreach (var result in results)
            await result.OutputStream.DisposeAsync();
    }
}
