using System.Collections.Immutable;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// What one model request will carry. The loop gives the hooks a fresh options clone and the run's
/// tool list; the hooks may rewrite any of it, and the provider is called with what comes out. So a
/// fork is "replace <see cref="Messages"/>" and a spent budget is "clear <see cref="Tools"/> and set
/// the options' tool mode".
/// <para>
/// <see cref="Messages"/> proxies the run rather than copying it: there is exactly one
/// conversation, and replacing it here replaces it for the run.
/// </para>
/// </summary>
public sealed class AgentRequest(AgentRun run, IReadOnlyList<AgentTool> tools, ChatOptions options)
{
    public ImmutableArray<ChatMessage> Messages
    {
        get => run.Messages;
        set => run.Messages = value;
    }

    public IReadOnlyList<AgentTool> Tools { get; set; } = tools;

    public ChatOptions Options { get; set; } = options;
}
