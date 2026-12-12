using Dotto.Ai;
using Dotto.Application;
using Dotto.Application.Configuration;
using Dotto.Application.Settings;
using Dotto.Bot.HostedServices;
using Dotto.Common.DateTimeProvider;
using Dotto.Discord;
using Dotto.Discord.Commands;
using Dotto.Discord.EventHandlers;
using Dotto.Discord.ResultHandlers;
using Dotto.Ffmpeg;
using Dotto.Infrastructure.Database;
using Dotto.Infrastructure.Downloader;
using Dotto.Infrastructure.FileUpload;
using Dotto.MediaWorker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetCord.Gateway;
using NetCord.Hosting.Gateway;
using NetCord.Hosting.Services;
using NetCord.Hosting.Services.ApplicationCommands;
using NetCord.Hosting.Services.Commands;
using NetCord.Services.ApplicationCommands;
using NetCord.Services.Commands;

var builder = Host.CreateApplicationBuilder(args);

#region Dotto

// Infrastructure
builder.Services
    .AddDatabase(builder.Configuration.GetRequiredSection("ConnectionString").Value)
    .AddFileUploader()
    .AddMediaWorker()
    .AddDownloader(builder.Configuration.GetSection("Downloader").Bind)
    .AddFfmpeg();

// Application
builder.Services
    .AddSingleton<IDateTimeProvider, DateTimeProvider>()
    .AddApplication()
    .AddAi(builder.Configuration.GetSection("Ai").Bind)
    .AddDiscordIntegration(builder.Configuration.GetRequiredSection("Discord")); // TODO: get rid of configuration in params

// Hosted services
builder.Services
    .AddHostedService<ChannelFlagPoller>();

#endregion

#region Netcord
builder.Services
    .AddDiscordGateway((opt) =>
    {
        opt.Intents = GatewayIntents.GuildMessages
                           | GatewayIntents.DirectMessages
                           | GatewayIntents.MessageContent
                           | GatewayIntents.GuildMessageTyping
                           | GatewayIntents.GuildMessageReactions
                           | GatewayIntents.DirectMessageReactions;
    })
    .AddCommands(cfg =>
    {
        cfg.ResultHandler = new DottoCommandResultHandler<CommandContext>();
    })
    .AddApplicationCommands(cfg =>
    {
        cfg.ResultHandler = new DottoApplicationCommandServiceResultHandler<ApplicationCommandContext>();
    })
    .AddGatewayHandlers(typeof(EventHandlerAssemblyMarker).Assembly);

#endregion

var host = builder.Build();

await host.MigrateDatabase();

var loadedGlobalOverrides = await host.Services.LoadGlobalOverridesAsync(builder.Configuration);
var startupLogger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Dotto.Startup");
var instanceName = host.Services.GetRequiredService<IOptions<BotSettings>>().Value.InstanceName;
startupLogger.LogInformation(
    "Instance '{InstanceName}' loaded {OverrideCount} global configuration override(s)",
    instanceName,
    loadedGlobalOverrides);

host.AddModules(typeof(CommandAssemblyMarker).Assembly);
_ = host.InitializeS3Uploader(); // don't care about waiting for bucket creation lololo

await host.RunAsync();