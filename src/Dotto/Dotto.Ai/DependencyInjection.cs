using Dotto.Ai.Agents;
using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.ChatAssistant;
using Dotto.Ai.Agents.Hooks;
using Dotto.Ai.Agents.Sessions;
using Dotto.Ai.Http;
using Dotto.Ai.Images;
using Dotto.Ai.Mcp;
using Dotto.Ai.Prompts;
using Dotto.Ai.Sandbox;
using Dotto.Ai.Settings;
using Dotto.Ai.Tools;
using Dotto.Common.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Dotto.Ai;

public static class DependencyInjection
{
    internal const string ChatAssistantPromptKey = "ChatAssistant";

    public static IServiceCollection AddAi(this IServiceCollection services, Action<AiSettings> configure)
    {
        services.AddOptions<AiSettings>()
            .Configure(configure)
            .ValidateOnStart();

        services.AddSingleton<IValidateOptions<AiSettings>, AiSettingsValidator>();

        services.AddSingleton<IConfigurationOptionSchema>(
            new ConfigurationOptionSchema("Ai", typeof(AiSettings)));
        services.AddSingleton<IConfigurationOptionSchema>(
            new ConfigurationOptionSchema("Ai:Sandbox", typeof(SandboxOptions)));
        services.AddSingleton<IConfigurationOptionSchema>(
            new ConfigurationOptionSchema("Ai:Images", typeof(ImageOptions)));

        services.AddScoped<ContextAccessor>();

        // Singleton: a gateway event runs in its own scope and must find the run in flight.
        services.AddSingleton<SteeringRegistry>();
        services.AddSingleton<ActiveSessionRegistry>();
        RegisterPromptTemplates(services);
        ConfigureChatAssistant(services);
        RegisterSandboxOptions(services);
        RegisterImageOptions(services);
        RegisterSandboxServices(services);

        return services;
    }

    private static void RegisterSandboxOptions(IServiceCollection services)
    {
        services.AddOptions<SandboxOptions>()
            .BindConfiguration("Ai:Sandbox")
            .ValidateDataAnnotations()
            .Validate(
                o => Uri.TryCreate(o.DaemonUrl, UriKind.Absolute, out _),
                "Ai:Sandbox:DaemonUrl must be an absolute http(s) URL for the sandboxd sidecar.")
            .ValidateOnStart();
    }

    private static void RegisterImageOptions(IServiceCollection services)
    {
        services.AddOptions<ImageOptions>()
            .BindConfiguration("Ai:Images")
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddSingleton(provider => provider.GetRequiredService<IOptions<ImageOptions>>().Value);

        // Stateless, with one pooled connection handler each: the per-run pending queue belongs
        // to the scoped inbox.
        services.AddSingleton<ImagePipeline>();
        services.AddSingleton<HttpImageFetcher>();

        // Scoped: the pending queue is per invocation.
        services.AddScoped(_ => new ImageInbox());
        services.AddScoped<ITriggeringImageLoader, TriggeringImageLoader>();
    }

    private static void RegisterSandboxServices(IServiceCollection services)
    {
        // Singleton: the daemon client is stateless and pools connections. The bot
        // never talks to the Docker daemon itself; sandboxd does.
        services.AddSingleton(provider =>
        {
            var options = provider.GetRequiredService<IOptions<SandboxOptions>>().Value;
            return SandboxDaemonClient.Create(options.DaemonUrl, options.Token);
        });
        services.AddScoped<ISandbox, Sandbox.Sandbox>();
    }

    private static void RegisterPromptTemplates(IServiceCollection services)
    {
        // Prompt definitions are per-scope configuration; the template contents are not.
        services.AddSingleton<PromptTemplateCache>();
        services.AddScoped<IPromptProvider, PromptProvider>();
    }

    private static void ConfigureChatAssistant(IServiceCollection services)
    {
        services.AddScoped<DiscordTools>();
        services.AddScoped<TerminalTools>();
        services.AddScoped<ImageTools>();
        services.AddScoped<IAiAgentFactory, AiAgentFactory>();
        services.AddScoped<ChatAssistant>();

        services.AddSingleton<McpConnectionPolicy>();
        services.AddSingleton<McpToolNameMapper>();
        services.AddScoped<IMcpServerCatalog, McpServerCatalog>();
        services.AddScoped<IMcpConnectionFactory, McpConnectionFactory>();
        services.AddScoped<McpToolProvider>();
        services.AddScoped<IMcpToolProvider>(sp => sp.GetRequiredService<McpToolProvider>());

        // Singleton: it does no per-run work, only reads configuration and takes the caller's gate.
        services.AddSingleton<ISessionOverviewWriter, SessionOverviewWriter>();
    }
}
