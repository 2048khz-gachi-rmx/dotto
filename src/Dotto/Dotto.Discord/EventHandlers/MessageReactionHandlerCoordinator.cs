using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using NetCord.Gateway;
using NetCord.Hosting.Gateway;

namespace Dotto.Discord.EventHandlers;

[UsedImplicitly]
public class MessageReactionHandlerCoordinator(IServiceProvider serviceProvider) : IMessageReactionAddGatewayHandler
{
    private readonly Dictionary<Type, Type[]> _handlerTypes = DiscoverHandlerTypes();

    public async ValueTask HandleAsync(MessageReactionAddEventArgs args)
    {
        if (!_handlerTypes.TryGetValue(typeof(MessageReactionAddEventArgs), out var handlerTypes))
            return;

        // Each handler gets its own DI scope so concurrent processors never share scoped state
        // such as the DbContext.
        await Task.WhenAll(handlerTypes.Select(RunProcessorAsync));

        async Task RunProcessorAsync(Type handlerType)
        {
            using var scope = serviceProvider.CreateScope();
            var handler = (IGatewayEventProcessor<MessageReactionAddEventArgs>)scope.ServiceProvider.GetRequiredService(handlerType);
            await handler.HandleAsync(args);
        }
    }

    private static Dictionary<Type, Type[]> DiscoverHandlerTypes()
    {
        return AppDomain.CurrentDomain.GetAssemblies()
            .SelectMany(a => a.GetTypes())
            .Where(t => t.GetInterfaces()
                .Any(i => i.IsGenericType &&
                          i.GetGenericTypeDefinition() == typeof(IGatewayEventProcessor<>)))
            .GroupBy(t => t.GetInterfaces()
                .First(i => i.GetGenericTypeDefinition() == typeof(IGatewayEventProcessor<>))
                .GetGenericArguments()[0])
            .ToDictionary(g => g.Key, g => g.ToArray());
    }
}
