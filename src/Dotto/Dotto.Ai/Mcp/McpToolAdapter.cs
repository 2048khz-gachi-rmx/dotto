using System.Text.Json;
using Dotto.Ai.Tools;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Dotto.Ai.Mcp;

/// <summary>
/// Decorates a sealed <see cref="McpClientTool"/> so the advertised name is the mapped one and the
/// raw <see cref="CallToolResult"/> is shaped before the loop sees it. Calls still use the
/// protocol tool's own name because <see cref="McpClientTool.CallAsync"/> ignores the display name.
/// </summary>
internal sealed class McpToolAdapter(
    McpClientTool inner,
    string name,
    TimeSpan timeout,
    int maxResultChars) : AIFunction
{
    public override string Name => name;
    public override string Description => inner.Description ?? string.Empty;
    public override JsonElement JsonSchema => inner.JsonSchema;
#pragma warning disable CS8764 // base's nullable annotation does not round-trip through the SDK
    public override JsonElement? ReturnJsonSchema => inner.ReturnJsonSchema;
#pragma warning restore CS8764

    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var callArguments = arguments
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);

        try
        {
            var result = await inner.CallAsync(
                callArguments, progress: null, options: null, cancellationToken: timeoutSource.Token);

            return new TextToolResult(
                McpResultShaper.Shape(result, maxResultChars),
                result.IsError == true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A tool timeout is an outcome the model can react to; run cancellation is not.
            return new TextToolResult(
                $"MCP tool '{name}' timed out after {timeout.TotalSeconds:0}s.", Failed: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new TextToolResult(
                $"MCP tool '{name}' failed: {exception.Message}", Failed: true);
        }
    }
}
