using System.Text.Json;
using Dotto.Ai.Mcp;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NSubstitute;

namespace Dotto.Tests.UnitTests.Ai;

internal static class McpTestTools
{
    private static readonly JsonElement EmptySchema =
        JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement;

    public static McpClientTool Tool(string name, string? description = null, string? schema = null)
    {
        var client = Substitute.For<McpClient>();
        return new McpClientTool(
            client,
            new Tool
            {
                Name = name,
                Description = description,
                InputSchema = schema is null
                    ? EmptySchema
                    : JsonDocument.Parse(schema).RootElement
            },
            null);
    }

    public static McpConnection Connection(
        string server, bool isOperator, params McpClientTool[] tools) =>
        new(server, isOperator, Substitute.For<McpClient>(), tools);
}
