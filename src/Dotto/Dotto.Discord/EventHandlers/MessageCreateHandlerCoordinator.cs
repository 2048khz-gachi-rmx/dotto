using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using NetCord.Gateway;
using NetCord.Hosting.Gateway;

namespace Dotto.Discord.EventHandlers;

[UsedImplicitly]
// has to be public to be exported by the assembly and found by netcord. makes sense
public class MessageCreateHandlerCoordinator(IServiceProvider serviceProvider) : IMessageCreateGatewayHandler
{
    private readonly Dictionary<Type, Type[]> _handlerTypes = DiscoverHandlerTypes();

    public async ValueTask HandleAsync(Message arg)
    {
        if (!_handlerTypes.TryGetValue(typeof(Message), out var handlerTypes))
            return;

        // Each handler gets its own DI scope: several processors use the scoped DbContext and
        // services, and running them concurrently in a shared scope would race on that state.
        await Task.WhenAll(handlerTypes.Select(RunProcessorAsync));

        async Task RunProcessorAsync(Type handlerType)
        {
            using var scope = serviceProvider.CreateScope();
            var handler = (IGatewayEventProcessor<Message>)scope.ServiceProvider.GetRequiredService(handlerType);
            await handler.HandleAsync(arg);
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