using Dotto.Ai.Mcp;
using Dotto.Ai.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

public class McpToolProviderTests
{
    private const ulong UserId = 42;

    [Test]
    public async Task Resolve_AttachesEveryResolvedServer()
    {
        var settings = Settings();
        var factory = new FakeFactory();

        var operatorConnection = Connection("operator");
        var userConnection = Connection("user");
        factory.Results["operator"] = _ => Task.FromResult(operatorConnection);
        factory.Results["user"] = _ => Task.FromResult(userConnection);

        var provider = Provider(Catalog(Operator("operator"), User("user")), factory);

        await using var lease = await provider.ResolveAsync(settings, UserId, CancellationToken.None);

        lease.Tools.Select(tool => tool.Name).ShouldBe([
            "mcp__operator__tool",
            "mcp__user__tool"
        ]);
        lease.ServerCount.ShouldBe(2);
        lease.Notes.ShouldBeEmpty();

        await lease.DisposeAsync();
        await operatorConnection.Client.Received(1).DisposeAsync();
        await userConnection.Client.Received(1).DisposeAsync();
    }

    [Test]
    public async Task Resolve_NotesABrokenServerAndKeepsTheRest()
    {
        var factory = new FakeFactory();
        factory.Results["operator"] = _ => throw new HttpRequestException("nope");
        factory.Results["other"] = _ => Task.FromResult(Connection("other"));

        var provider = Provider(
            Catalog(
                new McpServerCandidate("operator", null, "Server name is invalid."),
                Operator("other")),
            factory);

        await using var lease = await provider.ResolveAsync(Settings(), UserId, CancellationToken.None);

        lease.Tools.ShouldHaveSingleItem().Name.ShouldBe("mcp__other__tool");
        lease.Notes.ShouldHaveSingleItem().Title.ShouldBe("MCP server operator");
        lease.Notes[0].Body.ShouldContain("It was skipped");
    }

    [Test]
    public async Task Resolve_RejectsTheRunWhenThePromptBudgetIsExceeded()
    {
        var settings = Settings();
        settings.Mcp.MaxPromptChars = 50;

        var connection = Connection("operator", new string('x', 200));
        var factory = new FakeFactory();
        factory.Results["operator"] = _ => Task.FromResult(connection);

        var provider = Provider(Catalog(Operator("operator")), factory);

        var exception = await Should.ThrowAsync<McpPromptBudgetExceededException>(
            () => provider.ResolveAsync(settings, UserId, CancellationToken.None));

        exception.ServerChars["operator"].ShouldBeGreaterThan(50);
        await connection.Client.Received(1).DisposeAsync();
    }

    [Test]
    public async Task Resolve_TimesOutTheWholeDiscovery()
    {
        var settings = Settings();
        settings.Mcp.DiscoveryTimeout = TimeSpan.FromMilliseconds(50);

        var factory = new FakeFactory();
        factory.Results["operator"] = async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return Connection("operator");
        };

        var provider = Provider(Catalog(Operator("operator")), factory);

        await using var lease = await provider.ResolveAsync(settings, UserId, CancellationToken.None);

        lease.Tools.ShouldBeEmpty();
        lease.Notes.ShouldHaveSingleItem().Body.ShouldContain("discovery deadline");
    }

    [Test]
    public async Task Resolve_QueuedServersDoNotFailTheRunAtTheDeadline()
    {
        var settings = Settings();
        settings.Mcp.DiscoveryTimeout = TimeSpan.FromMilliseconds(50);

        var factory = new FakeFactory();
        var candidates = new List<McpServerCandidate>();
        for (var i = 0; i < 5; i++)
        {
            var name = $"server{i}";
            candidates.Add(Operator(name));
            factory.Results[name] = async ct =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return Connection(name);
            };
        }

        var provider = Provider(Catalog([.. candidates]), factory);

        await using var lease = await provider.ResolveAsync(settings, UserId, CancellationToken.None);

        lease.Tools.ShouldBeEmpty();
        lease.Notes.Count.ShouldBe(5);
    }

    [Test]
    public async Task Resolve_DoesNothingWhenMcpIsDisabled()
    {
        var settings = Settings();
        settings.Mcp.Enabled = false;
        var catalog = Catalog(Operator("operator"));
        var factory = new FakeFactory();

        var provider = Provider(catalog, factory);

        await using var lease = await provider.ResolveAsync(settings, UserId, CancellationToken.None);

        lease.Tools.ShouldBeEmpty();
        factory.Calls.ShouldBeEmpty();
        await catalog.DidNotReceive().LoadAsync(
            Arg.Any<AiSettings>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>());
    }

    private static McpToolProvider Provider(IMcpServerCatalog catalog, IMcpConnectionFactory factory) =>
        new(catalog, factory, new McpToolNameMapper(), NullLogger<McpToolProvider>.Instance);

    private static McpServerCandidate Operator(string name) =>
        new(name, Definition(name, isOperator: true), null);

    private static McpServerCandidate User(string name) =>
        new(name, Definition(name, isOperator: false), null);

    private static McpServerDefinition Definition(string name, bool isOperator) => new(
        name, new Uri($"https://{name}.example/mcp"), null, null, isOperator);

    private static McpConnection Connection(string name, string description = "desc") =>
        McpTestTools.Connection(name, name != "user",
            McpTestTools.Tool("tool", description));

    private static AiSettings Settings() => new()
    {
        BaseUrl = new Uri("https://example.com"),
        ApiKey = "key",
        AssistantModel = "model",
        ChatAssistant = new ChatAssistantSettings(),
        Mcp = new McpSettings()
    };

    private static IMcpServerCatalog Catalog(params McpServerCandidate[] candidates)
    {
        var catalog = Substitute.For<IMcpServerCatalog>();
        catalog.LoadAsync(Arg.Any<AiSettings>(), Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<McpServerCandidate>>(candidates));
        return catalog;
    }

    private sealed class FakeFactory : IMcpConnectionFactory
    {
        public Dictionary<string, Func<CancellationToken, Task<McpConnection>>> Results { get; } = [];
        public List<McpServerDefinition> Calls { get; } = [];

        public Task<McpConnection> ConnectAsync(
            McpServerDefinition definition,
            McpSettings settings,
            McpDiscoveryBudget budget,
            CancellationToken ct)
        {
            Calls.Add(definition);
            return Results[definition.Name](ct);
        }
    }
}
