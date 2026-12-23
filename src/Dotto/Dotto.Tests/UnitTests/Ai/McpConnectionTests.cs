using Dotto.Ai.Mcp;
using ModelContextProtocol.Client;
using NSubstitute;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

public class McpConnectionTests
{
    [Test]
    public async Task Dispose_DisposesTheClientAndTheTransport()
    {
        var client = Substitute.For<McpClient>();
        var transport = Substitute.For<IAsyncDisposable>();
        var connection = new McpConnection("server", IsOperator: true, client, [], transport);

        await connection.DisposeAsync();

        await client.Received(1).DisposeAsync();
        await transport.Received(1).DisposeAsync();
    }

    [Test]
    public async Task Dispose_StillDisposesTheTransportWhenTheClientFails()
    {
        var client = Substitute.For<McpClient>();
        client.DisposeAsync().Returns(_ => ValueTask.FromException(new IOException("client")));
        var transport = Substitute.For<IAsyncDisposable>();
        var connection = new McpConnection("server", IsOperator: true, client, [], transport);

        await Should.ThrowAsync<IOException>(() => connection.DisposeAsync().AsTask());

        await transport.Received(1).DisposeAsync();
    }

    [Test]
    public async Task Dispose_DoesNotHangOnAStuckSessionDelete()
    {
        var client = Substitute.For<McpClient>();
        client.DisposeAsync().Returns(_ => new ValueTask(new TaskCompletionSource().Task));
        var connection = new McpConnection("server", IsOperator: true, client, []);

        await connection.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
    }
}
