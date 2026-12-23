using Dotto.Ai.Mcp;
using Dotto.Ai.Settings;
using Dotto.Application.Configuration;
using Dotto.Common.DateTimeProvider;
using Dotto.Discord.CommandHandlers.Mcp;
using Dotto.Domain.Entities;
using Dotto.Tests.Mocks;
using Dotto.Tests.UnitTests.Ai;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace Dotto.Tests.IntegrationTests.CommandHandlers.Mcp;

public class McpCommandHandlerTests : TestDatabaseFixtureBase
{
    private const ulong UserId = 42;

    [Test]
    public async Task Add_StoresTheServerAndNeverEchoesTheKey()
    {
        var handler = Handler();

        var result = await handler.AddAsync(
            UserId, "GitHub", "https://example.com/mcp", "secret", false, null, null);

        result.Content.ShouldNotBeNull().ShouldNotContain("secret");
        var row = DbContext.McpServers.Single();
        row.Name.ShouldBe("github");
        row.ApiKey.ShouldBe("secret");
        row.AuthHeader.ShouldBe("Authorization");
        row.Enabled.ShouldBeTrue();
    }

    [Test]
    public async Task Add_RejectsNonHttpsAndQueryStrings()
    {
        var handler = Handler();

        (await handler.AddAsync(UserId, "a", "http://example.com/mcp", null, false, null, null))
            .Content.ShouldContain("https");
        (await handler.AddAsync(UserId, "b", "https://example.com/mcp?key=1", null, false, null, null))
            .Content.ShouldContain("query");
        DbContext.McpServers.ShouldBeEmpty();
    }

    [Test]
    public async Task Add_RejectsInvalidNames()
    {
        var handler = Handler();

        (await handler.AddAsync(UserId, "bad name", "https://example.com/mcp", null, false, null, null))
            .Content.ShouldContain("name must match");
        (await handler.AddAsync(UserId, "a__b", "https://example.com/mcp", null, false, null, null))
            .Content.ShouldContain("name must match");
    }

    [Test]
    public async Task Add_ReplacesAnExistingServerCaseInsensitively()
    {
        var handler = Handler();
        await handler.AddAsync(
            UserId, "GitHub", "https://old.example/mcp", "secret", false, "X-Api-Key", false);

        await handler.AddAsync(UserId, "github", "https://new.example/mcp", null, false, null, null);

        var row = DbContext.McpServers.Single();
        row.Url.ShouldBe("https://new.example/mcp");
        row.ApiKey.ShouldBe("secret");
        row.AuthHeader.ShouldBe("X-Api-Key");
        row.Enabled.ShouldBeFalse();
    }

    [Test]
    public async Task Add_ClearApiKeyWins()
    {
        var handler = Handler();
        await handler.AddAsync(
            UserId, "github", "https://example.com/mcp", "old", false, null, null);

        await handler.AddAsync(
            UserId, "github", "https://example.com/mcp", "new", true, null, null);

        DbContext.McpServers.Single().ApiKey.ShouldBeNull();
    }

    [Test]
    public async Task List_StripsQueryStringsAndReportsCredentialPresence()
    {
        var handler = Handler();
        DbContext.McpServers.Add(new McpServer
        {
            UserId = UserId,
            Name = "notes",
            Url = "https://example.com/mcp?token=secret",
            ApiKey = "secret",
            Enabled = true
        });
        await DbContext.SaveChangesAsync();

        var result = await handler.ListAsync(UserId);

        result.Content.ShouldContain("`notes`");
        result.Content.ShouldContain("credential: set");
        result.Content.ShouldNotContain("secret");
        result.Content.ShouldNotContain("token=");
    }

    [Test]
    public async Task Remove_DeletesOnlyTheCallersRow()
    {
        var handler = Handler();
        await handler.AddAsync(UserId, "notes", "https://example.com/mcp", null, false, null, null);
        await handler.AddAsync(UserId + 1, "notes", "https://example.com/mcp", null, false, null, null);

        var removed = await handler.RemoveAsync(UserId, "NOTES");
        var missing = await handler.RemoveAsync(UserId, "notes");

        removed.Content.ShouldContain("Removed");
        missing.Content.ShouldContain("No MCP server");
        DbContext.McpServers.ShouldHaveSingleItem().UserId.ShouldBe(UserId + 1);
    }

    [Test]
    public async Task Test_ReportsToolCountAndDisposesTheClient()
    {
        var connection = McpTestTools.Connection(
            "notes", false, McpTestTools.Tool("one"), McpTestTools.Tool("two"));
        var handler = Handler(connection);
        DbContext.McpServers.Add(new McpServer
        {
            UserId = UserId,
            Name = "notes",
            Url = "https://example.com/mcp",
            Enabled = true
        });
        await DbContext.SaveChangesAsync();

        var result = await handler.TestAsync(UserId, "notes");

        result.Content.ShouldContain("2 tool(s)");
        result.Content.ShouldContain("`one`");
        await connection.Client.Received(1).DisposeAsync();
    }

    [Test]
    public async Task Switches_RefuseAddAndTestWhenDisabled()
    {
        var settings = Settings();
        settings.Mcp.Enabled = false;
        var handler = Handler(settings: settings);

        (await handler.AddAsync(UserId, "a", "https://example.com/mcp", null, false, null, null))
            .Content.ShouldContain("disabled");
        (await handler.TestAsync(UserId, "a")).Content.ShouldContain("disabled");
    }

    [Test]
    public async Task UserServersDisabled_RefusesAdd()
    {
        var settings = Settings();
        settings.Mcp.UserServersEnabled = false;
        var handler = Handler(settings: settings);

        (await handler.AddAsync(UserId, "a", "https://example.com/mcp", null, false, null, null))
            .Content.ShouldContain("disabled");
        DbContext.McpServers.ShouldBeEmpty();
    }

    private McpCommandHandler Handler(
        McpConnection? connection = null, AiSettings? settings = null)
    {
        var configuration = new StubInteractionConfiguration().With(settings ?? Settings());
        configuration.SetScope(new InteractionScope(null, 1, UserId));

        var factory = Substitute.For<IMcpConnectionFactory>();
        factory.ConnectAsync(
                Arg.Any<McpServerDefinition>(), Arg.Any<McpSettings>(),
                Arg.Any<McpDiscoveryBudget>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(
                connection ?? McpTestTools.Connection("notes", false, McpTestTools.Tool("tool"))));

        var clock = Substitute.For<IDateTimeProvider>();
        clock.UtcNow.Returns(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var policy = new McpConnectionPolicy();

        return new McpCommandHandler(
            DbContext,
            configuration,
            policy,
            factory,
            new McpServerCatalog(DbContext, policy),
            clock,
            NullLogger<McpCommandHandler>.Instance);
    }

    private static AiSettings Settings() => new()
    {
        BaseUrl = new Uri("https://example.com"),
        ApiKey = "key",
        AssistantModel = "model",
        ChatAssistant = new ChatAssistantSettings()
    };
}
