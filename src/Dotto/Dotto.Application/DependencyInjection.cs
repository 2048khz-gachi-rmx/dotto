using Dotto.Common.Configuration;

﻿using Dotto.Application.Abstractions.Ai;
using Dotto.Application.Abstractions.Factories;
using Dotto.Application.Abstractions.MediaProcessing;
using Dotto.Application.Abstractions.VideoProcessing;
using Dotto.Application.Configuration;
using Dotto.Application.Factories;
using Dotto.Application.InternalServices;
using Dotto.Application.InternalServices.MediaProcessing;
using Dotto.Application.InternalServices.VideoProcessing;
using Dotto.Application.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace Dotto.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddOptions<UrlCorrectionSettings>()
            .BindConfiguration("UrlCorrection")
            .ValidateOnStart();

        services.AddOptions<BotSettings>()
            .BindConfiguration("Bot")
            .ValidateDataAnnotations()
            .ValidateOnStart();

        ConfigureConfiguration(services);
        ConfigureFactories(services);
        ConfigureInternalServices(services);


        return services;
    }

    private static void ConfigureConfiguration(IServiceCollection services)
    {
        services.AddSingleton<IConfigurationOptionSchema>(
            new ConfigurationOptionSchema("UrlCorrection", typeof(UrlCorrectionSettings)));

        services.AddSingleton<ConfigurationSchemaRegistry>();
        services.AddSingleton<IConfigurationValueValidator, ConfigurationValueValidator>();
        services.AddScoped<IConfigurationOverrideStore, ConfigurationOverrideStore>();
        services.AddScoped<ISessionHistoryStore, SessionHistoryStore>();
        services.AddScoped<ISessionMessageStore, SessionMessageStore>();
        services.AddScoped<IInteractionConfiguration, InteractionConfiguration>();
    }

    private static void ConfigureInternalServices(IServiceCollection services)
    {
        services.AddHybridCache();
        services.AddScoped<IChannelFlagsService, ChannelFlagsService>();
        services.AddSingleton<IUrlCorrector, UrlCorrector>();
        services.AddSingleton<IMediaDownloader, MediaDownloader>();
        services.AddSingleton<IVideoCompressionService, VideoCompressionService>();
    }

    private static void ConfigureFactories(IServiceCollection services)
    {
        services.AddTransient<IDownloaderServiceFactory, DownloaderServiceFactory>();
    }
}
