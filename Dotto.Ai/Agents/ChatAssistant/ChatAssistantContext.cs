using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.Sessions;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.Agents.ChatAssistant;

public class ChatAssistantContext : AgentContext
{
    public required ulong ChannelId { get; init; }
    public required ulong GuildId { get; init; }
    public List<ChatMessage> Messages { get; set; } = [];

    /// <summary>
    /// Largest attachment the caller can deliver, in bytes — the message limit or the storage
    /// overflow limit, whichever is larger. Told to the model so it does not shrink media the
    /// delivery path can carry as it is.
    /// </summary>
    public long DeliveryLimitBytes { get; init; }

    /// <summary>
    /// Populated by the assistant once a session id exists, then persisted by the command handler
    /// after the sandbox is disposed. Null when the run failed before reaching the assistant.
    /// </summary>
    public SessionOverview? Overview { get; set; }

    /// <summary>
    /// Populated when the agent invokes an upload tool. These are passed into the response.
    /// </summary>
    public List<AgentAttachment> Attachments { get; set; } = [];
}