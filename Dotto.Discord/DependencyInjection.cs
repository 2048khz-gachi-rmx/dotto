using Dotto.Common.Configuration;
using Dotto.Discord.CommandHandlers.Ai;
using Dotto.Discord.CommandHandlers.Compress;
using Dotto.Discord.CommandHandlers.Config;
using Dotto.Discord.CommandHandlers.Download;
using Dotto.Discord.CommandHandlers.Flags;
using Dotto.Discord.CommandHandlers.Mcp;
using Dotto.Discord.Commands.Ai;
using Dotto.Discord.Commands.Compress;
using Dotto.Discord.Commands.Download;
using Dotto.Discord.Services;
using Dotto.Discord.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Dotto.Discord;

public static class DependencyInjection
{
    public static IServiceCollection AddDiscordIntegration(this IServiceCollection services, IConfigurationSection discordSection)
    {
        services.AddOptions<AutoDownloadSettings>()
            .Bind(discordSection.GetSection("AutoDownload"))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddSingleton<IConfigurationOptionSchema>(
            new ConfigurationOptionSchema("Discord:AutoDownload", typeof(AutoDownloadSettings)));

        services.AddSingleton(s => s.GetRequiredService<IOptions<AutoDownloadSettings>>().Value);

        services.AddSingleton<ReactionManager>();

        services.AddSingleton<IApplicationOwnerProvider, DiscordApplicationOwnerProvider>();
        services.AddSingleton<IBotOwnerService, BotOwnerService>();
        services.AddTransient<IConfigReplySender, ConfigReplySender>();

        AddMessageListeners(services);
        AddCommandHandlers(services);

        return services;
    }

    private static void AddMessageListeners(this IServiceCollection services)
    {
        services.AddScoped<AiSteeringProcessor>();
        services.AddScoped<MessageUrlDownload>();
        services.AddScoped<MessageDownloadReactionProcessor>();
        services.AddScoped<MessageDownloadExecutor>();
        services.AddScoped<AutoVideoCompressor>();
        services.AddScoped<AutoCompressReactionProcessor>();
    }

    private static void AddCommandHandlers(this IServiceCollection services)
    {
        services.AddTransient<DownloadCommandHandler>();
        services.AddTransient<IFlagCommandHandler, FlagCommandHandler>();
        services.AddTransient<CompressCommandHandler>();
        services.AddTransient<AiCommandHandler>();
        services.AddTransient<ConfigCommandHandler>();
        services.AddTransient<McpCommandHandler>();
    }
}