using Dotto.Ai.Settings;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Dotto.Ai.Mcp;

/// <summary>
/// An open MCP client plus the tools it advertised. The client disposes its protocol session; the
/// transport separately owns the <see cref="HttpClient"/> and its handler, so both must be
/// disposed.
/// </summary>
public sealed record McpConnection(
    string Name,
    bool IsOperator,
    McpClient Client,
    IReadOnlyList<McpClientTool> Tools,
    IAsyncDisposable? Transport = null) : IAsyncDisposable
{
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(2);

    public ValueTask DisposeAsync() => DisposeAsync(Client, Transport);

    internal static async ValueTask DisposeAsync(McpClient client, IAsyncDisposable? transport)
    {
        // The SDK's session dispose sends a DELETE with CancellationToken.None, and the factory's
        // HttpClient has an infinite timeout. A stuck server must not hold up discovery or a run.
        var disposal = DisposeCoreAsync(client, transport).AsTask();
        if (await Task.WhenAny(disposal, Task.Delay(DisposeTimeout)) != disposal)
        {
            _ = ObserveAsync(disposal);
            return;
        }

        await disposal;
    }

    private static async ValueTask DisposeCoreAsync(McpClient client, IAsyncDisposable? transport)
    {
        try
        {
            await client.DisposeAsync();
        }
        finally
        {
            if (transport is not null)
                await transport.DisposeAsync();
        }
    }

    private static async Task ObserveAsync(Task disposal)
    {
        try
        {
            await disposal;
        }
        catch
        {
            // The run is already ending; a failed background dispose has nowhere to go.
        }
    }
}

public interface IMcpConnectionFactory
{
    Task<McpConnection> ConnectAsync(
        McpServerDefinition definition,
        McpSettings settings,
        McpDiscoveryBudget budget,
        CancellationToken ct);
}

/// <summary>
/// One connection to one server over Streamable HTTP. This is the only place a credential is
/// placed on the wire; it is never part of the tool metadata or the model conversation.
/// </summary>
public sealed class McpConnectionFactory(
    McpConnectionPolicy policy,
    ILoggerFactory loggerFactory) : IMcpConnectionFactory
{
    public async Task<McpConnection> ConnectAsync(
        McpServerDefinition definition,
        McpSettings settings,
        McpDiscoveryBudget budget,
        CancellationToken ct)
    {
        policy.Validate(definition);

        var sockets = policy.CreateHandler(definition);
        HttpMessageHandler pipeline = sockets;
        pipeline = new McpResponseLimitHandler(pipeline, settings.MaxResponseBytes, budget);

        if (!definition.IsOperator)
            pipeline = new SameOriginRedirectHandler(pipeline);

        var transportOptions = new HttpClientTransportOptions
        {
            Endpoint = definition.Url,
            Name = definition.Name,
            TransportMode = HttpTransportMode.StreamableHttp,
            ConnectionTimeout = settings.DiscoveryTimeout
        };

        if (!string.IsNullOrEmpty(definition.ApiKey))
        {
            var header = string.IsNullOrWhiteSpace(definition.AuthHeader)
                ? McpConnectionPolicy.DefaultAuthHeader
                : definition.AuthHeader;

            var value = header.Equals(
                McpConnectionPolicy.DefaultAuthHeader, StringComparison.OrdinalIgnoreCase)
                ? $"Bearer {definition.ApiKey}"
                : definition.ApiKey;

            transportOptions.AdditionalHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [header] = value
            };
        }

        // Created after the options so nothing above can leak it: the transport owns the client
        // from here on and the catch below disposes both.
        var httpClient = new HttpClient(pipeline, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        var transport = new HttpClientTransport(
            transportOptions, httpClient, loggerFactory, ownsHttpClient: true);

        McpClient client;
        try
        {
            client = await McpClient.CreateAsync(
                transport,
                new McpClientOptions
                {
                    ClientInfo = new Implementation { Name = "Dotto", Version = "1.0" },
                    Capabilities = new ClientCapabilities()
                },
                loggerFactory,
                ct);
        }
        catch
        {
            await transport.DisposeAsync();
            throw;
        }

        try
        {
            var tools = await client.ListToolsAsync((RequestOptions?)null, ct);
            return new McpConnection(
                definition.Name, definition.IsOperator, client, tools.ToList(), transport);
        }
        catch
        {
            await McpConnection.DisposeAsync(client, transport);
            throw;
        }
    }
}
