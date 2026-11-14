using Microsoft.Extensions.AI;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// One tool call the model asked for, and the outcome a hook may decide: refuse it before it runs,
/// rewrite its arguments, or replace the result after it ran.
/// </summary>
public sealed class AgentToolCall(FunctionCallContent content, AgentTool? tool)
{
    public FunctionCallContent Content { get; } = content;

    public AgentTool? Tool { get; } = tool;

    public string CallId => Content.CallId ?? string.Empty;

    public string Name => Content.Name;

    public IDictionary<string, object?> Arguments { get; set; } =
        content.Arguments ?? new Dictionary<string, object?>();

    /// <summary>Set by a hook to skip execution; the text becomes the tool result.</summary>
    public string? Refusal { get; set; }

    /// <summary>The text the model reads. Written by the loop, or replaced by a hook.</summary>
    public string? Result { get; set; }

    public bool Executed { get; internal set; }
}
