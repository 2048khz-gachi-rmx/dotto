using Docker.DotNet;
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
            // The binder appends to a pre-populated list, so keep the property empty and
            // apply defaults here; this also makes a configured list replace the defaults.
            .PostConfigure(o =>
            {
                o.DnsServers = o.DnsServers.Count == 0
                    ? ["1.1.1.1", "8.8.8.8"]
                    : o.DnsServers.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            })
            .ValidateDataAnnotations()
            .Validate(
                o => o.MemoryMb > o.WorkTmpfsMb,
                "Ai:Sandbox:MemoryMb must be larger than Ai:Sandbox:WorkTmpfsMb " +
                "(tmpfs pages count against the container memory cgroup).")
            .Validate(
                o => o.DnsServers.All(ip => System.Net.IPAddress.TryParse(ip, out _)),
                "Ai:Sandbox:DnsServers must contain only IP addresses.")
            .ValidateOnStart();
    }

    private static void RegisterImageOptions(IServiceCollection services)
    {
        services.AddOptions<ImageOptions>()
            .BindConfiguration("Ai:Images")
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddSingleton(provider => provider.GetRequiredService<IOptions<ImageOptions>>().Value);

        // Stateless, with one pooled connection handler each: the per-run budget and dedupe
        // belong to the scoped inbox.
        services.AddSingleton<ImagePipeline>();
        services.AddSingleton<HttpImageFetcher>();

        // Scoped: the budget and the pending queue are per invocation.
        services.AddScoped(provider => new ImageInbox(
            provider.GetRequiredService<ImageOptions>().MaxImagesPerInvocation));
        services.AddScoped<ITriggeringImageLoader, TriggeringImageLoader>();
    }

    private static void RegisterSandboxServices(IServiceCollection services)    {
        // Singleton: DockerClient is thread-safe and pools connections.
        services.AddSingleton<IDockerClient>(_ => new DockerClientBuilder().Build());

        services.AddScoped<ISandbox, Sandbox.Sandbox>();
        services.AddHostedService<SandboxIpcSweeper>();
        services.AddHostedService<SandboxRuntimeProbe>();
        services.AddHostedService<SandboxReaper>();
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
