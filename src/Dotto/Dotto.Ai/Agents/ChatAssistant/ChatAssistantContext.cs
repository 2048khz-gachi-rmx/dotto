using Dotto.Ai.Agents.Base;
using Dotto.Ai.Agents.Sessions;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.Agents.ChatAssistant;

public class ChatAssistantContext : AgentContext
{
    public required ulong ChannelId { get; init; }
    public required ulong GuildId { get; init; }
    public List<ChatMessage> Messages { get; set; } = [];

    /// <summary>Set when this run was started by a reply to a delivered AI answer.</summary>
    public SessionContinuation? Continuation { get; init; }

    /// <summary>
    /// Largest attachment the caller can deliver, in bytes — the message limit or the storage
    /// overflow limit, whichever is larger. Told to the model so it does not shrink media the
    /// delivery path can carry as it is.
    /// </summary>
    public long DeliveryLimitBytes { get; init; }

    /// <summary>Whether any MCP tools are attached to this run.</summary>
    public bool McpToolsEnabled { get; set; }

    /// <summary>Number of MCP servers attached to this run.</summary>
    public int McpServerCount { get; set; }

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