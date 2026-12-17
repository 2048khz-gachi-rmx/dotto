using Dotto.Ai.Mcp;
using Dotto.Ai.Settings;
using Dotto.Domain.Entities;
using Shouldly;

namespace Dotto.Tests.IntegrationTests.Ai;

public class McpServerCatalogTests : TestDatabaseFixtureBase
{
    private const ulong UserId = 42;

    [Test]
    public async Task Load_ReturnsOperatorServersThenTheCallersOwn()
    {
        var settings = Settings(operators: ["github"]);
        await AddRow("notes");

        var candidates = await Catalog().LoadAsync(settings, UserId, CancellationToken.None);

        candidates.Select(candidate => candidate.Name).ShouldBe(["github", "notes"]);
        candidates.ShouldAllBe(candidate => candidate.Definition != null);
        candidates[0].Definition!.IsOperator.ShouldBeTrue();
        candidates[1].Definition!.IsOperator.ShouldBeFalse();
    }

    [Test]
    public async Task Load_OperatorShadowsASameNamedUserServer()
    {
        var settings = Settings(operators: ["notes"]);
        await AddRow("notes", url: "https://user.example/mcp");

        var candidates = await Catalog().LoadAsync(settings, UserId, CancellationToken.None);

        candidates.ShouldHaveSingleItem().Definition!.IsOperator.ShouldBeTrue();
    }

    [Test]
    public async Task Load_DisabledOperatorFallsBackToTheUsersOwnServer()
    {
        var settings = Settings(operators: ["notes"]);
        settings.Mcp.Servers["notes"].Enabled = false;
        await AddRow("notes", url: "https://user.example/mcp");

        var candidates = await Catalog().LoadAsync(settings, UserId, CancellationToken.None);

        var candidate = candidates.ShouldHaveSingleItem();
        candidate.Definition!.IsOperator.ShouldBeFalse();
        candidate.Definition.Url.Host.ShouldBe("user.example");
    }

    [Test]
    public async Task Load_SkipsUserServersWhenDisabled()
    {
        var settings = Settings(operators: ["github"]);
        settings.Mcp.UserServersEnabled = false;
        await AddRow("notes");

        var candidates = await Catalog().LoadAsync(settings, UserId, CancellationToken.None);

        candidates.ShouldHaveSingleItem().Name.ShouldBe("github");
    }

    [Test]
    public async Task Load_ReportsAnInvalidDefinitionInsteadOfThrowing()
    {
        var settings = Settings(operators: ["github"]);
        settings.Mcp.Servers["github"].Url = new Uri("ftp://example.com/mcp");
        await AddRow("notes", enabled: false);

        var candidates = await Catalog().LoadAsync(settings, UserId, CancellationToken.None);

        var candidate = candidates.ShouldHaveSingleItem();
        candidate.Name.ShouldBe("github");
        candidate.Definition.ShouldBeNull();
        candidate.Error.ShouldContain("http or https");
    }

    [Test]
    public async Task Resolve_PrefersTheOperatorServer()
    {
        var settings = Settings(operators: ["notes"]);
        await AddRow("notes", url: "https://user.example/mcp");

        var candidate = await Catalog().ResolveAsync(
            settings, UserId, "NOTES", CancellationToken.None);

        candidate.ShouldNotBeNull().Definition!.IsOperator.ShouldBeTrue();
    }

    [Test]
    public async Task Resolve_FallsBackToTheCallersRow()
    {
        var settings = Settings(operators: []);
        await AddRow("notes");

        var candidate = await Catalog().ResolveAsync(settings, UserId, "notes", CancellationToken.None);

        candidate.ShouldNotBeNull().Definition!.IsOperator.ShouldBeFalse();
    }

    [Test]
    public async Task Resolve_IgnoresDisabledRowsAndOtherUsers()
    {
        var settings = Settings(operators: []);
        await AddRow("disabled", enabled: false);
        await AddRow("someone-else", userId: UserId + 1);

        var catalog = Catalog();

        (await catalog.ResolveAsync(settings, UserId, "disabled", CancellationToken.None))
            .ShouldBeNull();
        (await catalog.ResolveAsync(settings, UserId, "someone-else", CancellationToken.None))
            .ShouldBeNull();
    }

    private McpServerCatalog Catalog() => new(DbContext, new McpConnectionPolicy());

    private async Task AddRow(
        string name, string url = "https://notes.example/mcp", bool enabled = true,
        ulong userId = UserId)
    {
        DbContext.McpServers.Add(new McpServer
        {
            UserId = userId,
            Name = name,
            Url = url,
            Enabled = enabled,
            CreatedOn = DateTime.UtcNow,
            UpdatedOn = DateTime.UtcNow
        });

        await DbContext.SaveChangesAsync();
    }

    private static AiSettings Settings(string[] operators)
    {
        var settings = new AiSettings
        {
            BaseUrl = new Uri("https://example.com"),
            ApiKey = "key",
            AssistantModel = "model",
            ChatAssistant = new ChatAssistantSettings(),
            Mcp = new McpSettings()
        };

        foreach (var name in operators)
        {
            settings.Mcp.Servers[name] = new McpServerSettings
            {
                Url = new Uri($"https://{name}.example/mcp")
            };
        }

        return settings;
    }
}
