using Dotto.Ffmpeg.Contracts;
using Dotto.Ffmpeg.Settings;
using Dotto.MediaWorker;
using Microsoft.Extensions.Options;

namespace Dotto.Ffmpeg.Strategies;

/// <summary>
/// Compression runs in the media worker; this strategy only forwards the input
/// stream and maps the worker result/failure onto <see cref="CompressionResult"/>.
/// </summary>
internal sealed class WorkerCompressionStrategy(
    IMediaWorkerClient client,
    IOptions<CompressionSettings> settings,
    CompressionMethod method)
    : IVideoCompressorStrategy
{
    private readonly CompressionSettings _settings = settings.Value;

    public async Task<CompressionResult> CompressAsync(
        Stream input, CancellationToken cancellationToken = default)
    {
        var fallbackExtension = method == CompressionMethod.Vp9 ? ".webm" : ".mp4";
        var strategySettings = _settings.Strategies.TryGetValue(method, out var configured)
            ? configured
            : new StrategySettings();

        try
        {
            var length = input.CanSeek && input.Length >= input.Position
                ? input.Length - input.Position
                : (long?)null;

            var methodName = method == CompressionMethod.Vp9 ? "vp9" : "av1";
            var result = await client.CompressAsync(
                input,
                length,
                methodName,
                strategySettings.Crf,
                strategySettings.AudioBitrateKbps,
                cancellationToken);

            return new CompressionResult(
                result.Stream,
                result.OriginalSize,
                result.CompressedSize,
                true,
                null,
                "." + result.Extension);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var message = exception is MediaWorkerException { Details: { Length: > 0 } details }
                ? $"{exception.Message}: {details}"
                : exception.Message;

            return new CompressionResult(
                Stream.Null,
                0,
                0,
                false,
                message,
                fallbackExtension);
        }
    }
}
