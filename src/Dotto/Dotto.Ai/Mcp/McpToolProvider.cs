using System.Collections.Concurrent;
using Dotto.Ai.AgentLoop;
using Dotto.Ai.Agents.Base;
using Dotto.Ai.Settings;
using Microsoft.Extensions.Logging;

namespace Dotto.Ai.Mcp;

public interface IMcpToolProvider
{
    Task<McpToolLease> ResolveAsync(AiSettings settings, ulong userId, CancellationToken cancellationToken);
}

/// <summary>
/// Resolves the caller's effective MCP server set, discovers tools, checks the prompt budget and
/// returns a lease whose tools are ordinary <see cref="AgentTool"/>s. One server failing is a note;
/// an over-budget run is a typed exception and no model request.
/// </summary>
public sealed class McpToolProvider(
    IMcpServerCatalog catalog,
    IMcpConnectionFactory connectionFactory,
    McpToolNameMapper nameMapper,
    ILogger<McpToolProvider> logger) : IMcpToolProvider
{
    private const int MaxConcurrentConnections = 4;

    public async Task<McpToolLease> ResolveAsync(
        AiSettings settings, ulong userId, CancellationToken cancellationToken)
    {
        var mcp = settings.Mcp;
        if (!mcp.Enabled)
            return McpToolLease.Empty;

        var notes = new List<ContextNote>();
        var definitions = new List<McpServerDefinition>();

        foreach (var candidate in await catalog.LoadAsync(settings, userId, cancellationToken))
        {
            if (candidate.Definition is { } definition)
                definitions.Add(definition);
            else
                notes.Add(new ContextNote(
                    $"MCP server {candidate.Name}", $"{candidate.Error} It was skipped."));
        }

        if (definitions.Count == 0)
            return new McpToolLease([], notes, [], logger);

        var budget = new McpDiscoveryBudget(mcp.MaxDiscoveryBytes);
        var connections = new ConcurrentBag<McpConnection>();
        using var discovery = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        discovery.CancelAfter(mcp.DiscoveryTimeout);

        using var gate = new SemaphoreSlim(MaxConcurrentConnections);
        var tasks = definitions.Select(definition => ConnectOneAsync(
            definition, mcp, budget, gate, connections, notes, discovery, cancellationToken));

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (McpDiscoveryLimitExceededException)
        {
            discovery.Cancel();
            await DisposeAllAsync(connections);
            throw;
        }
        catch
        {
            await DisposeAllAsync(connections);
            throw;
        }
        finally
        {
            budget.Close();
        }

        var named = nameMapper.Map(connections);

        try
        {
            McpPromptBudget.EnsureFits(named, mcp.MaxPromptChars);
        }
        catch
        {
            await DisposeAllAsync(connections);
            throw;
        }

        var tools = named
            .Select(tool => new AgentTool(new McpToolAdapter(
                tool.Tool, tool.Name, mcp.ToolTimeout, mcp.MaxToolResultChars)))
            .ToList();

        return new McpToolLease(tools, notes, [.. connections], logger);
    }

    private async Task ConnectOneAsync(
        McpServerDefinition definition,
        McpSettings settings,
        McpDiscoveryBudget budget,
        SemaphoreSlim gate,
        ConcurrentBag<McpConnection> connections,
        List<ContextNote> notes,
        CancellationTokenSource discovery,
        CancellationToken runToken)
    {
        var acquired = false;
        try
        {
            await gate.WaitAsync(discovery.Token);
            acquired = true;

            var connection = await connectionFactory.ConnectAsync(
                definition, settings, budget, discovery.Token);

            connections.Add(connection);
        }
        catch (McpDiscoveryLimitExceededException)
        {
            throw;
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            AddNote(notes, definition.Name, "did not finish within the discovery deadline.");
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                "MCP server {Server} could not be discovered ({Failure})",
                definition.Name,
                exception.GetType().Name);
            AddNote(notes, definition.Name, "could not be reached or rejected the connection.");
        }
        finally
        {
            if (acquired)
                gate.Release();
        }
    }

    private static void AddNote(List<ContextNote> notes, string server, string body)
    {
        lock (notes)
            notes.Add(new ContextNote($"MCP server {server}", body));
    }

    private static async Task DisposeAllAsync(IEnumerable<McpConnection> connections)
    {
        foreach (var connection in connections)
        {
            try
            {
                await connection.DisposeAsync();
            }
            catch
            {
                // Best effort on a failure path; the run is already ending.
            }
        }
    }

}

/// <summary>
/// The tools and open clients for one run. Each connection bounds its own disposal, so one hung
/// server cannot delay the answer.
/// </summary>
public sealed class McpToolLease(
    IReadOnlyList<AgentTool> tools,
    IReadOnlyList<ContextNote> notes,
    IReadOnlyList<McpConnection> connections,
    ILogger logger) : IAsyncDisposable
{
    private int _disposed;

    public static McpToolLease Empty =>
        new([], [], [], Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

    public IReadOnlyList<AgentTool> Tools { get; } = tools;
    public IReadOnlyList<ContextNote> Notes { get; } = notes;
    public int ServerCount => connections.Count;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Each connection bounds its own dispose, so this cannot hang on one stuck server.
        try
        {
            await Task.WhenAll(connections.Select(connection =>
                connection.DisposeAsync().AsTask()));
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "MCP session disposal failed");
        }
    }
}

public sealed class McpDiscoveryLimitExceededException(long maxBytes, long totalBytes) : Exception(
    $"MCP discovery read {totalBytes:N0} bytes of tool lists, over the {maxBytes:N0}-byte ceiling.")
{
    public string PublicMessage =>
        $"The MCP servers returned too much tool data for this run ({totalBytes:N0} bytes; the " +
        $"limit is {maxBytes:N0}). Remove your own servers with `/mcp remove` or ask the bot owner " +
        "to disable an operator server.";
}
