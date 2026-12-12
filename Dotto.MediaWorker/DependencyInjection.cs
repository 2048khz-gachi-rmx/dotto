using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Dotto.MediaWorker;

public static class DependencyInjection
{
    /// <summary>
    /// Registers the worker client. <c>MediaWorker:BaseUrl</c> is required:
    /// without it the bot fails at startup instead of silently running
    /// yt-dlp/ffmpeg in-process.
    /// </summary>
    public static IServiceCollection AddMediaWorker(this IServiceCollection services)
    {
        services.AddOptions<MediaWorkerSettings>()
            .BindConfiguration("MediaWorker")
            .ValidateDataAnnotations()
            .Validate(
                settings => Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri)
                            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps),
                "MediaWorker:BaseUrl must be an absolute http(s) URL.")
            .ValidateOnStart();

        services.AddSingleton(provider => provider.GetRequiredService<IOptions<MediaWorkerSettings>>().Value);
        services.AddSingleton<IMediaWorkerClient, MediaWorkerClient>();

        return services;
    }
}
