using Dotto.Common.Configuration;
using Dotto.Ffmpeg.Contracts;
using Dotto.Ffmpeg.Settings;
using Dotto.Ffmpeg.Strategies;
using Dotto.MediaWorker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Dotto.Ffmpeg;

public static class FfmpegDependencyInjection
{
    public static IServiceCollection AddFfmpeg(this IServiceCollection services)
    {
        services.AddOptions<CompressionSettings>()
            .BindConfiguration("Compress")
            .ValidateOnStart();

        services.AddSingleton<IConfigurationOptionSchema>(
            new ConfigurationOptionSchema("Compress", typeof(CompressionSettings)));

        // Encoding runs in the media worker; these only choose the method and
        // forward the stream.
        services.AddKeyedScoped<IVideoCompressorStrategy>(
            CompressionMethod.Vp9,
            (provider, _) => CreateStrategy(provider, CompressionMethod.Vp9));
        services.AddKeyedScoped<IVideoCompressorStrategy>(
            CompressionMethod.Av1,
            (provider, _) => CreateStrategy(provider, CompressionMethod.Av1));

        return services;
    }

    private static WorkerCompressionStrategy CreateStrategy(
        IServiceProvider provider, CompressionMethod method)
        => new(
            provider.GetRequiredService<IMediaWorkerClient>(),
            provider.GetRequiredService<IOptions<CompressionSettings>>(),
            method);
}
