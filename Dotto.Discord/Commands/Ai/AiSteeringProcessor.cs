using Dotto.Ai.Agents.Hooks;
using Dotto.Discord.EventHandlers;
using NetCord.Gateway;

namespace Dotto.Discord.Commands.Ai;

/// <summary>
/// Hands channel messages to the <c>/ai</c> run currently in flight in that channel, so the model
/// can see a correction without waiting for the run to finish.
/// <para>
/// Runs in its own DI scope, hence the singleton <see cref="SteeringRegistry"/>. Anything that is
/// not a human's plain message is ignored: bots (including our own replies, which would otherwise
/// steer a parallel run with its own output), interactions, and empty content.
/// </para>
/// </summary>
internal sealed class AiSteeringProcessor(SteeringRegistry registry) : IGatewayEventProcessor<Message>
{
    public ValueTask HandleAsync(Message message)
    {
        if (message.Author.IsBot || message.InteractionMetadata is not null)
            return ValueTask.CompletedTask;

        var content = message.Content;
        if (string.IsNullOrWhiteSpace(content))
            return ValueTask.CompletedTask;

        registry.TrySteer(message.ChannelId, message.Author.Username, content.Trim());
        return ValueTask.CompletedTask;
    }
}
