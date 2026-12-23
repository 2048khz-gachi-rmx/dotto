using ModelContextProtocol.Client;

namespace Dotto.Ai.Mcp;

public sealed class McpPromptBudgetExceededException(
    int totalChars,
    int maxChars,
    IReadOnlyDictionary<string, int> serverChars) : Exception(
    $"MCP tool metadata is {totalChars:N0} characters, over the {maxChars:N0}-character budget.")
{
    public int TotalChars { get; } = totalChars;
    public int MaxChars { get; } = maxChars;
    public IReadOnlyDictionary<string, int> ServerChars { get; } = serverChars;

    /// <summary>
    /// Safe for a public channel: total and cap only, no caller-owned server names.
    /// </summary>
    public string PublicMessage =>
        $"The attached MCP tools are too large for this run ({TotalChars:N0} characters of tool " +
        $"metadata; the limit is {MaxChars:N0}). Remove your own servers with `/mcp remove` or ask " +
        "the bot owner to disable an operator server. `/mcp test` shows per-server sizes.";

    /// <summary>Per-server sizes for an ephemeral followup.</summary>
    public string Breakdown => string.Join(
        '\n',
        ServerChars
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"- {pair.Key}: {pair.Value:N0} chars"));
}

/// <summary>
/// Measures the metadata the model actually receives: names, descriptions, and the raw input
/// schema (which carries parameter names, descriptions and types).
/// </summary>
public static class McpPromptBudget
{
    /// <summary>Cost of a tool as advertised to the model: the mapped name, description, schema.</summary>
    public static int ToolChars(McpNamedTool tool) =>
        tool.Name.Length
        + (tool.Tool.Description?.Length ?? 0)
        + tool.Tool.JsonSchema.GetRawText().Length;

    /// <summary>Cost of a raw tool, using the protocol name (before mapping).</summary>
    public static int ToolChars(McpClientTool tool) =>
        tool.ProtocolTool.Name.Length
        + (tool.Description?.Length ?? 0)
        + tool.JsonSchema.GetRawText().Length;

    public static IReadOnlyDictionary<string, int> Measure(IEnumerable<McpNamedTool> tools) =>
        tools
            .GroupBy(tool => tool.ServerName, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Sum(ToolChars),
                StringComparer.Ordinal);

    public static void EnsureFits(IEnumerable<McpNamedTool> tools, int maxChars)
    {
        var breakdown = Measure(tools);
        var total = breakdown.Values.Sum();

        if (total > maxChars)
            throw new McpPromptBudgetExceededException(total, maxChars, breakdown);
    }
}
