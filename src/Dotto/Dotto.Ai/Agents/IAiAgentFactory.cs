using System.ClientModel;
using System.Reflection;
using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.Hooks;
using Dotto.Ai.AgentLoop;
using Dotto.Ai.Settings;
using Dotto.Ai.Tools;
using Dotto.Application.Abstractions.Ai;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAI;

namespace Dotto.Ai.Agents;

/// <summary>
/// Builds the AI chat client and agent for a specific effective <see cref="AiSettings"/>,
/// so per-interaction configuration (guild/channel/user overrides) reaches the model.
/// </summary>
public interface IAiAgentFactory
{
    IChatClient CreateChatClient(AiSettings settings);

    /// <summary>
    /// The tools this run may call. Built per run: the fork tool needs the run's feature, and the
    /// sandbox decision is per configuration, not per process.
    /// </summary>
    IReadOnlyList<AgentTool> BuildTools(AgentRun run, ulong authorId);
}

internal sealed class AiAgentFactory : IAiAgentFactory
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IOptions<SandboxOptions> _sandboxOptions;
    private readonly Func<AiSettings, IChatClient>? _chatClientFactory;

    public AiAgentFactory(IServiceProvider serviceProvider, IOptions<SandboxOptions> sandboxOptions)
        : this(serviceProvider, sandboxOptions, null)
    {
    }

    /// <summary>Test seam: substitutes the OpenAI client while keeping the real agent wiring.</summary>
    internal AiAgentFactory(
        IServiceProvider serviceProvider,
        IOptions<SandboxOptions> sandboxOptions,
        Func<AiSettings, IChatClient>? chatClientFactory)
    {
        _serviceProvider = serviceProvider;
        _sandboxOptions = sandboxOptions;
        _chatClientFactory = chatClientFactory;
    }
    private static readonly Type[] ToolClasses = [typeof(DiscordTools), typeof(TerminalTools), typeof(ImageTools)];

    private static readonly Lazy<IEnumerable<(Type SourceType, (MethodInfo Method, ToolAttribute Attribute)[] Tools)>>
        UserAssistantTools = new(() => GetToolMethods(ToolClasses)
            .Select(group => group with
            {
                Tools = group.Tools
                    .Where(tool => tool.Attribute.ToolType.HasFlag(ToolAttribute.ToolTypeFlag.UserAssistant))
                    .ToArray()
            })
            .Where(group => group.Tools.Length > 0));

    /// <summary>
    /// One-shot guard: the factory is scoped, so logging is deduped across instances.
    /// </summary>
    private static int _sandboxDisabledLogged;

    public IChatClient CreateChatClient(AiSettings settings)
    {
        if (_chatClientFactory != null)
            return _chatClientFactory(settings);

        var (apiKey, baseUrl, model) = ResolveConnection(settings);

        if (apiKey == null)
            throw new InvalidOperationException("Trying to use an AI assistant, but no API key provided.");

        var client = new OpenAIClient(
            new ApiKeyCredential(apiKey),
            new OpenAIClientOptions { Endpoint = baseUrl });

        var chatClient = new ReasoningCompatChatClient(client
            .GetChatClient(model)
            .AsIChatClient());

        var loggerFactory = _serviceProvider.GetService<ILoggerFactory>();
        return loggerFactory == null
            ? chatClient
            : new LoggingChatClient(chatClient, loggerFactory.CreateLogger("Dotto.Ai.ChatClient"));
    }

    /// <summary>
    /// Per-assistant values override the top-level ones. Exposed for tests and for consumers
    /// that need to know which model a run will use.
    /// </summary>
    internal static (string? ApiKey, Uri? BaseUrl, string Model) ResolveConnection(AiSettings settings)
        => (settings.ChatAssistant.ApiKey ?? settings.ApiKey,
            settings.ChatAssistant.BaseUrl ?? settings.BaseUrl,
            settings.ChatAssistant.Model ?? settings.AssistantModel);

    public IReadOnlyList<AgentTool> BuildTools(AgentRun run, ulong authorId)
    {
        var tools = BuildTools(_serviceProvider, UserAssistantTools.Value, _sandboxOptions.Value.Enabled);

        // Framework-agnostic, database-backed: available even when the sandbox is off.
        if (run.Features.Get<SessionForkFeature>() is { } fork && _serviceProvider.GetService<ISessionHistoryStore>() is { } store)
            tools.Add(new AgentTool(ForkSessionTool.Create(fork, store, authorId)));

        return tools;
    }

    /// <summary>
    /// Keeps a tool's return value intact so the loop can record its typed result (exit status,
    /// streams); the loop, not the factory, decides what text the model reads.
    /// </summary>
    private static readonly Func<object?, Type?, CancellationToken, ValueTask<object?>> MarshalIdentity =
        (value, _, _) => ValueTask.FromResult(value);

    /// <summary>
    /// Builds the agent's tool list; sandbox-backed tools are dropped when disabled.
    /// </summary>
    internal static List<AgentTool> BuildTools(
        IServiceProvider sp,
        IEnumerable<(Type SourceType, (MethodInfo Method, ToolAttribute Attribute)[] Tools)> toolGroups,
        bool sandboxEnabled)
    {
        if (!sandboxEnabled && Interlocked.Exchange(ref _sandboxDisabledLogged, 1) == 0)
        {
            sp.GetService<ILoggerFactory>()
                ?.CreateLogger(typeof(AiAgentFactory))
                .LogWarning(
                    "AI sandbox is disabled (Ai:Sandbox:Enabled=false); " +
                    "sandbox-backed tools are not registered.");
        }

        return toolGroups
            .SelectMany(toolGroup => toolGroup.Tools.Select(tool => (toolGroup.SourceType, Tool: tool)))
            .Where(item => sandboxEnabled || !item.Tool.Attribute.SandboxBacked)
            .Select(item =>
            {
                var function = AIFunctionFactory.Create(
                    method: item.Tool.Method,
                    target: sp.GetRequiredService(item.SourceType),
                    options: new AIFunctionFactoryOptions
                    {
                        Name = item.Tool.Attribute.Name,
                        MarshalResult = MarshalIdentity,
                        // The declarer return type is a record, but the model-visible result is
                        // text, so no object schema should be advertised for it.
                        ExcludeResultSchema = true
                    });

                return new AgentTool(function, item.Tool.Attribute.ExemptFromTurnLimit);
            })
            .ToList();
    }

    private static IEnumerable<(Type SourceType, (MethodInfo Method, ToolAttribute Attribute)[] Tools)> GetToolMethods(
        params Type[] types)
    {
        return types
            .Select(type => (
                SourceType: type,
                Tools: type.GetMethods()
                    .Select(method => (Method: method, Attribute: method.GetCustomAttribute<ToolAttribute>()))
                    .Where(tuple => tuple.Attribute != null)
                    .ToArray()
            ))
            .Where(group => group.Tools.Length > 0)!;
    }
}
