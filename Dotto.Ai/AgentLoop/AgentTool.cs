using Dotto.Ai.Tools;
using Microsoft.Extensions.AI;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// One callable tool, with the policy the loop needs and the function itself. The policy lives
/// here rather than on the function because the loop — not the tool — decides whether a call is
/// allowed (see <see cref="ToolAttribute.ExemptFromTurnLimit"/>).
/// </summary>
public sealed record AgentTool(AIFunction Function, bool ExemptFromTurnLimit = false)
{
    public string Name => Function.Name;
}
