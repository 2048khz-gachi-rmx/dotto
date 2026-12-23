using System.Collections.Concurrent;
using System.ComponentModel;
using Dotto.Ai.Mcp;
using Dotto.Ai.Settings;
using Dotto.Ai.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Shouldly;

namespace Dotto.Tests.IntegrationTests.Ai;

/// <summary>
/// End-to-end MCP through the real SDK and a real Streamable HTTP server. The server is an
/// operator server because loopback is deliberately rejected for user servers.
/// </summary>
public class McpIntegrationTests
{
    [Test]
    public async Task DiscoversCallsAndSendsTheCredentialOncePerRequest()
    {
        await using var server = await TestMcpServer.StartAsync();

        var connection = await ConnectAsync(
            server, apiKey: "super-secret", authHeader: "X-API-Key");

        try
        {
            connection.Tools.Count.ShouldBe(4);

            // Initialize, list-tools and any follow-up request each carry exactly one header.
            server.ApiKeyHeaders.ShouldNotBeEmpty();
            server.ApiKeyHeaders.ShouldAllBe(value => value == "super-secret");
            server.AuthorizationHeaders.Where(value => value is not null).ShouldBeEmpty();

            var named = new McpToolNameMapper().Map([connection]);
            var echo = named.Single(tool => tool.Tool.ProtocolTool.Name == "echo");
            var fail = named.Single(tool => tool.Tool.ProtocolTool.Name == "fail");

            var echoResult = await new McpToolAdapter(
                    echo.Tool, echo.Name, TimeSpan.FromSeconds(10), 10_000)
                .InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["text"] = "hello" }));

            var echoText = echoResult.ShouldBeOfType<TextToolResult>();
            echoText.Text.ShouldBe("hello");
            echoText.Failed.ShouldBeFalse();

            var failResult = await new McpToolAdapter(
                    fail.Tool, fail.Name, TimeSpan.FromSeconds(10), 10_000)
                .InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["text"] = "hello" }));

            failResult.ShouldBeOfType<TextToolResult>().Failed.ShouldBeTrue();
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    [Test]
    public async Task TimeoutIsAResultWhileRunCancellationPropagates()
    {
        await using var server = await TestMcpServer.StartAsync();
        var connection = await ConnectAsync(server);

        try
        {
            var slow = new McpToolNameMapper().Map([connection])
                .Single(tool => tool.Tool.ProtocolTool.Name == "slow");

            var adapter = new McpToolAdapter(
                slow.Tool, slow.Name, TimeSpan.FromMilliseconds(100), 10_000);

            var timedOut = await adapter.InvokeAsync(
                new AIFunctionArguments(new Dictionary<string, object?> { ["text"] = "hello" }));

            var text = timedOut.ShouldBeOfType<TextToolResult>();
            text.Failed.ShouldBeTrue();
            text.Text.ShouldContain("timed out");

            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();

            await Should.ThrowAsync<OperationCanceledException>(() => adapter.InvokeAsync(
                new AIFunctionArguments(new Dictionary<string, object?> { ["text"] = "hello" }),
                cancelled.Token).AsTask());
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    [Test]
    public async Task LegacySseEndpointIsRefused()
    {
        await using var server = await TestMcpServer.StartAsync();

        await Should.ThrowAsync<Exception>(() => ConnectAsync(server, path: "/sse"));
    }

    [Test]
    public async Task OversizedResponseFailsTheCallInsteadOfTruncatingIt()
    {
        await using var server = await TestMcpServer.StartAsync();
        var connection = await ConnectAsync(server, maxResponseBytes: 4096);

        try
        {
            var big = new McpToolNameMapper().Map([connection])
                .Single(tool => tool.Tool.ProtocolTool.Name == "big");

            var result = await new McpToolAdapter(
                    big.Tool, big.Name, TimeSpan.FromSeconds(10), 100_000)
                .InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>()));

            var text = result.ShouldBeOfType<TextToolResult>();
            text.Failed.ShouldBeTrue();
            text.Text.ShouldContain("failed", Case.Insensitive);
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    private static async Task<McpConnection> ConnectAsync(
        TestMcpServer server,
        int maxResponseBytes = 8_388_608,
        string? apiKey = null,
        string? authHeader = null,
        string path = "/mcp")
    {
        var settings = new McpSettings
        {
            MaxResponseBytes = maxResponseBytes,
            Servers =
            {
                ["local"] = new McpServerSettings
                {
                    Url = new Uri(server.Url + path),
                    ApiKey = apiKey,
                    AuthHeader = authHeader ?? "Authorization"
                }
            }
        };

        var factory = new McpConnectionFactory(new McpConnectionPolicy(), NullLoggerFactory.Instance);

        return await factory.ConnectAsync(
            new McpServerDefinition(
                "local", new Uri(server.Url + path), apiKey, authHeader ?? "Authorization", IsOperator: true),
            settings,
            new McpDiscoveryBudget(settings.MaxDiscoveryBytes),
            CancellationToken.None);
    }

    private sealed class TestMcpServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private TestMcpServer(WebApplication app, string url,
            ConcurrentQueue<string?> apiKeyHeaders,
            ConcurrentQueue<string?> authorizationHeaders)
        {
            _app = app;
            Url = url;
            ApiKeyHeaders = apiKeyHeaders;
            AuthorizationHeaders = authorizationHeaders;
        }

        public string Url { get; }
        public ConcurrentQueue<string?> ApiKeyHeaders { get; }
        public ConcurrentQueue<string?> AuthorizationHeaders { get; }

        public static async Task<TestMcpServer> StartAsync()
        {
            var apiKeyHeaders = new ConcurrentQueue<string?>();
            var authorizationHeaders = new ConcurrentQueue<string?>();

            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));

            builder.Services
                .AddMcpServer()
                .WithHttpTransport()
                .WithTools<TestTools>();

            var app = builder.Build();

            app.Use(async (context, next) =>
            {
                apiKeyHeaders.Enqueue(Header(context.Request, "X-API-Key"));
                authorizationHeaders.Enqueue(Header(context.Request, "Authorization"));
                await next();
            });

            app.MapMcp("/mcp");

            await app.StartAsync();

            var addresses = app.Services
                .GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()
                ?? throw new InvalidOperationException("Kestrel did not expose its address.");

            return new TestMcpServer(
                app, addresses.Addresses.First(), apiKeyHeaders, authorizationHeaders);
        }

        private static string? Header(HttpRequest request, string name)
        {
            var values = request.Headers[name];
            return values.Count switch
            {
                0 => null,
                1 => values[0],
                _ => string.Join(",", values)
            };
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    public class TestTools
    {
        [McpServerTool, System.ComponentModel.Description("Echo the text back.")]
        public static string Echo(string text) => text;

        [McpServerTool, System.ComponentModel.Description("Always fails.")]
        public static string Fail(string text) => throw new McpException($"failed: {text}");

        [McpServerTool, System.ComponentModel.Description("Waits before answering.")]
        public static async Task<string> Slow(string text)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            return text;
        }

        [McpServerTool, System.ComponentModel.Description("Returns a large body.")]
        public static string Big() => new('x', 20_000);
    }
}
